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
        return new NetworkSettings(_settings.PreferredDnsProfileKey, _settings.CustomDnsPrimary ?? "",
            _settings.CustomDnsSecondary ?? "", _settings.DnsOverHttpsEnabled, _settings.CustomDnsDohTemplate ?? "",
            ipset switch { "loaded" => "loaded", "any" => "all", _ => "off" }, _settings.AutoUpdateIpSetOnStartupEnabled,
            game.Mode == "disabled" ? "off" : game.Mode, game.Tcp, game.Udp,
            youtube is null or "disabled" ? "off" : youtube[3..], _discordFake, _gameFake);
    }

    private async Task SaveNetworkAsync(NetworkSettings update, CancellationToken token)
    {
        EnsureLiveOperation();
        _ = settingsService.LoadForMigration();
        var current = ReadNetwork();
        if (current == update) return;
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
        var backups = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        if (gameChanged || youtubeChanged || ipSetChanged || discordFakeChanged || gameFakeChanged)
        {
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
                await _dns.ApplyProfileAsync(update.Dns, update.Primary, update.Secondary, update.Doh, update.DohUrl);

            var saved = settingsService.LoadForMigration();
            saved.PreferredDnsProfileKey = update.Dns;
            saved.CustomDnsPrimary = update.Primary;
            saved.CustomDnsSecondary = update.Secondary;
            saved.DnsOverHttpsEnabled = update.Doh && update.Dns != DnsService.SystemProfileKey;
            saved.CustomDnsDohTemplate = update.DohUrl;
            saved.AutoUpdateIpSetOnStartupEnabled = update.AutoIpSet;
            saved.HiddenConfigPaths ??= [];
            settingsService.SaveMigrated(saved);
            _settings = saved;
        }
        catch
        {
            foreach (var (path, original) in backups)
            {
                if (original is not null) AtomicFile.Write(path, original);
                else if (File.Exists(path)) File.Delete(path);
            }
            throw;
        }

        if (discordFakeChanged || gameFakeChanged) RefreshFakes();
        Log(backups.Count > 0 ? "Настройки сохранены. Для применения перезапустите профиль или службу." : "Настройки сети сохранены.");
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

    private async Task MaintainAsync(string tool, CancellationToken token)
    {
        EnsureLiveOperation();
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
                var installation = RequireInstallation();
                EnsureNoIpSetTransaction(installation);
                await _maintenance.UpdateIpSetListAsync(installation, token);
                Log("Список IPSet обновлён из Flowseal.");
                break;
            case "restoreFakes":
                var root = RequireInstallation();
                EnsureNoIpSetTransaction(root);
                await new UpstreamDefaultsService().EnsureAsync(root.RootPath, root.Version, token);
                _fakes.RestoreDefaults(root.RootPath);
                RefreshFakes();
                Log("Стандартные Active Fakes восстановлены.");
                break;
            default:
                throw new ArgumentException("Недопустимая операция обслуживания.");
        }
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

    private void SaveEditableList(ListChange change)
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
