using System.Diagnostics;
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
    private readonly UpdateService _updates = new(isolated ? settingsService.SettingsDirectory : null);
    private readonly ZapretReleaseCatalog _catalog = new();
    private readonly ManagerUpdateService _managerUpdates = new(appDataRoot: isolated ? settingsService.SettingsDirectory : null);
    private readonly ComponentStateService _stateService = new();
    private readonly ProbeHistoryService _probeHistory = new(settingsService.SettingsDirectory);
    private readonly List<DiagnosticCheck> _checks = [];
    private readonly object _diagnosticsGate = new();
    private readonly List<Activity> _activity = [];
    private int _diagnosticsCompleted;
    private int _diagnosticsTotal;
    private string? _diagnosticsCurrentCheck;
    private string _diagnosticsStatus = "idle";
    private AppSettings _settings = new();
    private ZapretInstallation? _installation;
    private ZapretReleaseCatalog.Release? _available;
    private TgWsProxyReleaseInfo? _telegramAvailable;
    private ManagerUpdateInfo? _managerAvailable;
    private string? _zapretCheckError;
    private string? _telegramCheckError;
    private string? _managerCheckError;
    private DiagnosticsReport? _lastDiagnosticsReport;
    private ServiceStatusInfo _service = new();
    private string? _selected;
    private string? _activeManualProfileFileName;
    private int _running;
    private bool _ready;
    private string? _lastNotifiedZapretVersion;
    private string? _lastNotifiedTelegramVersion;
    private string? _lastNotifiedManagerVersion;
    private int _noticeSerial;
    private NoticeMessage? _lastNotice;
    private string? _flowsealRecoveryError;
    private string? _flowsealRecoveryDetails;

    public bool CloseToTray => _settings.CloseToTrayEnabled;
    public bool MinimizeToTray => _settings.MinimizeToTrayEnabled;
    public bool DiagnosticsRunning { get; private set; }
    public bool HasCriticalStartupError { get; private set; }
    public string? CriticalStartupError { get; private set; }
    public bool HasBlockedFlowsealRecovery => !string.IsNullOrWhiteSpace(_flowsealRecoveryError);
    public string? BlockedFlowsealRecoveryMessage => _flowsealRecoveryError;
    public string? Operation { get; set; }
    public Func<bool>? IsWindowVisibleProvider { get; set; }
    public event Action? Changed;
    public event Action<string>? UpdateAvailable;
    public event Action? ShutdownRequested;

    public bool ShouldCheckAutomatically => !isolated && _settings.AutoCheckUpdatesEnabled &&
        DateTime.UtcNow - (_settings.LastAutomaticUpdateCheckUtc ?? DateTime.MinValue) >= TimeSpan.FromHours(
            _settings.UpdateCheckIntervalValue switch { "1h" => 1, "6h" => 6, "12h" => 12, "24h" => 24, _ => 2 });

    public void Initialize(string? activeUpdateTransactionId = null)
    {
        if (_ready) return;
        try
        {
            if (!isolated)
            {
                settingsService.EnsureLegacySnapshotOnStartup();
            }
            _settings = settingsService.LoadForMigration();
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            HasCriticalStartupError = true;
            CriticalStartupError = "Не удалось прочитать файл настроек: " + ex.Message;
            _checks.Add(new DiagnosticCheck("Настройки", "error", "Не удалось прочитать файл настроек."));
        }

        _settings.HiddenConfigPaths ??= [];
        _settings.CustomTargetGroups ??= [];
        _settings.SelectedTargetGroupKeys ??= [];

        if (DnsService.IsRemovedLegacyProfileKey(_settings.PreferredDnsProfileKey))
        {
            const string removedDnsNotice = "Встроенный профиль XBOX DNS удалён, так как сервис больше не работает. Фактические настройки DNS Windows не изменялись — при необходимости выберите другой профиль на вкладке «Сеть».";
            Log(removedDnsNotice, "warn");
            PushNotice(removedDnsNotice, "warn");
        }

        if (!string.IsNullOrWhiteSpace(_settings.LastInstallationPath))
        {
            if (!isolated)
            {
                try
                {
                    var recovery = _updates.RecoverIncompleteTransaction(_settings.LastInstallationPath);
                    if (recovery.IsBlocked)
                    {
                        _flowsealRecoveryError = recovery.Message ?? "Обнаружена незавершённая операция Zapret. Восстановление требуется до дальнейших действий.";
                        _flowsealRecoveryDetails = recovery.Details;
                        _checks.Add(new DiagnosticCheck(
                            "Аварийное восстановление Zapret",
                            "error",
                            _flowsealRecoveryError,
                            Action: _flowsealRecoveryDetails));
                        Log(_flowsealRecoveryError, "error");
                        PushNotice(_flowsealRecoveryError, "error");
                    }
                    else if (recovery.Recovered && !string.IsNullOrWhiteSpace(recovery.Message))
                    {
                        Log(recovery.Message, "warn");
                        PushNotice(recovery.Message, "warn");
                    }
                }
                catch (Exception ex)
                {
                    _flowsealRecoveryError = "Ошибка аварийного восстановления Zapret: " + ex.Message;
                    _checks.Add(new DiagnosticCheck(
                        "Аварийное восстановление Zapret",
                        "error",
                        _flowsealRecoveryError));
                    Log(_flowsealRecoveryError, "error");
                    PushNotice(_flowsealRecoveryError, "error");
                }
            }

            _installation = _discovery.TryLoad(_settings.LastInstallationPath, out var error);
            if (error is not null) _checks.Add(new DiagnosticCheck("Установка Zapret", "warn", error));
        }

        if (!isolated && _installation is not null && TcpProbeIpSetScope.HasPending(_installation))
        {
            try { TcpProbeIpSetScope.Recover(_installation); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
            {
                _checks.Add(new DiagnosticCheck("Восстановление IPSet", "error", ex.Message, Repair: "recoverIpSet", RepairLabel: "Восстановить IPSet"));
            }
        }

        if (!isolated && !string.IsNullOrWhiteSpace(Environment.ProcessPath))
        {
            var managerRecovery = _managerUpdates.InspectInterruptedTransactions(
                Environment.ProcessPath,
                activeTransactionId: activeUpdateTransactionId,
                currentDisplayVersion: GetManagerDisplayVersion());
            if (!string.IsNullOrWhiteSpace(managerRecovery.NoticeMessage))
            {
                var tone = managerRecovery.NoticeTone ?? "warn";
                Log(managerRecovery.NoticeMessage, tone);
                PushNotice(managerRecovery.NoticeMessage, tone);
                if (managerRecovery.HasBlockedTransaction)
                {
                    _checks.Add(new DiagnosticCheck(
                        "Обновление ZapretManager",
                        tone,
                        managerRecovery.NoticeMessage,
                        Action: managerRecovery.DiagnosticDetails));
                }
            }
        }

        ResetSelection();
        RefreshFakes();
        LoadPersistedProbeHistory();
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
        var backupPath = !isolated && installation is not null ? _updates.TryGetStoredPreviousVersionPath(installation.RootPath) : null;
        var backup = backupPath is null ? null : _discovery.TryLoad(backupPath);
        var telegram = new TgWsProxyConfig();
        var telegramService = CreateTgWsProxyService();
        var executable = isolated ? null : telegramService.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
        if (executable is not null)
        {
            telegramService.SelectedExecutablePath = executable;
            telegram = telegramService.ReadConfig(migrate: false);
        }

        var theme = ApplicationThemeService.NormalizeThemeMode(_settings.ApplicationThemeMode);
        var runState = !running ? "stopped" : serviceOwned && _service.IsRunning ? "service" : "running";
        var managerDir = !string.IsNullOrWhiteSpace(Environment.ProcessPath)
            ? Path.GetDirectoryName(Path.GetFullPath(Environment.ProcessPath)) ?? AppContext.BaseDirectory
            : AppContext.BaseDirectory;

        DiagnosticCheck[] checksCopy;
        int diagDone;
        int diagTotal;
        string? diagCurrent;
        string diagStatus;
        bool diagBusy;
        lock (_diagnosticsGate)
        {
            checksCopy = [.. _checks];
            diagDone = _diagnosticsCompleted;
            diagTotal = _diagnosticsTotal;
            diagCurrent = _diagnosticsCurrentCheck;
            diagStatus = _diagnosticsStatus;
            diagBusy = DiagnosticsRunning;
        }

        var telegramInstalledVersion = executable is null ? null : telegramService.GetInstalledVersion(executable) ?? "неизвестно";
        var managerInstalledVersion = GetManagerDisplayVersion();

        var zapretComparison = EvaluateComponentComparison(
            isInstalled: installation is not null,
            installedVersion: installation?.Version,
            availableVersion: _available?.Version,
            candidateCompatible: _available?.Archive is not null && _available.Generation is not null,
            checkError: _zapretCheckError);
        var telegramComparison = EvaluateComponentComparison(
            isInstalled: executable is not null,
            installedVersion: telegramInstalledVersion,
            availableVersion: _telegramAvailable?.LatestVersion,
            candidateCompatible: !string.IsNullOrWhiteSpace(_telegramAvailable?.LatestVersion),
            checkError: _telegramCheckError);
        var managerComparison = EvaluateComponentComparison(
            isInstalled: true,
            installedVersion: managerInstalledVersion,
            availableVersion: _managerAvailable?.LatestVersion,
            candidateCompatible: !string.IsNullOrWhiteSpace(_managerAvailable?.LatestVersion),
            checkError: _managerCheckError);

        return new
        {
            zapret = runState,
            service = serviceOwned,
            telegramRunning = executable is not null && telegramService.IsRunning(executable),
            activeProfile = _selected ?? string.Empty,
            runningProfile = ResolveDisplayedRunningProfile(installation, serviceOwned, running),
            hidden = installation?.Profiles.Where(profile => _settings.HiddenConfigPaths.Contains(profile.FilePath, StringComparer.OrdinalIgnoreCase))
                .Select(profile => profile.FileName).ToArray() ?? [],
            components = new
            {
                zapret = new
                {
                    installation = Installation(installation),
                    backup = Installation(backup),
                    available = _available is null ? null : Release(_available),
                    path = installation?.RootPath ?? string.Empty,
                    updateAvailable = zapretComparison.UpdateAvailable,
                    comparisonStatus = zapretComparison.Status,
                    checkError = zapretComparison.Error
                },
                telegram = new Component(
                    telegramInstalledVersion,
                    _telegramAvailable?.LatestVersion ?? "",
                    executable is not null && File.Exists(executable + ".old") ? "резервная копия" : null,
                    executable ?? "",
                    telegramComparison.UpdateAvailable,
                    telegramComparison.Status,
                    telegramComparison.Error),
                manager = new Component(
                    managerInstalledVersion,
                    _managerAvailable?.LatestVersion ?? "",
                    null,
                    managerDir,
                    managerComparison.UpdateAvailable,
                    managerComparison.Status,
                    managerComparison.Error)
            },
            suppressedZapretReleases = NotificationWatermarks(),
            targetGroups = BuildTargetGroupsSnapshot(),
            telegram = new
            {
                telegram.Host,
                port = telegram.Port.ToString(CultureInfo.InvariantCulture),
                telegram.Secret,
                datacenters = string.Join("\n", telegram.DcIpRules),
                autostart = telegram.AutoStart,
                cloudflare = telegram.EnableCfProxy,
                domains = string.Join("\n", telegram.UserCfProxyDomains),
                domainsEnabled = telegram.UserCfProxyDomainEnabled,
                workerEnabled = telegram.WorkerEnabled,
                worker = string.Join(", ", telegram.WorkerDomains),
                http2 = telegram.Http2Enabled ?? true,
                noSecure = telegram.DisableTls ?? false,
                verbose = telegram.VerboseLogging,
                buffer = telegram.BufferKilobytes.ToString(CultureInfo.InvariantCulture),
                pool = telegram.PoolSize.ToString(CultureInfo.InvariantCulture),
                logSize = telegram.LogMaxMegabytes.ToString(CultureInfo.InvariantCulture),
                forceTestDc = telegram.ForceTestDc,
                checkUpdates = _settings.TgWsProxyAutoCheckUpdatesEnabled
            },
            network = ReadNetwork(),
            general = new GeneralSettings(
                theme,
                _settings.StartWithWindowsEnabled,
                CloseToTray,
                MinimizeToTray,
                _settings.AutoCheckUpdatesEnabled,
                _settings.UpdateCheckIntervalValue,
                _settings.ZapretUpdateChannel == "preview" ? "preview" : "stable"),
            fakeCandidates = _fakeCandidates,
            lists = new { targets = "", include = "", exclude = "", subnets = "", ipset = "", hosts = "" },
            runs = _runs,
            probeHistory = _historyRuns.ToArray(),
            diagnostic = new
            {
                busy = diagBusy,
                done = diagDone,
                total = diagTotal > 0 ? diagTotal : checksCopy.Length,
                currentCheck = diagCurrent,
                status = diagStatus,
                checks = checksCopy
            },
            activity = _activity.ToArray(),
            logs = _activity.Select(item => $"{item.Time} {item.Text}").ToArray(),
            operation = Operation,
            notice = _lastNotice
        };
    }

    public async Task<object?> ExecuteAsync(string operation, JsonElement payload, CancellationToken token)
    {
        object? result = null;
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
            case "restartZapret":
                Read<Empty>(payload);
                await RestartActiveZapretAsync(token);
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
                result = await ChangeInstallationAsync(Read<ChangeVersion>(payload), token);
                break;
            case "saveGeneral":
                SaveGeneral(Read<GeneralSettings>(payload));
                break;
            case "saveNetwork":
                result = await SaveNetworkAsync(Read<NetworkSettings>(payload), token);
                break;
            case "readList":
                return ReadEditableList(Read<ListRequest>(payload).Id);
            case "saveList":
                result = SaveEditableList(Read<ListChange>(payload));
                break;
            case "maintenance":
                result = await MaintainAsync(Read<MaintenanceRequest>(payload).Tool, token);
                break;
            case "runDiagnostics":
                Read<Empty>(payload);
                await RunDiagnosticsAsync(token);
                break;
            case "runProbe":
                await RunProbesAsync(Read<ProbeRequest>(payload), token);
                break;
            case "saveTargetGroups":
                SaveTargetGroups(Read<TargetGroupsSaveRequest>(payload));
                break;
            case "saveTelegram":
                SaveTelegram(Read<TelegramSettings>(payload));
                break;
            case "toggleTelegram":
                await ToggleTelegramAsync(Read<TelegramAction>(payload), token);
                break;
            case "autoTelegram":
                await RunAutomaticTelegramAsync(Read<TelegramSettings>(payload), token);
                break;
            case "testCloudflare":
                result = await TestCloudflareAsync(Read<CloudflareTestRequest>(payload), token);
                break;
            case "readTelegramLog":
                Read<Empty>(payload);
                return ReadTelegramLog();
            case "readLicenses":
                Read<Empty>(payload);
                return ReadEmbeddedLicenses();
            case "openTelegramLink":
                Read<Empty>(payload);
                OpenTelegramProxyLink();
                break;
            case "openFolder":
                OpenComponentFolder(Read<FolderRequest>(payload).Id);
                break;
            case "component":
                await ChangeComponentAsync(Read<ComponentChange>(payload), token);
                break;
            default:
                throw new InvalidOperationException("Неизвестная операция.");
        }

        ReadRuntime();
        return result;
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
        var automatic = query.Automatic == true;
        var checkAll = string.IsNullOrWhiteSpace(query.Id);
        if (!checkAll && query.Id is not ("zapret" or "telegram" or "manager"))
        {
            throw new ArgumentException("Неизвестный компонент для проверки обновлений.");
        }

        var errors = new List<string>();
        var foundUpdates = new List<string>();

        if (checkAll || query.Id == "zapret")
        {
            try
            {
                var preview = _settings.ZapretUpdateChannel == "preview";
                _available = await _catalog.GetChannelCandidateAsync(preview, token);
                _zapretCheckError = null;
                Log($"Доступный релиз Zapret: {_available.Version}.");

                // Clear watermark automatically when a newer release than the suppressed watermark appears.
                var watermark = Watermark(preview);
                if (!string.IsNullOrWhiteSpace(watermark) &&
                    ReleaseVersion.IsNewer(_available.Version, watermark))
                {
                    if (preview) _settings.ZapretPreviewNotificationWatermark = null;
                    else _settings.ZapretStableNotificationWatermark = null;
                    settingsService.SaveMigrated(_settings);
                    watermark = null;
                }

                if (_installation is not null && _available.Archive is not null &&
                    ReleaseVersion.IsNewer(_available.Version, _installation.Version))
                {
                    var suppressedForAuto = automatic && watermark is not null &&
                        !ReleaseVersion.IsNewer(_available.Version, watermark);
                    if (!suppressedForAuto)
                    {
                        foundUpdates.Add($"Zapret {_available.Version}");
                        if (automatic && _available.Version != _lastNotifiedZapretVersion)
                        {
                            _lastNotifiedZapretVersion = _available.Version;
                            UpdateAvailable?.Invoke($"Доступен Zapret {_available.Version}.");
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var shortErr = DialogService.GetShortDisplayMessage(ex, "ошибка");
                _zapretCheckError = shortErr;
                errors.Add($"Zapret ({shortErr})");
                if (!checkAll) throw;
            }
        }

        if (checkAll || query.Id == "telegram")
        {
            var proxy = CreateTgWsProxyService();
            var executable = isolated ? null : proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
            var shouldCheckTg = !checkAll || (executable is not null && (!automatic || _settings.TgWsProxyAutoCheckUpdatesEnabled));
            if (shouldCheckTg)
            {
                try
                {
                    var installedVersion = proxy.GetInstalledVersion(executable);
                    _telegramAvailable = await proxy.GetReleaseInfoAsync(installedVersion, token);
                    _telegramCheckError = null;
                    Log($"Доступный релиз TG WS Proxy: {_telegramAvailable.LatestVersion}.");
                    if (executable is not null && _telegramAvailable.IsUpdateAvailable)
                    {
                        foundUpdates.Add($"TG WS Proxy {_telegramAvailable.LatestVersion}");
                        if (automatic && _telegramAvailable.LatestVersion != _lastNotifiedTelegramVersion)
                        {
                            _lastNotifiedTelegramVersion = _telegramAvailable.LatestVersion;
                            UpdateAvailable?.Invoke($"Доступен TG WS Proxy {_telegramAvailable.LatestVersion}.");
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var shortErr = DialogService.GetShortDisplayMessage(ex, "ошибка");
                    _telegramCheckError = shortErr;
                    errors.Add($"TG WS Proxy ({shortErr})");
                    if (!checkAll) throw;
                }
            }
        }

        if (checkAll || query.Id == "manager")
        {
            try
            {
                _managerAvailable = await _managerUpdates.GetUpdateInfoAsync(GetManagerDisplayVersion(), token);
                _managerCheckError = null;
                Log($"Доступный релиз ZapretManager: {_managerAvailable.LatestVersion}.");
                if (_managerAvailable.IsUpdateAvailable)
                {
                    foundUpdates.Add($"ZapretManager {_managerAvailable.LatestVersion}");
                    if (automatic && _managerAvailable.LatestVersion != _lastNotifiedManagerVersion)
                    {
                        _lastNotifiedManagerVersion = _managerAvailable.LatestVersion;
                        UpdateAvailable?.Invoke($"Доступен ZapretManager {_managerAvailable.LatestVersion}.");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var shortErr = DialogService.GetShortDisplayMessage(ex, "ошибка");
                _managerCheckError = shortErr;
                errors.Add($"ZapretManager ({shortErr})");
                if (!checkAll) throw;
            }
        }

        if (!automatic)
        {
            if (errors.Count > 0 && foundUpdates.Count == 0)
            {
                PushNotice($"Часть источников недоступна: {string.Join(", ", errors)}.", "warn");
            }
            else if (foundUpdates.Count > 0)
            {
                PushNotice($"Доступны обновления: {string.Join(", ", foundUpdates)}.", "ok");
            }
            else
            {
                PushNotice("Установленные компоненты актуальны.", "ok");
            }
        }
    }

    public async Task CheckScheduledUpdatesAsync(CancellationToken token)
    {
        _settings.LastAutomaticUpdateCheckUtc = DateTime.UtcNow;
        settingsService.SaveMigrated(_settings);
        await CheckUpdatesAsync(new UpdateCheck(null, true), token);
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

    private async Task<object?> ChangeInstallationAsync(ChangeVersion request, CancellationToken token)
    {
        if (request.Action == "attach" && request.Tag is null && request.Path is null)
        {
            var path = PickFolder("Выберите папку со сборкой Zapret");
            if (path is null) return null;
            var validation = _discovery.ValidateInstallation(path);
            if (!validation.IsCompatible || validation.Installation is null)
            {
                throw new InvalidOperationException(validation.PrimaryMessage);
            }

            _installation = validation.Installation;
        }
        else if (request.Action == "discover" && request.Tag is null && request.Path is null)
        {
            var found = await Task.Run(() => _discovery.DiscoverQuick(Directory.GetCurrentDirectory()), token);
            if (found is null)
            {
                throw new InvalidOperationException("Автоматический поиск не нашёл рабочую папку Zapret. Выберите папку вручную.");
            }

            var validation = _discovery.ValidateInstallation(found.RootPath);
            if (!validation.IsCompatible || validation.Installation is null)
            {
                throw new InvalidOperationException($"Найдена папка {found.RootPath}, но она не прошла проверку: {validation.PrimaryMessage}");
            }

            _installation = validation.Installation;
            PushNotice($"Найдена сборка Zapret {_installation.Version} в {_installation.RootPath}.", "ok");
        }
        else if (request.Action == "remove")
        {
            EnsureLiveOperation();
            EnsureNoBlockedFlowsealRecovery();
            await DeleteZapretInstallationAsync(request.KeepUserData == true, token);
            return null;
        }
        else if (request.Action is "install" or "manual" or "update" or "reinstall" or "rollback")
        {
            EnsureLiveOperation();
            EnsureNoBlockedFlowsealRecovery();
            ReadRuntime();
            if (request.Path is not null || (request.Action != "manual" && request.Tag is not null))
            {
                throw new ArgumentException("Недопустимые параметры изменения установки.");
            }

            ZapretStateSnapshot? priorState = null;
            if (_installation is not null)
            {
                priorState = _stateService.CaptureZapretState(
                    _installation,
                    _selected,
                    _activeManualProfileFileName,
                    _settings.LastStartedConfigPath,
                    requireUnambiguousRunningProfile: true);

                if (priorState.Service.IsRegistered && !priorState.Service.BelongsToInstallation)
                {
                    throw new InvalidOperationException("Зарегистрированная служба относится к другой установке Zapret.");
                }
            }

            var previousSelectedFileName = _selected;
            var previousHiddenNames = _installation is null
                ? []
                : _installation.Profiles
                    .Where(profile => _settings.HiddenConfigPaths.Contains(profile.FilePath, StringComparer.OrdinalIgnoreCase))
                    .Select(profile => profile.FileName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

            UpdateOperationResult result;
            try
            {
                if (request.Action == "rollback")
                {
                    result = await _updates.RestorePreviousVersionAsync(
                        RequireInstallation().RootPath,
                        priorState,
                        request.ReplacementProfile,
                        token);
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
                    {
                        throw new InvalidOperationException("Для этого релиза нет подходящей сборки Windows.");
                    }
                    if (request.Action == "update" && !ReleaseVersion.IsNewer(release.Version, RequireInstallation().Version))
                    {
                        throw new InvalidOperationException("Более новая версия для обновления недоступна.");
                    }

                    if (_installation is null)
                    {
                        var target = PickFolder("Выберите папку для установки Zapret");
                        if (target is null) return null;
                        result = await _updates.InstallFreshAsync(target, release.Archive.DownloadUrl, release.Version, token, release.Archive.Digest);
                    }
                    else
                    {
                        result = await _updates.ApplyUpdateAsync(
                            _installation.RootPath,
                            release.Archive.DownloadUrl,
                            release.Version,
                            priorState,
                            request.ReplacementProfile,
                            token,
                            release.Archive.Digest,
                            operationKind: request.Action);
                    }
                }
            }
            catch (MissingActiveProfileException missing)
            {
                return new
                {
                    missingProfile = missing.MissingProfileFileName,
                    missingProfileName = missing.MissingProfileName,
                    targetVersion = missing.TargetVersion,
                    availableProfiles = missing.AvailableProfiles
                };
            }

            _installation = _discovery.TryLoad(result.ActiveRootPath)
                ?? throw new InvalidOperationException("Папка после операции не прошла проверку.");

            // Preserve hidden profile selections by filename across updates/rollbacks.
            _settings.HiddenConfigPaths = _installation.Profiles
                .Where(profile => previousHiddenNames.Contains(profile.FileName))
                .Select(profile => profile.FilePath)
                .ToList();

            // Preserve selected profile if present in the new build; if removed (and not running), warn clearly!
            var matchedSelected = _installation.Profiles.FirstOrDefault(profile =>
                string.Equals(profile.FileName, request.ReplacementProfile ?? previousSelectedFileName, StringComparison.OrdinalIgnoreCase));
            if (matchedSelected is not null)
            {
                _settings.LastSelectedConfigPath = matchedSelected.FilePath;
                _selected = matchedSelected.FileName;
            }
            else if (!string.IsNullOrWhiteSpace(previousSelectedFileName))
            {
                _settings.LastSelectedConfigPath = null;
                _selected = null;
                PushNotice($"Ранее выбранный профиль «{previousSelectedFileName}» отсутствует в Zapret {_installation.Version}. Выберите новый профиль.", "warn");
            }

            if (priorState?.RuntimeMode == ZapretRuntimeMode.Manual)
            {
                var runningAfter = _installation.Profiles.FirstOrDefault(profile =>
                    string.Equals(profile.FileName, request.ReplacementProfile ?? priorState.RunningProfileFileName, StringComparison.OrdinalIgnoreCase));
                _activeManualProfileFileName = runningAfter?.FileName;
                if (runningAfter is not null) _settings.LastStartedConfigPath = runningAfter.FilePath;
            }

            if (result.Warnings.Count > 0)
            {
                PushNotice(string.Join(" ", result.Warnings), "warn");
            }
        }
        else
        {
            throw new InvalidOperationException("Недопустимая операция для компонента Zapret.");
        }

        if (request.Action is "attach" or "discover")
        {
            if (_installation is not null &&
                !string.Equals(_installation.RootPath, _settings.LastInstallationPath, StringComparison.OrdinalIgnoreCase))
            {
                _flowsealRecoveryError = null;
                _flowsealRecoveryDetails = null;
            }
            ResetSelection();
        }

        RefreshFakes();
        _runs.Clear();
        LoadPersistedProbeHistory();

        var connected = RequireInstallation();
        if ((request.Action is "manual" or "rollback") && _available?.Archive is not null &&
            ReleaseVersion.IsNewer(_available.Version, connected.Version))
        {
            if (_settings.ZapretUpdateChannel == "preview") _settings.ZapretPreviewNotificationWatermark = _available.Version;
            else _settings.ZapretStableNotificationWatermark = _available.Version;
        }

        _settings.LastInstallationPath = connected.RootPath;
        settingsService.SaveMigrated(_settings);
        Log($"Подключён Zapret {connected.Version}.");
        return null;
    }

    private async Task DeleteZapretInstallationAsync(bool keepUserData, CancellationToken token)
    {
        var installation = RequireInstallation();
        UpdateService.InspectInstallationOwnership(installation.RootPath);

        ReadRuntime();
        if (_service.IsInstalled && OwnsService(installation, _service))
        {
            await _services.RemoveAsync();
        }

        await _processes.StopCheckUpdatesShellsAsync(installation);
        await _processes.StopAsync(installation);
        await _processes.StopProcessesUsingInstallationAsync(installation);
        await _processes.WaitForStateAsync(installation, shouldBeRunning: false, token);

        var preservedService = new PreservedUserDataService(isolated ? settingsService.SettingsDirectory : null);
        var preservedCount = 0;
        if (keepUserData)
        {
            preservedCount = preservedService.BackupFromInstallation(installation);
        }
        else
        {
            preservedService.Clear();
            try { await _maintenance.RemoveManagedHostsBlockAsync(token); }
            catch { }
        }

        await _updates.DeleteStoredPreviousVersionAsync(installation.RootPath, token);
        if (Directory.Exists(installation.RootPath))
        {
            StorageCleanupService.TryDeleteDirectoryWithin(
                installation.RootPath,
                Directory.GetParent(installation.RootPath)?.FullName ?? installation.RootPath);
        }

        _settings.LastInstallationPath = null;
        _settings.LastSelectedConfigPath = null;
        _settings.LastStartedConfigPath = null;
        _settings.LastInstalledServiceConfigPath = null;
        _settings.LastInstalledServiceProfileName = null;
        _settings.LastInstalledServiceProfileFileName = null;
        _settings.HiddenConfigPaths.Clear();
        settingsService.SaveMigrated(_settings);

        _installation = null;
        _selected = null;
        _activeManualProfileFileName = null;
        _runs.Clear();
        RefreshFakes();

        var msg = keepUserData
            ? $"Zapret удалён. Сохранено пользовательских файлов: {preservedCount}."
            : "Zapret и связанные файлы удалены.";
        Log(msg);
        PushNotice(msg, "ok");
    }

    private async Task StartAsync(Start request, CancellationToken token)
    {
        EnsureLiveOperation();
        EnsureNoBlockedFlowsealRecovery();
        var installation = RequireInstallation();
        var profile = RequireProfile(request.Profile ?? _selected);
        if (TcpProbeIpSetScope.HasPending(installation))
            throw new InvalidOperationException("Сначала восстановите список IPSet после предыдущей проверки.");
        ReadRuntime();
        if (_service.IsRunning || _running > 0)
            throw new InvalidOperationException("Перед запуском остановите текущий профиль или службу Zapret.");
        await _processes.StartAsync(installation, profile, silentMode: true, token);
        await _processes.WaitForStateAsync(installation, true, token);
        _activeManualProfileFileName = profile.FileName;
        _settings.LastStartedConfigPath = profile.FilePath;
        Select(profile);
        Log($"Запущен профиль «{profile.Name}».");
    }

    private async Task StopAsync(CancellationToken token)
    {
        EnsureLiveOperation();
        EnsureNoBlockedFlowsealRecovery();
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
        _activeManualProfileFileName = null;
        Log("Профиль Zapret остановлен.");
    }

    private async Task RestartActiveZapretAsync(CancellationToken token)
    {
        EnsureLiveOperation();
        EnsureNoBlockedFlowsealRecovery();
        var installation = RequireInstallation();
        if (TcpProbeIpSetScope.HasPending(installation))
        {
            throw new InvalidOperationException("Сначала восстановите список IPSet после предыдущей проверки.");
        }

        var snapshot = _stateService.CaptureZapretState(
            installation,
            _selected,
            _activeManualProfileFileName,
            _settings.LastStartedConfigPath,
            requireUnambiguousRunningProfile: true);

        if (snapshot.RuntimeMode == ZapretRuntimeMode.Stopped)
        {
            PushNotice("Zapret остановлен — перезапуск не требуется.", "muted");
            return;
        }

        if (snapshot.RuntimeMode == ZapretRuntimeMode.Service)
        {
            await _services.StopAsync();
            await _processes.WaitForStateAsync(installation, false, token);
            await _services.StartAsync();
            await _processes.WaitForStateAsync(installation, true, token);
            Log("Служба Zapret перезапущена с новыми настройками.");
            PushNotice("Служба Zapret перезапущена. Настройки применены.", "ok");
            return;
        }

        var runningProfile = ComponentStateService.FindProfile(installation, snapshot.RunningProfileFileName)
            ?? throw new InvalidOperationException("Не удалось определить активный профиль для перезапуска.");

        await _processes.StopAsync(installation);
        await _processes.WaitForStateAsync(installation, false, token);
        await _processes.StartAsync(installation, runningProfile, silentMode: true, token);
        await _processes.WaitForStateAsync(installation, true, token);
        _activeManualProfileFileName = runningProfile.FileName;
        Log($"Профиль «{runningProfile.Name}» перезапущен с новыми настройками.");
        PushNotice($"Профиль «{runningProfile.Name}» перезапущен. Настройки применены.", "ok");
    }

    private async Task SetServiceAsync(Service request)
    {
        EnsureLiveOperation();
        EnsureNoBlockedFlowsealRecovery();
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
            _settings.LastInstalledServiceConfigPath = profile.FilePath;
            _settings.LastInstalledServiceProfileName = profile.Name;
            _settings.LastInstalledServiceProfileFileName = profile.FileName;
            settingsService.SaveMigrated(_settings);
            Log($"Установлена служба для профиля «{profile.Name}».");
        }
        else
        {
            await _services.RemoveAsync();
            _settings.LastInstalledServiceConfigPath = null;
            _settings.LastInstalledServiceProfileName = null;
            _settings.LastInstalledServiceProfileFileName = null;
            settingsService.SaveMigrated(_settings);
            Log("Служба Zapret удалена.");
        }
    }

    private async Task RunDiagnosticsAsync(CancellationToken token)
    {
        var installation = _installation;
        var hasBlockedRecovery = !string.IsNullOrWhiteSpace(_flowsealRecoveryError);
        var preChecks = new List<DiagnosticCheck>();

        if (hasBlockedRecovery)
        {
            preChecks.Add(new DiagnosticCheck(
                "Аварийное восстановление Zapret",
                "error",
                _flowsealRecoveryError!,
                Action: _flowsealRecoveryDetails));
        }

        if (installation is not null)
        {
            var validation = _discovery.ValidateInstallation(installation.RootPath);
            if (!validation.IsCompatible)
            {
                preChecks.Add(new DiagnosticCheck("Целостность сборки Zapret", "error", validation.PrimaryMessage));
            }

            if (TcpProbeIpSetScope.HasPending(installation))
            {
                preChecks.Add(new DiagnosticCheck(
                    "Восстановление IPSet",
                    "error",
                    "Обнаружена незавершённая временная подмена IPSet после проверки TCP 16–20.",
                    Repair: "recoverIpSet",
                    RepairLabel: "Восстановить IPSet"));
            }
        }

        var preCheckCount = preChecks.Count;
        var plannedTotal = preCheckCount + DiagnosticsService.GetPlannedCheckCount(installation);

        lock (_diagnosticsGate)
        {
            DiagnosticsRunning = true;
            _checks.Clear();
            _checks.AddRange(preChecks);
            _lastDiagnosticsReport = null;
            _diagnosticsCompleted = preCheckCount;
            _diagnosticsTotal = plannedTotal;
            _diagnosticsCurrentCheck = "Подготовка проверок…";
            _diagnosticsStatus = "running";
        }
        Changed?.Invoke();

        var progress = new DirectProgress<DiagnosticsProgressUpdate>(update =>
        {
            lock (_diagnosticsGate)
            {
                if (update.TotalChecks > 0)
                {
                    _diagnosticsTotal = preCheckCount + update.TotalChecks;
                }

                _diagnosticsCompleted = Math.Min(_diagnosticsTotal, preCheckCount + update.CompletedChecks);
                if (!string.IsNullOrWhiteSpace(update.StatusText))
                {
                    _diagnosticsCurrentCheck = update.StatusText;
                }

                if (update.Item is { } item)
                {
                    var converted = ToDiagnosticCheck(item, repair: null, repairLabel: null);
                    var existingIndex = _checks.FindIndex(c => string.Equals(c.Name, converted.Name, StringComparison.OrdinalIgnoreCase));
                    if (existingIndex >= 0) _checks[existingIndex] = converted;
                    else _checks.Add(converted);
                }
            }

            Changed?.Invoke();
        });

        try
        {
            var diagnostics = await new DiagnosticsService().RunAsync(installation, progress, token);
            lock (_diagnosticsGate)
            {
                _lastDiagnosticsReport = diagnostics;
                foreach (var item in diagnostics.Items)
                {
                    string? repair = null;
                    string? repairLabel = null;
                    if (item.Title == "TCP timestamps" && diagnostics.NeedsTcpTimestampFix)
                    {
                        repair = "fixTcpTimestamps";
                        repairLabel = "Включить TCP timestamps";
                    }
                    else if (item.Title == "WinDivert" && diagnostics.HasStaleWinDivert)
                    {
                        repair = "removeStaleWinDivert";
                        repairLabel = "Удалить остаточный WinDivert";
                    }
                    else if (item.Title == "Конфликтующие bypass-службы" && diagnostics.ConflictingServices.Count > 0)
                    {
                        repair = "removeConflictingServices";
                        repairLabel = "Удалить конфликтующие службы";
                    }

                    var finalized = ToDiagnosticCheck(item, repair, repairLabel);
                    var existingIndex = _checks.FindIndex(c => string.Equals(c.Name, finalized.Name, StringComparison.OrdinalIgnoreCase));
                    if (existingIndex >= 0) _checks[existingIndex] = finalized;
                    else _checks.Add(finalized);
                }

                _diagnosticsCompleted = _checks.Count;
                _diagnosticsTotal = Math.Max(_diagnosticsTotal, _checks.Count);
                _diagnosticsCurrentCheck = null;
                _diagnosticsStatus = "complete";
            }

            Log("Диагностика завершена.");
        }
        catch (OperationCanceledException)
        {
            lock (_diagnosticsGate)
            {
                _diagnosticsCurrentCheck = null;
                _diagnosticsStatus = "cancelled";
            }
            throw;
        }
        catch
        {
            lock (_diagnosticsGate)
            {
                _diagnosticsCurrentCheck = null;
                _diagnosticsStatus = "error";
            }
            throw;
        }
        finally
        {
            lock (_diagnosticsGate)
            {
                DiagnosticsRunning = false;
            }
            Changed?.Invoke();
        }
    }

    private static DiagnosticCheck ToDiagnosticCheck(DiagnosticsCheckItem item, string? repair, string? repairLabel)
        => new(
            item.Title,
            item.Severity switch
            {
                DiagnosticsSeverity.Success => "ok",
                DiagnosticsSeverity.Warning => "warn",
                _ => "error"
            },
            item.Message,
            Action: item.Details,
            Repair: repair,
            RepairLabel: repairLabel);

    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private void OpenComponentFolder(string id)
    {
        string? folder = id switch
        {
            "zapret" => _installation?.RootPath,
            "telegram" => ResolveTelegramFolderPath(),
            "manager" => !string.IsNullOrWhiteSpace(Environment.ProcessPath)
                ? Path.GetDirectoryName(Path.GetFullPath(Environment.ProcessPath))
                : AppContext.BaseDirectory,
            _ => throw new ArgumentException("Неизвестный компонент.")
        };

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            throw new InvalidOperationException("Папка компонента не найдена.");
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{Path.GetFullPath(folder)}\"",
            UseShellExecute = true
        })?.Dispose();
    }

    private string? ResolveTelegramFolderPath()
    {
        var proxy = CreateTgWsProxyService();
        var exe = proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
        if (!string.IsNullOrWhiteSpace(exe))
        {
            return Path.GetDirectoryName(Path.GetFullPath(exe));
        }

        return Directory.Exists(proxy.ConfigDirectoryPath) ? proxy.ConfigDirectoryPath : null;
    }

    private void SaveGeneral(GeneralSettings update)
    {
        if (update.Theme is not ("system" or "light" or "dark") || update.Interval is not ("1h" or "2h" or "6h" or "12h" or "24h") ||
            update.Channel is not ("stable" or "preview"))
            throw new ArgumentException("Недопустимые параметры приложения.");
        var settings = settingsService.LoadForMigration();
        if (!isolated && update.Startup != _settings.StartWithWindowsEnabled)
            new StartupRegistrationService().SetEnabled(update.Startup);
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
            _lastNotifiedZapretVersion = null;
        }
        settings.HiddenConfigPaths ??= [];
        settings.CustomTargetGroups ??= [];
        _settings = settings;
        Log("Настройки сохранены.");
    }

    // --- Native System Tray Quick Actions (execute in C# with 0 WebView2 processes) ---

    internal TrayState GetTrayState()
    {
        ReadRuntime();
        var installation = _installation;
        var serviceOwned = OwnsService(installation, _service);
        var zapretRunning = _running > 0 || (serviceOwned && _service.IsRunning);
        var selectedProfile = installation?.Profiles.FirstOrDefault(p =>
            string.Equals(p.FileName, _selected, StringComparison.OrdinalIgnoreCase));
        var proxy = CreateTgWsProxyService();
        var tgExe = isolated ? null : proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
        var tgRunning = tgExe is not null && proxy.IsRunning(tgExe);
        var gameEnabled = installation is not null && _gameFilter.GetModeValue(installation) != "disabled";
        return new TrayState(
            HasInstallation: installation is not null,
            ZapretRunning: zapretRunning,
            ServiceInstalled: serviceOwned,
            ServiceProfileName: _service.ProfileName,
            SelectedProfileName: selectedProfile?.Name,
            TelegramInstalled: tgExe is not null,
            TelegramRunning: tgRunning,
            CurrentDnsProfileKey: _settings.PreferredDnsProfileKey,
            HasCustomDns: _dns.HasCustomDns(_settings.CustomDnsPrimary, _settings.CustomDnsSecondary),
            GameModeEnabled: gameEnabled,
            Isolated: isolated);
    }

    internal async Task ToggleZapretFromTrayAsync(CancellationToken token)
    {
        if (isolated || _installation is null) return;
        ReadRuntime();
        if (_running > 0 || (OwnsService(_installation, _service) && _service.IsRunning))
        {
            await StopAsync(token);
        }
        else
        {
            await StartAsync(new Start(_selected), token);
        }
        ReadRuntime();
        Changed?.Invoke();
    }

    internal async Task ToggleServiceFromTrayAsync()
    {
        if (isolated || _installation is null) return;
        ReadRuntime();
        var serviceOwned = OwnsService(_installation, _service);
        await SetServiceAsync(new Service(!serviceOwned, _selected));
        ReadRuntime();
        Changed?.Invoke();
    }

    internal async Task ToggleTelegramFromTrayAsync(CancellationToken token)
    {
        if (isolated) return;
        var proxy = CreateTgWsProxyService();
        var exe = proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
        if (exe is null) return;
        var action = proxy.IsRunning(exe) ? "stop" : "start";
        await ToggleTelegramAsync(new TelegramAction(action), token);
        Changed?.Invoke();
    }

    internal async Task ApplyDnsFromTrayAsync(string profileKey, CancellationToken token)
    {
        if (isolated) return;
        var current = ReadNetwork();
        var next = current with
        {
            Dns = profileKey,
            Doh = profileKey != DnsService.SystemProfileKey && current.Doh
        };
        await SaveNetworkAsync(next, token);
        Changed?.Invoke();
    }

    internal async Task ToggleGameModeFromTrayAsync(CancellationToken token)
    {
        if (isolated || _installation is null) return;
        var current = ReadNetwork();
        var nextMode = current.Game == "off" ? "all" : "off";
        var result = await SaveNetworkAsync(current with { Game = nextMode }, token);
        if (result is not null && (_running > 0 || (OwnsService(_installation, _service) && _service.IsRunning)))
        {
            await RestartActiveZapretAsync(token);
        }
        Changed?.Invoke();
    }

    internal async Task<string> CheckUpdatesFromTrayAsync(CancellationToken token)
    {
        await CheckUpdatesAsync(new UpdateCheck(null, false), token);
        Changed?.Invoke();
        return _lastNotice?.Text ?? "Проверка обновлений завершена.";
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

    private string ResolveDisplayedRunningProfile(ZapretInstallation? installation, bool serviceOwned, bool running)
    {
        if (installation is null || !running) return string.Empty;
        if (serviceOwned && _service.IsRunning)
        {
            return UpdateService.ResolveServiceProfile(installation, _service)?.FileName ?? string.Empty;
        }

        return _activeManualProfileFileName
            ?? installation.Profiles.FirstOrDefault(p =>
                string.Equals(p.FilePath, _settings.LastStartedConfigPath, StringComparison.OrdinalIgnoreCase))?.FileName
            ?? string.Empty;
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

    private void EnsureNoBlockedFlowsealRecovery()
    {
        if (!string.IsNullOrWhiteSpace(_flowsealRecoveryError))
        {
            throw new InvalidOperationException(_flowsealRecoveryError);
        }
    }

    private void ReadRuntime()
    {
        _service = isolated ? new ServiceStatusInfo() : _services.GetStatus();
        _running = isolated ? 0 : _processes.GetRunningProcessCount(_installation);
        if (_running == 0)
        {
            _activeManualProfileFileName = null;
        }
    }

    private void Log(string text, string tone = "ok")
    {
        _activity.Insert(0, new Activity(text, DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture), tone));
        if (_activity.Count > 50) _activity.RemoveAt(_activity.Count - 1);
    }

    private void PushNotice(string text, string tone = "ok")
    {
        _lastNotice = new NoticeMessage(text, tone, ++_noticeSerial);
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

    private TgWsProxyService CreateTgWsProxyService()
        => new(isolated ? settingsService.SettingsDirectory : null);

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

    internal sealed record TrayState(
        bool HasInstallation,
        bool ZapretRunning,
        bool ServiceInstalled,
        string? ServiceProfileName,
        string? SelectedProfileName,
        bool TelegramInstalled,
        bool TelegramRunning,
        string CurrentDnsProfileKey,
        bool HasCustomDns,
        bool GameModeEnabled,
        bool Isolated);

    private sealed record Empty;
    private sealed record Profile([property: JsonRequired] string Id);
    private sealed record Start(string? Profile);
    private sealed record Service([property: JsonRequired] bool Enabled, string? Profile);
    private sealed record Hidden([property: JsonRequired] string[] Ids, [property: JsonPropertyName("hidden"), JsonRequired] bool IsHidden);
    private sealed record ReleaseQuery([property: JsonRequired] bool IncludePrerelease, [property: JsonRequired] string Query, string? Cursor);
    private sealed record ChangeVersion(
        [property: JsonRequired] string Action,
        string? Tag,
        string? Path,
        string? ReplacementProfile,
        bool? KeepUserData);
    private sealed record UpdateCheck(string? Id, bool? Automatic);
    internal static ComponentComparison EvaluateComponentComparison(
        bool isInstalled,
        string? installedVersion,
        string? availableVersion,
        bool candidateCompatible,
        string? checkError)
    {
        if (!isInstalled)
        {
            return new ComponentComparison(false, "not-installed", checkError);
        }

        if (!string.IsNullOrWhiteSpace(checkError))
        {
            return new ComponentComparison(false, "error", checkError);
        }

        if (string.IsNullOrWhiteSpace(availableVersion))
        {
            return new ComponentComparison(false, "unchecked", null);
        }

        var installed = ReleaseVersion.Parse(installedVersion);
        var available = ReleaseVersion.Parse(availableVersion);
        if (installed is null || available is null)
        {
            return new ComponentComparison(false, "unknown", null);
        }

        var order = available.CompareTo(installed);
        if (order > 0)
        {
            return candidateCompatible
                ? new ComponentComparison(true, "update-available", null)
                : new ComponentComparison(false, "up-to-date", null);
        }

        return order == 0
            ? new ComponentComparison(false, "up-to-date", null)
            : new ComponentComparison(false, "ahead", null);
    }

    internal static object ReadEmbeddedLicenses()
    {
        return new
        {
            notices = ReadEmbeddedText("DesktopAssets.THIRD-PARTY-NOTICES.md")
                ?? "Файл THIRD-PARTY-NOTICES.md не найден во встроенных ресурсах.",
            gpl3 = ReadEmbeddedText("DesktopAssets.FrameFlow-LICENSE.txt")
                ?? "Текст GNU GPL v3.0 (FrameFlow) не найден во встроенных ресурсах."
        };
    }

    private static string? ReadEmbeddedText(string resourceName)
    {
        using var stream = typeof(DesktopSession).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null) return null;
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    internal sealed record ComponentComparison(bool UpdateAvailable, string Status, string? Error);

    private sealed record FolderRequest([property: JsonRequired] string Id);
    private sealed record Component(
        string? Installed,
        string Available,
        string? Previous,
        string Path,
        bool UpdateAvailable,
        string ComparisonStatus,
        string? CheckError);
    private sealed record Engine(int Generation, string Executable, bool Lua, Capabilities? Capabilities);
    private sealed record Capabilities(bool YoutubeWs, bool AdvancedGameFilter);
    private sealed record Compatibility(bool Supported, string? Reason);
    private sealed record DiagnosticCheck(string Name, string Tone, string Detail, string? Action = null, string? Repair = null, string? RepairLabel = null);
    private sealed record Activity(string Text, string Time, string Tone);
    private sealed record NoticeMessage(string Text, string Tone, int Serial);
    private sealed record GeneralSettings(
        [property: JsonRequired] string Theme, [property: JsonRequired] bool Startup,
        [property: JsonRequired] bool CloseToTray, [property: JsonRequired] bool MinimizeToTray,
        [property: JsonRequired] bool Updates, [property: JsonRequired] string Interval, [property: JsonRequired] string Channel);
}
