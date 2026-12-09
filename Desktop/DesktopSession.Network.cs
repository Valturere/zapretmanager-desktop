using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using ZapretManager.Models;
using ZapretManager.Services;

namespace ZapretManager.Desktop;

internal sealed partial class DesktopSession
{
    private readonly DnsService _dns = new();
    private readonly GameModeService _gameFilter = new();
    private readonly IpSetService _ipSet = new();
    private readonly YouTubeWsService _youtube = new();
    private readonly ActiveFakesService _fakes = new();
    private readonly RepositoryMaintenanceService _maintenance = new();
    private string[] _fakeCandidates = [];
    private string _discordFake = "";
    private string _gameFake = "";

    private NetworkSettings ReadNetwork()
    {
        var installation = _installation;
        var game = installation is null
            ? new GameModeService.Settings("disabled", GameModeService.DefaultPorts, GameModeService.DefaultPorts)
            : _gameFilter.Read(installation);
        var youtube = installation is null ? null : _youtube.GetMode(installation);
        var ipset = installation is null ? null : _ipSet.GetModeValue(installation);
        return new NetworkSettings(
            _settings.PreferredDnsProfileKey,
            _settings.CustomDnsPrimary ?? "",
            _settings.CustomDnsSecondary ?? "",
            _settings.DnsOverHttpsEnabled,
            _settings.CustomDnsDohTemplate ?? "",
            ipset switch { "loaded" => "loaded", "any" => "all", _ => "off" },
            _settings.AutoUpdateIpSetOnStartupEnabled,
            game.Mode == "disabled" ? "off" : game.Mode,
            game.Tcp,
            game.Udp,
            youtube is null or "disabled" ? "off" : youtube[3..],
            _discordFake,
            _gameFake);
    }

    private async Task<object?> SaveNetworkAsync(NetworkSettings update, CancellationToken token)
    {
        EnsureLiveOperation();
        _ = settingsService.LoadForMigration();
        var current = ReadNetwork();
        if (current == update) return new { restartRequired = false };

        var dnsChanged = (current.Dns, current.Primary, current.Secondary, current.Doh, current.DohUrl) !=
            (update.Dns, update.Primary, update.Secondary, update.Doh, update.DohUrl);
        if (dnsChanged) ValidateDns(update);

        var mode = update.Game == "off" ? "disabled" : update.Game;
        var youtubeMode = update.Youtube == "off" ? "disabled" : $"ws-{update.Youtube}";
        var gameChanged = (current.Game, current.TcpPorts, current.UdpPorts) != (update.Game, update.TcpPorts, update.UdpPorts);
        var youtubeChanged = current.Youtube != update.Youtube;
        var ipSetChanged = current.Ipset != update.Ipset;
        var discordFakeChanged = current.DiscordFake != update.DiscordFake;
        var gameFakeChanged = current.GameFake != update.GameFake;
        var requiresKernelRestart = gameChanged || youtubeChanged || ipSetChanged || discordFakeChanged || gameFakeChanged;

        var backups = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        if (requiresKernelRestart)
        {
            EnsureNoBlockedFlowsealRecovery();
            var installation = RequireInstallation();
            EnsureNoIpSetTransaction(installation);
            if (youtubeChanged && (!installation.Engine.SupportsYouTubeWs || !YouTubeWsService.IsValid(youtubeMode)))
                throw new ArgumentException("Выбранный режим YouTube WS не поддерживается.");
            if (ipSetChanged && update.Ipset is not ("all" or "loaded" or "off"))
                throw new ArgumentException("Недопустимый режим IPSet.");
            if (gameChanged) SaveOriginal(backups, Path.Combine(installation.RootPath, GameModeService.RelativePath));
            if (youtubeChanged) SaveOriginal(backups, Path.Combine(installation.RootPath, YouTubeWsService.RelativePath));
            if (discordFakeChanged) SaveOriginal(backups, Path.Combine(installation.BinPath, ActiveFakesService.Discord));
            if (gameFakeChanged) SaveOriginal(backups, Path.Combine(installation.BinPath, ActiveFakesService.Game));
            if (ipSetChanged)
            {
                var path = Path.Combine(installation.ListsPath, "ipset-all.txt");
                SaveOriginal(backups, path);
                SaveOriginal(backups, path + ".backup");
            }
        }

        var dnsApplied = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (_installation is { } installation)
            {
                if (gameChanged) _gameFilter.Save(installation, new GameModeService.Settings(mode, update.TcpPorts, update.UdpPorts));
                if (youtubeChanged) _youtube.SetMode(installation, youtubeMode);
                if (ipSetChanged) _ipSet.SetMode(installation, update.Ipset switch { "off" => "none", "all" => "any", _ => "loaded" });
                if (discordFakeChanged || gameFakeChanged)
                    _fakes.ApplySelection(installation.RootPath, discordFakeChanged ? update.DiscordFake : null,
                        gameFakeChanged ? update.GameFake : null);
            }

            if (dnsChanged)
            {
                await _dns.ApplyProfileAsync(update.Dns, update.Primary, update.Secondary, update.Doh, update.DohUrl);
                dnsApplied = true;
            }

            var saved = settingsService.LoadForMigration();
            saved.PreferredDnsProfileKey = update.Dns;
            saved.CustomDnsPrimary = update.Primary;
            saved.CustomDnsSecondary = update.Secondary;
            saved.DnsOverHttpsEnabled = update.Doh && update.Dns != DnsService.SystemProfileKey;
            saved.CustomDnsDohTemplate = update.DohUrl;
            saved.AutoUpdateIpSetOnStartupEnabled = update.AutoIpSet;
            saved.HiddenConfigPaths ??= [];
            saved.CustomTargetGroups ??= [];
            settingsService.SaveMigrated(saved);
            _settings = saved;
        }
        catch (Exception ex)
        {
            foreach (var (path, original) in backups)
            {
                try
                {
                    if (original is not null) AtomicFile.Write(path, original);
                    else if (File.Exists(path)) File.Delete(path);
                }
                catch
                {
                }
            }

            if (dnsApplied && !DnsService.IsRemovedLegacyProfileKey(current.Dns))
            {
                try
                {
                    await _dns.ApplyProfileAsync(current.Dns, current.Primary, current.Secondary, current.Doh, current.DohUrl);
                }
                catch (Exception dnsRollbackEx)
                {
                    throw new InvalidOperationException(
                        "Настройки не сохранились, и не удалось автоматически вернуть прежний системный DNS. Проверьте DNS вручную.",
                        new AggregateException(ex, dnsRollbackEx));
                }
            }

            throw;
        }

