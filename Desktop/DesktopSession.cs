using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using ZapretManager.Models;
using ZapretManager.Services;

namespace ZapretManager.Desktop;

internal sealed partial class DesktopSession(AppSettingsService settingsService, bool isolated)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 16
    };

    private readonly ZapretDiscoveryService _discovery = new();
    private readonly ZapretProcessService _processes = new();
    private readonly WindowsServiceManager _services = new();
    private readonly UpdateService _updates = new();
    private readonly ZapretReleaseCatalog _catalog = new();
    private readonly List<DiagnosticCheck> _checks = [];
    private readonly List<Activity> _activity = [];
    private AppSettings _settings = new();
    private ZapretInstallation? _installation;
    private ZapretReleaseCatalog.Release? _available;
    private TgWsProxyReleaseInfo? _telegramAvailable;
    private ServiceStatusInfo _service = new();
    private string? _selected;
    private int _running;
    private bool _ready;
    private string? _lastNotifiedVersion;

    public bool CloseToTray => _settings.CloseToTrayEnabled;
    public bool MinimizeToTray => _settings.MinimizeToTrayEnabled;
    public bool DiagnosticsRunning { get; private set; }
    public bool HasCriticalStartupError { get; private set; }
    public string? CriticalStartupError { get; private set; }
    public string? Operation { get; set; }
    public event Action? Changed;
    public event Action<string>? UpdateAvailable;

    public bool ShouldCheckAutomatically => !isolated && _settings.AutoCheckUpdatesEnabled && _installation is not null &&
        DateTime.UtcNow - (_settings.LastAutomaticUpdateCheckUtc ?? DateTime.MinValue) >= TimeSpan.FromHours(
            _settings.UpdateCheckIntervalValue switch { "1h" => 1, "6h" => 6, "12h" => 12, "24h" => 24, _ => 2 });

    public void Initialize()
    {
        if (_ready) return;
        try
        {
            _settings = settingsService.LoadForMigration();
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            HasCriticalStartupError = true;
            CriticalStartupError = "Не удалось прочитать файл настроек: " + ex.Message;
            _checks.Add(new DiagnosticCheck("Настройки", "error", "Не удалось прочитать файл настроек."));
        }
        _settings.HiddenConfigPaths ??= [];
        if (!string.IsNullOrWhiteSpace(_settings.LastInstallationPath))
        {
            _installation = _discovery.TryLoad(_settings.LastInstallationPath, out var error);
            if (error is not null) _checks.Add(new DiagnosticCheck("Установка Zapret", "warn", error));
        }
        if (!isolated && _installation is not null && TcpProbeIpSetScope.HasPending(_installation))
        {
            try { TcpProbeIpSetScope.Recover(_installation); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
            {
                _checks.Add(new DiagnosticCheck("Восстановление IPSet", "error", ex.Message));
            }
        }
        ResetSelection();
        RefreshFakes();
        _ready = true;
        RefreshRuntime();
    }

    public void RefreshRuntime()
    {
        if (!_ready || Operation is not null) return;
        var old = (_running, _service.IsInstalled, _service.IsRunning, _service.ProfileToken);
        ReadRuntime();
        if (old != (_running, _service.IsInstalled, _service.IsRunning, _service.ProfileToken))
        {
            Changed?.Invoke();
        }
    }

    public object Snapshot()
    {
        var installation = _installation;
        var serviceOwned = OwnsService(installation, _service);
        var running = _running > 0;
        var engine = installation?.Engine;
        var backupPath = !isolated && installation is not null ? _updates.TryGetStoredPreviousVersionPath(installation.RootPath) : null;
        var backup = backupPath is null ? null : _discovery.TryLoad(backupPath);
        var telegram = new TgWsProxyConfig();
        var telegramService = new TgWsProxyService();
        var executable = isolated ? null : telegramService.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
        if (executable is not null)
        {
            telegramService.SelectedExecutablePath = executable;
            telegram = telegramService.ReadConfig(migrate: false);
        }
        var theme = ApplicationThemeService.NormalizeThemeMode(_settings.ApplicationThemeMode);
        var runState = !running ? "stopped" : serviceOwned && _service.IsRunning ? "service" : "running";
        return new
        {
            zapret = runState,
            service = serviceOwned,
            telegramRunning = executable is not null && telegramService.IsRunning(executable),
            activeProfile = _selected ?? string.Empty,
            hidden = installation?.Profiles.Where(profile => _settings.HiddenConfigPaths.Contains(profile.FilePath, StringComparer.OrdinalIgnoreCase))
                .Select(profile => profile.FileName).ToArray() ?? [],
            components = new
            {
                zapret = new
                {
                    installation = Installation(installation),
                    backup = Installation(backup),
                    available = _available is null ? null : Release(_available),
                    path = installation?.RootPath ?? string.Empty
                },
                telegram = new Component(executable is null ? null : telegramService.GetInstalledVersion(executable) ?? "неизвестно",
                    _telegramAvailable?.LatestVersion ?? "", executable is not null && File.Exists(executable + ".old") ? "резервная копия" : null,
                    executable ?? ""),
                manager = new Component(typeof(DesktopSession).Assembly.GetName().Version?.ToString(3), string.Empty, null, AppContext.BaseDirectory)
            },
            suppressedZapretReleases = NotificationWatermarks(),
            telegram = new
            {
                telegram.Host, port = telegram.Port.ToString(CultureInfo.InvariantCulture), telegram.Secret,
                datacenters = string.Join("\n", telegram.DcIpRules), autostart = telegram.AutoStart,
                cloudflare = telegram.EnableCfProxy, domains = string.Join("\n", telegram.UserCfProxyDomains),
                domainsEnabled = telegram.UserCfProxyDomainEnabled, workerEnabled = telegram.WorkerEnabled,
                worker = string.Join(", ", telegram.WorkerDomains), http2 = telegram.Http2Enabled ?? true, noSecure = telegram.DisableTls ?? false,
                verbose = telegram.VerboseLogging, buffer = telegram.BufferKilobytes.ToString(CultureInfo.InvariantCulture),
                pool = telegram.PoolSize.ToString(CultureInfo.InvariantCulture), logSize = telegram.LogMaxMegabytes.ToString(CultureInfo.InvariantCulture),
                forceTestDc = telegram.ForceTestDc, checkUpdates = _settings.TgWsProxyAutoCheckUpdatesEnabled
            },
            network = ReadNetwork(),
            general = new GeneralSettings(theme, _settings.StartWithWindowsEnabled, CloseToTray, MinimizeToTray,
                _settings.AutoCheckUpdatesEnabled, _settings.UpdateCheckIntervalValue,
                _settings.ZapretUpdateChannel == "preview" ? "preview" : "stable"),
            fakeCandidates = _fakeCandidates,
            lists = new { targets = "", include = "", exclude = "", subnets = "", ipset = "", hosts = "" },
            runs = _runs,
            diagnostic = new { busy = DiagnosticsRunning, done = _checks.Count, checks = _checks.ToArray() },
            activity = _activity.ToArray(),
            logs = _activity.Select(item => $"{item.Time} {item.Text}").ToArray(),
            operation = Operation,
            notice = (object?)null
        };
    }

    public async Task<object?> ExecuteAsync(string operation, JsonElement payload, CancellationToken token)
    {
        switch (operation)
        {
            case "selectProfile":
                Select(RequireProfile(Read<Profile>(payload).Id));
                break;
            case "setHidden":
                SetHidden(Read<Hidden>(payload));
                break;
            case "startZapret":
                await StartAsync(Read<Start>(payload), token);
                break;
            case "stopZapret":
                Read<Empty>(payload);
                await StopAsync(token);
                break;
            case "setService":
                await SetServiceAsync(Read<Service>(payload));
                break;
            case "checkUpdates":
                await CheckUpdatesAsync(Read<UpdateCheck>(payload), token);
                break;
            case "loadZapretReleases":
                return await LoadCatalogAsync(Read<ReleaseQuery>(payload), token);
            case "zapretVersion":
                await ChangeInstallationAsync(Read<ChangeVersion>(payload), token);
                break;
            case "saveGeneral":
                SaveGeneral(Read<GeneralSettings>(payload));
                break;
            case "saveNetwork":
                await SaveNetworkAsync(Read<NetworkSettings>(payload), token);
                break;
            case "readList":
                return ReadEditableList(Read<ListRequest>(payload).Id);
            case "saveList":
                SaveEditableList(Read<ListChange>(payload));
                break;
            case "maintenance":
                await MaintainAsync(Read<MaintenanceRequest>(payload).Tool, token);
                break;
            case "runDiagnostics":
                Read<Empty>(payload);
                await RunDiagnosticsAsync(token);
                break;
            case "runProbe":
                await RunProbesAsync(Read<ProbeRequest>(payload), token);
                break;
            case "saveTelegram":
                SaveTelegram(Read<TelegramSettings>(payload));
                break;
            case "toggleTelegram":
                await ToggleTelegramAsync(Read<TelegramAction>(payload), token);
                break;
            case "component":
                await ChangeComponentAsync(Read<ComponentChange>(payload), token);
                break;
            default:
                throw new InvalidOperationException("Эта операция пока доступна в классическом окне ZapretManager.");
        }
        ReadRuntime();
        return null;
    }

    private static T Read<T>(JsonElement payload) => payload.Deserialize<T>(Json)
        ?? throw new JsonException("Ожидался объект параметров.");

    private async Task<object> LoadCatalogAsync(ReleaseQuery query, CancellationToken token)
    {
        if (query.Query is null || query.Query.Length > 80) throw new ArgumentException("Слишком длинный поисковый запрос.");
        var page = await _catalog.LoadAsync(query.Query.Trim(), query.IncludePrerelease, query.Cursor, token);
        if (_settings.ZapretUpdateChannel != "preview")
        {
            _available = page.LatestStable;
            Changed?.Invoke();
        }
        return new { releases = page.Releases.Select(Release).ToArray(), page.LatestStableTag, page.NextCursor };
    }

    private async Task CheckUpdatesAsync(UpdateCheck query, CancellationToken token)
    {
        if (query.Id == "telegram")
        {
            var proxy = new TgWsProxyService();
            _telegramAvailable = await proxy.GetReleaseInfoAsync(proxy.GetInstalledVersion(
                proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath)), token);
            Log($"Доступный релиз TG WS Proxy: {_telegramAvailable.LatestVersion}.");
            return;
        }
        if (query.Id is not null and not "zapret")
            throw new InvalidOperationException("Проверка обновлений этого компонента доступна в классическом окне.");
        var preview = _settings.ZapretUpdateChannel == "preview";
        _available = null;
        _available = await _catalog.GetChannelCandidateAsync(preview, token);
        Log($"Доступный релиз Zapret: {_available.Version}.");
        if (query.Automatic == true && _installation is not null && _available.Archive is not null &&
            ReleaseVersion.IsNewer(_available.Version, _installation.Version) &&
            (Watermark(preview) is not { } watermark || ReleaseVersion.IsNewer(_available.Version, watermark)) &&
            _available.Version != _lastNotifiedVersion)
        {
            _lastNotifiedVersion = _available.Version;
            UpdateAvailable?.Invoke(_available.Version);
        }
    }

    public async Task CheckScheduledUpdatesAsync(CancellationToken token)
    {
        _settings.LastAutomaticUpdateCheckUtc = DateTime.UtcNow;
        settingsService.SaveMigrated(_settings);
        await CheckUpdatesAsync(new UpdateCheck("zapret", true), token);
        Changed?.Invoke();
    }

    private string? Watermark(bool preview) =>
        preview ? _settings.ZapretPreviewNotificationWatermark : _settings.ZapretStableNotificationWatermark;

    private Dictionary<string, object> NotificationWatermarks()
    {
        var result = new Dictionary<string, object>();
        if (Watermark(false) is { } stable) result["stable"] = new { tag = stable, version = stable };
        if (Watermark(true) is { } preview) result["preview"] = new { tag = preview, version = preview };
        return result;
    }

    private async Task ChangeInstallationAsync(ChangeVersion request, CancellationToken token)
    {
        if (request.Action == "attach" && request.Tag is null && request.Path is null)
        {
            var path = PickFolder("Выберите папку со сборкой Zapret");
            if (path is null) return;
            _installation = _discovery.TryLoad(path, out var error)
                ?? throw new InvalidOperationException(error ?? "Не удалось подключить сборку Zapret.");
        }
        else if (request.Action is "install" or "manual" or "update" or "reinstall" or "rollback")
        {
            EnsureLiveOperation();
            ReadRuntime();
            if (_service.IsInstalled && !_service.BelongsTo(_installation))
                throw new InvalidOperationException("Зарегистрированная служба относится к другой установке Zapret.");
            if (_running > 0 && !_service.IsRunning)
                throw new InvalidOperationException("Сначала остановите вручную запущенный профиль Zapret.");
            if (request.Action == "rollback" && _service.IsInstalled)
                throw new InvalidOperationException("Для отката с установленной службой используйте классическое окно.");
            if (request.Path is not null || (request.Action != "manual" && request.Tag is not null))
                throw new ArgumentException("Недопустимые параметры изменения установки.");

            UpdateOperationResult result;
            if (request.Action == "rollback")
            {
                result = await _updates.RestorePreviousVersionAsync(RequireInstallation().RootPath, token);
            }
            else
            {
                var release = request.Action switch
                {
                    "manual" when request.Tag is not null => await _catalog.GetByTagAsync(request.Tag, token),
                    "manual" => throw new ArgumentException("Не выбран тег релиза."),
                    "reinstall" => await _catalog.GetByTagAsync(RequireInstallation().Version, token),
                    _ => await _catalog.GetChannelCandidateAsync(_settings.ZapretUpdateChannel == "preview", token)
                };
                if (release.Generation is null || release.Archive is null)
                    throw new InvalidOperationException("Для этого релиза нет подходящей сборки Windows.");
                if (request.Action == "update" && !ReleaseVersion.IsNewer(release.Version, RequireInstallation().Version))
                    throw new InvalidOperationException("Более новая версия для обновления недоступна.");

                if (_installation is null)
                {
                    var target = PickFolder("Выберите папку для установки Zapret");
                    if (target is null) return;
                    result = await _updates.InstallFreshAsync(target, release.Archive.DownloadUrl, release.Version, token, release.Archive.Digest);
                }
                else
                {
                    result = await _updates.ApplyUpdateAsync(_installation.RootPath, release.Archive.DownloadUrl, release.Version, token, release.Archive.Digest);
                }
            }
            _installation = _discovery.TryLoad(result.ActiveRootPath)
                ?? throw new InvalidOperationException("Папка после операции не прошла проверку.");
        }
        else
        {
            throw new InvalidOperationException("Для этой операции используйте классическое окно ZapretManager.");
        }
        ResetSelection();
        RefreshFakes();
        _runs.Clear();
        if ((request.Action is "manual" or "rollback") && _available?.Archive is not null &&
            ReleaseVersion.IsNewer(_available.Version, _installation.Version))
        {
            if (_settings.ZapretUpdateChannel == "preview") _settings.ZapretPreviewNotificationWatermark = _available.Version;
            else _settings.ZapretStableNotificationWatermark = _available.Version;
        }
        _settings.LastInstallationPath = _installation.RootPath;
        settingsService.SaveMigrated(_settings);
        Log($"Подключён Zapret {_installation.Version}.");
    }

    private async Task StartAsync(Start request, CancellationToken token)
    {
        EnsureLiveOperation();
        var installation = RequireInstallation();
        var profile = RequireProfile(request.Profile ?? _selected);
        if (TcpProbeIpSetScope.HasPending(installation))
            throw new InvalidOperationException("Сначала восстановите список IPSet после предыдущей проверки.");
        ReadRuntime();
        if (_service.IsRunning || _running > 0)
            throw new InvalidOperationException("Перед запуском остановите текущий профиль или службу Zapret.");
        await _processes.StartAsync(installation, profile, silentMode: true, token);
        await _processes.WaitForStateAsync(installation, true, token);
        _settings.LastStartedConfigPath = profile.FilePath;
        Select(profile);
        Log($"Запущен профиль «{profile.Name}».");
    }

    private async Task StopAsync(CancellationToken token)
    {
        EnsureLiveOperation();
        var installation = RequireInstallation();
        ReadRuntime();
        if (_service.IsRunning)
        {
            if (!OwnsService(installation, _service)) throw new InvalidOperationException("Служба относится к другой установке.");
            await _services.StopAsync();
        }
        else
        {
            await _processes.StopAsync(installation);
        }
        await _processes.WaitForStateAsync(installation, false, token);
        Log("Профиль Zapret остановлен.");
    }

    private async Task SetServiceAsync(Service request)
    {
        EnsureLiveOperation();
        var installation = RequireInstallation();
        ReadRuntime();
        if (_service.IsInstalled && !OwnsService(installation, _service))
            throw new InvalidOperationException("Служба относится к другой установке.");
        if (request.Enabled)
        {
            if (TcpProbeIpSetScope.HasPending(installation))
                throw new InvalidOperationException("Сначала восстановите список IPSet после предыдущей проверки.");
            if (_running > 0 && !_service.IsRunning)
                throw new InvalidOperationException("Перед установкой службы остановите ручной профиль.");
            var profile = RequireProfile(request.Profile ?? _selected);
            await _services.InstallAsync(installation, profile);
            Log($"Установлена служба для профиля «{profile.Name}».");
        }
        else
        {
            await _services.RemoveAsync();
            Log("Служба Zapret удалена.");
        }
    }

    private async Task RunDiagnosticsAsync(CancellationToken token)
    {
        DiagnosticsRunning = true;
        _checks.Clear();
        Changed?.Invoke();
        try
        {
            var diagnostics = await new DiagnosticsService().RunAsync(_installation, cancellationToken: token);
            _checks.AddRange(diagnostics.Items.Select(item => new DiagnosticCheck(item.Title, item.Severity switch
            {
                DiagnosticsSeverity.Success => "ok",
                DiagnosticsSeverity.Warning => "warn",
                _ => "error"
            }, item.Message)));
            Log("Диагностика завершена.");
        }
        finally
        {
            DiagnosticsRunning = false;
        }
    }

    private void SaveGeneral(GeneralSettings update)
    {
        if (update.Theme is not ("system" or "light" or "dark") || update.Interval is not ("1h" or "2h" or "6h" or "12h" or "24h") ||
            update.Channel is not ("stable" or "preview"))
            throw new ArgumentException("Недопустимые параметры приложения.");
        var settings = settingsService.LoadForMigration();
        if (!isolated && update.Startup != _settings.StartWithWindowsEnabled)
            new StartupRegistrationService().SetEnabled(update.Startup, useWebUi: true);
        settings.StartWithWindowsEnabled = update.Startup;
        settings.StartWithWindowsPreferenceInitialized = true;
        settings.ApplicationThemeMode = update.Theme;
        settings.CloseToTrayEnabled = update.CloseToTray;
        settings.MinimizeToTrayEnabled = update.MinimizeToTray;
        settings.AutoCheckUpdatesEnabled = update.Updates;
        settings.UpdateCheckIntervalValue = update.Interval;
        settings.ZapretUpdateChannel = update.Channel;
        settingsService.SaveMigrated(settings);
        if (_settings.ZapretUpdateChannel != settings.ZapretUpdateChannel)
        {
            _available = null;
            _lastNotifiedVersion = null;
        }
        settings.HiddenConfigPaths ??= [];
        _settings = settings;
        Log("Настройки сохранены.");
    }

    private void SetHidden(Hidden request)
    {
        if (request.Ids is null || request.Ids.Length is < 1 or > 200)
            throw new ArgumentException("Укажите профили для изменения.");
        var profiles = request.Ids.Select(RequireProfile).ToArray();
        var paths = _settings.HiddenConfigPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles)
        {
            if (request.IsHidden) paths.Add(profile.FilePath);
            else paths.Remove(profile.FilePath);
        }
        _settings.HiddenConfigPaths = paths.ToList();
        settingsService.SaveMigrated(_settings);
    }

    private void Select(ConfigProfile profile)
    {
        _settings.LastSelectedConfigPath = profile.FilePath;
        settingsService.SaveMigrated(_settings);
        _selected = profile.FileName;
    }

    private void ResetSelection()
    {
        _selected = (_installation?.Profiles.FirstOrDefault(profile =>
            string.Equals(profile.FilePath, _settings.LastSelectedConfigPath, StringComparison.OrdinalIgnoreCase))
            ?? _installation?.Profiles.FirstOrDefault())?.FileName;
    }

    private ConfigProfile RequireProfile(string? id) => RequireInstallation().Profiles.FirstOrDefault(profile =>
        string.Equals(profile.FileName, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("Профиль отсутствует в подключённой установке.");

    private ZapretInstallation RequireInstallation()
        => _installation ?? throw new InvalidOperationException("Сначала подключите папку Zapret.");

    private void EnsureLiveOperation()
    {
        if (isolated) throw new InvalidOperationException("Системные действия отключены при запуске с отдельной папкой настроек.");
    }

    private void ReadRuntime()
    {
        _service = isolated ? new ServiceStatusInfo() : _services.GetStatus();
        _running = isolated ? 0 : _processes.GetRunningProcessCount(_installation);
    }

    private void Log(string text)
    {
        _activity.Insert(0, new Activity(text, DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture), "ok"));
        if (_activity.Count > 50) _activity.RemoveAt(_activity.Count - 1);
    }

    internal static string GetManagerDisplayVersion()
    {
        var assembly = typeof(DesktopSession).Assembly;
        var informational = assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return (plus > 0 ? informational[..plus] : informational).Trim();
        }

        return assembly.GetName().Version?.ToString(3) ?? "2.0.0";
    }

    private static bool OwnsService(ZapretInstallation? installation, ServiceStatusInfo service) =>
        service.BelongsTo(installation);

    private static string? PickFolder(string title)
    {
        var picker = new OpenFolderDialog { Title = title };
        return picker.ShowDialog() == true ? picker.FolderName : null;
    }

    private static object? Installation(ZapretInstallation? installation) => installation is null ? null : new
    {
        identity = installation.RootPath + "|" + installation.Version,
        installation.Version,
        path = installation.RootPath,
        engine = new Engine(installation.Engine.Generation, installation.Engine.ExecutableName,
            installation.Engine.LuaPath is not null,
            new Capabilities(installation.Engine.SupportsYouTubeWs, installation.Engine.SupportsAdvancedGameFilter)),
        profiles = installation.Profiles.Select(profile => new { id = profile.FileName, profile.Name, file = profile.FileName, format = "BAT" })
    };

    private object Release(ZapretReleaseCatalog.Release release) => new
    {
        release.Tag, release.Version, release.PublishedAt, release.Prerelease,
        archive = release.Archive is null ? null : new { release.Archive.Name },
        compatibility = release.Generation is not null && release.Archive is not null
            ? new Compatibility(true, null)
            : new Compatibility(false, "Подходящая сборка Windows не найдена"),
        engine = release.Generation is { } generation
            ? new Engine(generation, generation == 2 ? ZapretEngine.SecondGenerationExecutable : ZapretEngine.FirstGenerationExecutable,
                generation == 2, null)
            : null,
        installedOrder = _installation is not null && ReleaseVersion.Parse(_installation.Version) is { } installed
            ? ReleaseVersion.Parse(release.Version)?.CompareTo(installed) : null
    };

    private sealed record Empty;
    private sealed record Profile([property: JsonRequired] string Id);
    private sealed record Start(string? Profile);
    private sealed record Service([property: JsonRequired] bool Enabled, string? Profile);
    private sealed record Hidden([property: JsonRequired] string[] Ids, [property: JsonPropertyName("hidden"), JsonRequired] bool IsHidden);
    private sealed record ReleaseQuery([property: JsonRequired] bool IncludePrerelease, [property: JsonRequired] string Query, string? Cursor);
    private sealed record ChangeVersion([property: JsonRequired] string Action, string? Tag, string? Path);
    private sealed record UpdateCheck(string? Id, bool? Automatic);
    private sealed record Component(string? Installed, string Available, string? Previous, string Path);
    private sealed record Engine(int Generation, string Executable, bool Lua, Capabilities? Capabilities);
    private sealed record Capabilities(bool YoutubeWs, bool AdvancedGameFilter);
    private sealed record Compatibility(bool Supported, string? Reason);
    private sealed record DiagnosticCheck(string Name, string Tone, string Detail);
    private sealed record Activity(string Text, string Time, string Tone);
    private sealed record GeneralSettings(
        [property: JsonRequired] string Theme, [property: JsonRequired] bool Startup,
        [property: JsonRequired] bool CloseToTray, [property: JsonRequired] bool MinimizeToTray,
        [property: JsonRequired] bool Updates, [property: JsonRequired] string Interval, [property: JsonRequired] string Channel);
}