        if (discordFakeChanged || gameFakeChanged) RefreshFakes();
        ReadRuntime();
        var isRunning = _installation is not null && (_running > 0 || (OwnsService(_installation, _service) && _service.IsRunning));
        var restartNeeded = requiresKernelRestart && isRunning;
        Log(restartNeeded
            ? "Настройки сети сохранены. Для применения требуется перезапуск активного профиля."
            : "Настройки сети сохранены.");
        return new { restartRequired = restartNeeded };
    }

    private void ValidateDns(NetworkSettings update)
    {
        if (update.Dns is null || update.Primary is null || update.Secondary is null || update.DohUrl is null ||
            update.Primary.Length > 80 || update.Secondary.Length > 80 || update.DohUrl.Length > 512 ||
            update.Primary.Length != 0 && !IPAddress.TryParse(update.Primary, out _) ||
            update.Secondary.Length != 0 && !IPAddress.TryParse(update.Secondary, out _) ||
            update.DohUrl.Length != 0 && (!Uri.TryCreate(update.DohUrl, UriKind.Absolute, out var doh) || doh.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Проверьте адреса DNS и HTTPS URL для DoH.");
        if (_dns.GetPresetDefinitions(update.Primary, update.Secondary, update.DohUrl)
            .All(profile => profile.Key != update.Dns))
            throw new ArgumentException("Недопустимый профиль DNS.");
    }

    private static void SaveOriginal(Dictionary<string, byte[]?> backups, string path)
    {
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Символьная ссылка не поддерживается для изменяемого списка или файла.");
        backups[path] = File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private async Task<object?> MaintainAsync(string tool, CancellationToken token)
    {
        EnsureLiveOperation();
        var restartCandidate = false;
        switch (tool)
        {
            case "hosts":
                await _maintenance.UpdateHostsFileAsync(token);
                Log("Управляемый блок файла hosts обновлён.");
                break;
            case "discord":
                Log($"Очистка Discord завершена. Удалено каталогов кэша: {new DiscordCacheService().Clear()}.");
                break;
            case "restoreIpSet":
            case "ipset":
            {
                EnsureNoBlockedFlowsealRecovery();
                var installation = RequireInstallation();
                EnsureNoIpSetTransaction(installation);
                await _maintenance.UpdateIpSetListAsync(installation, token);
                Log("Список IPSet обновлён из Flowseal.");
                restartCandidate = true;
                break;
            }
            case "restoreFakes":
            {
                EnsureNoBlockedFlowsealRecovery();
                var root = RequireInstallation();
                EnsureNoIpSetTransaction(root);
                await new UpstreamDefaultsService().EnsureAsync(root.RootPath, root.Version, token);
                _fakes.RestoreDefaults(root.RootPath);
                RefreshFakes();
                Log("Стандартные Active Fakes восстановлены.");
                restartCandidate = true;
                break;
            }
            case "fixTcpTimestamps":
            {
                var ok = await new DiagnosticsService().EnableTcpTimestampsAsync(token);
                if (!ok) throw new InvalidOperationException("Не удалось включить TCP timestamps.");
                Log("TCP timestamps включены.");
                PushNotice("TCP timestamps включены.", "ok");
                await RunDiagnosticsAsync(token);
                break;
            }
            case "removeStaleWinDivert":
            {
                var ok = await new DiagnosticsService().RemoveStaleWinDivertAsync(_installation, token);
                if (!ok) throw new InvalidOperationException("Не удалось удалить остаточный драйвер WinDivert (возможно, он используется другим приложением или не относится к этой сборке).");
                Log("Остаточный драйвер WinDivert удалён.");
                PushNotice("Остаточный драйвер WinDivert удалён.", "ok");
                await RunDiagnosticsAsync(token);
                break;
            }
            case "removeConflictingServices":
            {
                var services = _lastDiagnosticsReport?.ConflictingServices ?? [];
                if (services.Count == 0)
                {
                    PushNotice("Конфликтующие bypass-службы не найдены.", "muted");
                    break;
                }

                var removed = await new DiagnosticsService().RemoveConflictingServicesAsync(services, token);
                if (removed.Count == 0)
                {
                    throw new InvalidOperationException("Не удалось удалить конфликтующие bypass-службы.");
                }

                Log($"Удалены конфликтующие службы: {string.Join(", ", removed)}.");
                PushNotice($"Удалены службы: {string.Join(", ", removed)}.", "ok");
                await RunDiagnosticsAsync(token);
                break;
            }
            case "recoverIpSet":
            {
                var installation = RequireInstallation();
                TcpProbeIpSetScope.Recover(installation);
                Log("Список IPSet восстановлен из резервной копии.");
                PushNotice("Список IPSet успешно восстановлен.", "ok");
                await RunDiagnosticsAsync(token);
                break;
            }
            default:
                throw new ArgumentException("Недопустимая операция обслуживания.");
        }

        ReadRuntime();
        var isRunning = _installation is not null && (_running > 0 || (OwnsService(_installation, _service) && _service.IsRunning));
        return new { restartRequired = restartCandidate && isRunning };
    }

    private void RefreshFakes()
    {
        var installation = _installation;
        _fakeCandidates = installation is null ? [] : _fakes.GetCandidates(installation.RootPath).ToArray();
        _discordFake = installation is null ? "" : _fakes.Detect(installation.RootPath, ActiveFakesService.Discord) ?? "";
        _gameFake = installation is null ? "" : _fakes.Detect(installation.RootPath, ActiveFakesService.Game) ?? "";
    }

    private static void EnsureNoIpSetTransaction(ZapretInstallation installation)
    {
        if (TcpProbeIpSetScope.HasPending(installation))
            throw new InvalidOperationException("Сначала восстановите список IPSet после предыдущей проверки.");
    }

    private string ReadEditableList(string id)
    {
        var path = ResolveListPath(id);
        var file = new FileInfo(path);
        if (!file.Exists) return "";
        if (file.Length > 64 * 1024 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Этот файл нельзя открыть во встроенном редакторе.");
        return File.ReadAllText(file.FullName);
    }

    private object SaveEditableList(ListChange change)
    {
        EnsureLiveOperation();
        if (change.Value is null || change.Value.Contains('\0') || Encoding.UTF8.GetByteCount(change.Value) > 64 * 1024 ||
            change.Id == "targets" && string.IsNullOrWhiteSpace(change.Value))
            throw new ArgumentException("Недопустимое содержимое списка.");
        var path = ResolveListPath(change.Id);
        if (!string.Equals(ReadEditableList(change.Id), change.Original, StringComparison.Ordinal))
            throw new InvalidOperationException("Список изменился после открытия редактора.");
        if (change.Id == "ipset") EnsureNoIpSetTransaction(RequireInstallation());
        AtomicFile.Write(path, Encoding.UTF8.GetBytes(change.Value));
        Log("Список сохранён.");

        ReadRuntime();
        var requiresRestart = change.Id is "include" or "exclude" or "subnets" or "ipset" &&
            _installation is not null && (_running > 0 || (OwnsService(_installation, _service) && _service.IsRunning));
        return new { restartRequired = requiresRestart };
    }

    private string ResolveListPath(string id)
    {
        if (id == "hosts")
            return Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");
        var installation = RequireInstallation();
        return id switch
        {
            "targets" => Path.Combine(installation.UtilsPath, "targets.txt"),
            "include" => Path.Combine(installation.ListsPath, "list-general-user.txt"),
            "exclude" => Path.Combine(installation.ListsPath, "list-exclude-user.txt"),
            "subnets" => Path.Combine(installation.ListsPath, "ipset-exclude-user.txt"),
            "ipset" => Path.Combine(installation.ListsPath, "ipset-all.txt"),
            _ => throw new ArgumentException("Неизвестный список.")
        };
    }

    private sealed record NetworkSettings(string Dns, string Primary, string Secondary, bool Doh, string DohUrl,
        string Ipset, bool AutoIpSet, string Game, string TcpPorts, string UdpPorts, string Youtube, string DiscordFake, string GameFake);
    private sealed record MaintenanceRequest([property: JsonRequired] string Tool);
    private sealed record ListRequest([property: JsonRequired] string Id);
    private sealed record ListChange([property: JsonRequired] string Id, [property: JsonRequired] string Value,
        [property: JsonRequired] string Original);
}
