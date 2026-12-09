using System.Text.Json;
using System.Text.Json.Serialization;
using ZapretManager.Models;
using ZapretManager.Services;

namespace ZapretManager.Desktop;

internal sealed partial class DesktopSession
{
    private static readonly (string Id, string Name, string TargetsText)[] BuiltInTargetGroups =
    [
        ("all", "Все домены", ""),
        ("youtube", "YouTube", "www.youtube.com, https://www.youtube.com/watch?v=jNQXAC9IVRw, youtu.be, i.ytimg.com, redirector.googlevideo.com"),
        ("discord", "Discord", "discord.com, gateway.discord.gg, cdn.discordapp.com, updates.discord.com"),
        ("cloudflare", "Cloudflare", "cloudflare.com, cdnjs.cloudflare.com, PING:1.1.1.1"),
        ("google", "Google", "google.com, gstatic.com"),
        ("twitch", "Twitch", "twitch.tv, www.twitch.tv, static-cdn.jtvnw.net")
    ];

    private readonly Dictionary<string, ProbeRun> _runs = new(StringComparer.Ordinal);
    private readonly List<ProbeRun> _historyRuns = [];

    private void LoadPersistedProbeHistory()
    {
        _historyRuns.Clear();
        var loaded = _probeHistory.Load();
        foreach (var persisted in loaded)
        {
            var run = FromPersisted(persisted);
            _historyRuns.Add(run);
            if (!_runs.ContainsKey(run.Mode) && ProbeHistoryService.MatchesCurrentInstallation(persisted, _installation))
            {
                _runs[run.Mode] = run;
            }
        }
    }

    private object[] BuildTargetGroupsSnapshot()
    {
        var list = new List<object>();
        foreach (var (id, name, text) in BuiltInTargetGroups)
        {
            list.Add(new { id, name, targetsText = text, custom = false });
        }

        foreach (var custom in _settings.CustomTargetGroups ?? [])
        {
            if (string.IsNullOrWhiteSpace(custom.Key) || string.IsNullOrWhiteSpace(custom.Name)) continue;
            list.Add(new { id = custom.Key, name = custom.Name.Trim(), targetsText = custom.TargetsText.Trim(), custom = true });
        }

        return list.ToArray();
    }

    private void SaveTargetGroups(TargetGroupsSaveRequest request)
    {
        if (request.Groups is null || request.Groups.Length > 32)
        {
            throw new ArgumentException("Допускается не более 32 пользовательских групп целей.");
        }

        var normalized = new List<CustomTargetGroup>();
        var usedKeys = BuiltInTargetGroups.Select(g => g.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var connectivity = new ConnectivityTestService();

        foreach (var item in request.Groups)
        {
            var name = item.Name?.Trim() ?? string.Empty;
            var targetsText = item.TargetsText?.Trim() ?? string.Empty;
            if (name.Length is < 1 or > 60)
            {
                throw new ArgumentException("Название группы целей должно быть от 1 до 60 символов.");
            }

            if (targetsText.Length is < 1 or > 4000)
            {
                throw new ArgumentException($"Укажите цели проверки для группы «{name}».");
            }

            // Validate that targetsText yields at least 1 parseable target (supports URL, domain, and PING:).
            var parsedTargets = connectivity.LoadTargets(
                _installation ?? new ZapretInstallation
                {
                    RootPath = AppContext.BaseDirectory,
                    BinPath = AppContext.BaseDirectory,
                    ListsPath = AppContext.BaseDirectory,
                    UtilsPath = AppContext.BaseDirectory,
                    ServiceBatPath = "",
                    Version = "2.0.0",
                    Engine = new ZapretEngine("winws2.exe", AppContext.BaseDirectory, true, true),
                    Profiles = []
                },
                targetsText);
            if (parsedTargets.Count == 0)
            {
                throw new ArgumentException($"Группа «{name}» не содержит ни одной корректной цели.");
            }

            var key = string.IsNullOrWhiteSpace(item.Id) ? "custom-" + Guid.NewGuid().ToString("N")[..10] : item.Id.Trim();
            if (!usedKeys.Add(key))
            {
                key = "custom-" + Guid.NewGuid().ToString("N")[..10];
                usedKeys.Add(key);
            }

            normalized.Add(new CustomTargetGroup
            {
                Key = key,
                Name = name,
                TargetsText = targetsText
            });
        }

        var settings = settingsService.LoadForMigration();
        settings.CustomTargetGroups = normalized;
        settingsService.SaveMigrated(settings);
        _settings.CustomTargetGroups = normalized;
        Log($"Группы целей сохранены ({normalized.Count}).");
        PushNotice("Группы целей сохранены.", "ok");
    }

    private string? ResolveTargetGroupText(string? targetGroupId)
    {
        if (string.IsNullOrWhiteSpace(targetGroupId) ||
            string.Equals(targetGroupId, "all", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var builtIn = BuiltInTargetGroups.FirstOrDefault(g =>
            string.Equals(g.Id, targetGroupId, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(builtIn.TargetsText))
        {
            return builtIn.TargetsText;
        }

        var custom = (_settings.CustomTargetGroups ?? []).FirstOrDefault(g =>
            string.Equals(g.Key, targetGroupId, StringComparison.OrdinalIgnoreCase));
        if (custom is not null && !string.IsNullOrWhiteSpace(custom.TargetsText))
        {
            return custom.TargetsText;
        }

        throw new ArgumentException("Выбранная группа целей не найдена.");
    }

    private async Task RunProbesAsync(ProbeRequest request, CancellationToken token)
    {
        EnsureLiveOperation();
        EnsureNoBlockedFlowsealRecovery();
        var isAuto = request.Auto == true;
        if (request.Mode is not ("connectivity" or "tcp"))
        {
            throw new ArgumentException("Недопустимый режим проверки.");
        }

        if (isAuto && request.Mode != "connectivity")
        {
            throw new ArgumentException("Автоматический подбор поддерживается только в режиме проверки доступности.");
        }

        if (isAuto)
        {
            await EnsureAutomaticModeInstallationAndEnvironmentAsync(token);
        }

        var install = RequireInstallation();
        ConfigProfile[] profiles;
        if (isAuto && (request.Ids is null || request.Ids.Length == 0))
        {
            profiles = install.Profiles
                .Where(profile => !_settings.HiddenConfigPaths.Contains(profile.FilePath, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (profiles.Length == 0)
            {
                throw new InvalidOperationException("Нет доступных нескрытых профилей для автоматического подбора.");
            }
        }
        else
        {
            if (request.Ids is null || request.Ids.Length is < 1 or > 200)
                throw new ArgumentException("Выберите профили для проверки.");
            profiles = request.Ids.Distinct(StringComparer.OrdinalIgnoreCase).Select(RequireProfile).ToArray();
            if (profiles.Any(profile => _settings.HiddenConfigPaths.Contains(profile.FilePath, StringComparer.OrdinalIgnoreCase)))
                throw new ArgumentException("Скрытый профиль не включён в доступные конфиги.");
        }

        // Resolve target set strictly: TCP 16-20 always uses Hyperion suite, never custom domain groups.
        var targetGroupId = request.Mode == "tcp"
            ? "tcp-hyperion"
            : string.IsNullOrWhiteSpace(request.TargetGroup) ? "all" : request.TargetGroup.Trim();
        var customTargetText = request.Mode == "tcp" ? null : ResolveTargetGroupText(targetGroupId);

        ReadRuntime();
        if (!_service.IsStopped && (!_service.IsRunning || !OwnsService(install, _service)))
            throw new InvalidOperationException("Служба другой установки активна, либо служба Zapret меняет состояние.");

        var priorState = _stateService.CaptureZapretState(
            install,
            _selected,
            _activeManualProfileFileName,
            _settings.LastStartedConfigPath,
            requireUnambiguousRunningProfile: true);

        var standard = new ConnectivityTestService();
        var targets = request.Mode == "tcp"
            ? []
            : standard.LoadTargets(install, customTargetText).Select(target => target.Name).ToArray();
        var scheduledProfiles = profiles.Select(p => new ProbeHistoryService.ProfileSnapshot(
            p.FileName,
            p.Name,
            p.FileName,
            ProbeHistoryService.ComputeProfileFingerprint(p.FilePath))).ToArray();

        var run = new ProbeRun(
            Guid.NewGuid().ToString("N"),
            request.Mode,
            install.RootPath,
            install.Version,
            targetGroupId,
            profiles.Select(profile => profile.FileName).ToArray(),
            scheduledProfiles,
            targets,
            isAuto);
        _runs[request.Mode] = run;
        Changed?.Invoke();

        var stoppedPreexistingRuntime = false;
        var autoInstalledService = false;
        var normalResults = new Dictionary<string, ConfigProbeResult>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (priorState.RuntimeMode == ZapretRuntimeMode.Service)
            {
                await _services.StopAsync();
                stoppedPreexistingRuntime = true;
            }
            else if (priorState.RuntimeMode == ZapretRuntimeMode.Manual)
            {
                await _processes.StopAsync(install);
                await _processes.WaitForStateAsync(install, false, CancellationToken.None);
                stoppedPreexistingRuntime = true;
            }

            if (request.Mode == "tcp")
            {
                var report = await new DpiTcpFreezeTestService().RunAsync(
                    install,
                    profiles,
                    cancellationToken: token,
                    completedProfile: result => CompleteProbe(run, result.FileName, TcpResult(result)));
                run.Targets = report.ConfigResults.SelectMany(result => result.TargetResults)
                    .Select(target => target.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                run.RecommendedId = profiles.FirstOrDefault(profile => profile.FilePath == report.RecommendedConfigPath)?.FileName;
            }
            else
            {
                var doh = _settings.DnsOverHttpsEnabled && Uri.TryCreate(_settings.CustomDnsDohTemplate, UriKind.Absolute, out var resolver) &&
                    resolver.Scheme == Uri.UriSchemeHttps ? resolver.AbsoluteUri : null;
                foreach (var profile in profiles)
                {
                    token.ThrowIfCancellationRequested();
                    if (!_services.GetStatus().IsStopped)
                        throw new InvalidOperationException("Служба Zapret запустилась во время проверки.");
                    run.Results[profile.FileName] = new CheckResult("testing");
                    Changed?.Invoke();
                    var result = await standard.ProbeConfigAsync(install, profile, customTargetText, doh, token);
                    normalResults.Add(profile.FileName, result);
                    CompleteProbe(run, profile.FileName, StandardResult(result));
                }

                var bestEntry = normalResults
                    .Where(entry => !entry.Value.LaunchFailed && entry.Value.PrimarySuccessCount > 0)
                    .OrderBy(entry => entry.Value.PrimaryFailedTargetNames.Count)
                    .ThenBy(entry => entry.Value.PrimaryPartialTargetNames.Count)
                    .ThenBy(entry => entry.Value.SupplementaryFailedTargetNames.Count)
                    .ThenByDescending(entry => entry.Value.PrimarySuccessCount)
                    .ThenByDescending(entry => entry.Value.SuccessCount)
                    .ThenBy(entry => entry.Value.AveragePingMilliseconds ?? long.MaxValue)
                    .ThenBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();

                run.RecommendedId = bestEntry.Key;
            }

            run.Status = "complete";

            if (isAuto)
            {
                autoInstalledService = await CompleteAutomaticZapretSelectionAsync(install, profiles, normalResults, token);
            }
            else
            {
                Log("Проверка профилей завершена.");
            }
        }
        catch (OperationCanceledException)
        {
            run.Status = "cancelled";
            foreach (var id in run.Ids)
            {
                if (!run.Results.TryGetValue(id, out var existing) || existing.Status is "pending" or "testing")
                {
                    run.Results[id] = new CheckResult("cancelled");
                }
            }
            Log("Проверка профилей отменена.");
        }
        catch
        {
            run.Status = "failed";
            throw;
        }
        finally
        {
            run.EndedAt = DateTimeOffset.UtcNow;
            SaveRunToHistory(run);

            if (TcpProbeIpSetScope.HasPending(install))
                throw new InvalidOperationException("IPSet требуется восстановить перед запуском Zapret. Резервная копия сохранена.");

            if (!autoInstalledService && stoppedPreexistingRuntime)
            {
                await _stateService.RestoreZapretRuntimeAsync(install, priorState, replacementProfileFileName: null, CancellationToken.None);
            }
        }
    }

    private async Task EnsureAutomaticModeInstallationAndEnvironmentAsync(CancellationToken token)
    {
        if (_installation is null)
        {
            Operation = "Автонастройка · поиск Zapret";
            Changed?.Invoke();
            var discovered = await Task.Run(() => _discovery.DiscoverQuick(Directory.GetCurrentDirectory()), token);
            if (discovered is not null && _discovery.ValidateInstallation(discovered.RootPath).IsCompatible)
            {
                _installation = discovered;
                Log($"Автоматический режим подключил существующую сборку Zapret {_installation.Version}.");
            }
            else
            {
                Operation = "Автонастройка · скачивание Zapret";
                Changed?.Invoke();
                var release = await _catalog.GetChannelCandidateAsync(_settings.ZapretUpdateChannel == "preview", token);
                if (release.Generation is null || release.Archive is null)
                {
                    throw new InvalidOperationException("Не найден совместимый официальный релиз Zapret для автоматической установки.");
                }

                var managedRoot = AppDataPaths.GetManagedComponentsDirectory(isolated ? settingsService.SettingsDirectory : null);
                var installedResult = await _updates.InstallFreshAsync(
                    managedRoot,
                    release.Archive.DownloadUrl,
                    release.Version,
                    token,
                    release.Archive.Digest);
                _installation = _discovery.TryLoad(installedResult.ActiveRootPath)
                    ?? throw new InvalidOperationException("Установленная сборка Zapret не прошла проверку.");
                Log($"Автоматический режим установил Zapret {_installation.Version} в {_installation.RootPath}.");
            }

            _settings.LastInstallationPath = _installation.RootPath;
            ResetSelection();
            RefreshFakes();
            settingsService.SaveMigrated(_settings);
            Changed?.Invoke();
        }

        // Prepare IPSet & hosts per settings (non-fatal warnings if network is restricted).
        var warnings = new List<string>();
        Operation = "Автонастройка · подготовка окружения";
        Changed?.Invoke();
        if (_settings.AutoUpdateIpSetOnStartupEnabled)
        {
            try
            {
                await _maintenance.UpdateIpSetListAsync(_installation, token);
                if (_maintenance.GetActiveIpSetEntryCount(_installation) > 0 ||
                    File.Exists(Path.Combine(_installation.ListsPath, "ipset-all.txt.backup")))
                {
                    _ipSet.SetMode(_installation, "loaded");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add("IPSet не обновлён");
                Log($"Авторежим: не удалось обновить IPSet ({ex.Message}).", "warn");
            }
        }

        try
        {
            await _maintenance.UpdateHostsFileAsync(token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add("hosts не обновлён");
            Log($"Авторежим: не удалось обновить hosts ({ex.Message}).", "warn");
        }

        if (warnings.Count > 0)
        {
            PushNotice("Авторежим продолжил работу с предупреждениями: " + string.Join(", ", warnings) + ".", "warn");
        }

        Operation = "Проверка профилей";
        Changed?.Invoke();
    }

    private async Task<bool> CompleteAutomaticZapretSelectionAsync(
        ZapretInstallation install,
        ConfigProfile[] profiles,
        Dictionary<string, ConfigProbeResult> results,
        CancellationToken token)
    {
        var fullMatch = results
            .Where(entry => HasFullPrimaryCoverage(entry.Value))
            .OrderBy(entry => entry.Value.SupplementaryFailedTargetNames.Count)
            .ThenByDescending(entry => entry.Value.SuccessCount)
            .ThenBy(entry => entry.Value.AveragePingMilliseconds ?? long.MaxValue)
            .ThenBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (fullMatch.Value is not null)
        {
            var profile = profiles.FirstOrDefault(p => string.Equals(p.FileName, fullMatch.Key, StringComparison.OrdinalIgnoreCase));
            if (profile is not null)
            {
                Operation = $"Автонастройка · установка службы ({profile.Name})";
                Changed?.Invoke();
                await _services.InstallAsync(install, profile);
                await _processes.WaitForStateAsync(install, shouldBeRunning: true, token);
                _settings.LastInstalledServiceConfigPath = profile.FilePath;
                _settings.LastInstalledServiceProfileName = profile.Name;
                _settings.LastInstalledServiceProfileFileName = profile.FileName;
                Select(profile);
                Log($"Автоматический режим установил и запустил службу для профиля «{profile.Name}».");
                PushNotice($"Авторежим завершён: профиль «{profile.Name}» установлен и запущен как служба.", "ok");
                return true;
            }
        }

        var partialBest = results
            .Where(entry => !entry.Value.LaunchFailed && entry.Value.PrimarySuccessCount > 0)
            .OrderBy(entry => entry.Value.PrimaryFailedTargetNames.Count)
            .ThenBy(entry => entry.Value.PrimaryPartialTargetNames.Count)
            .ThenByDescending(entry => entry.Value.PrimarySuccessCount)
            .FirstOrDefault();

        if (partialBest.Value is not null)
        {
            var coverage = $"{partialBest.Value.PrimarySuccessCount}/{partialBest.Value.PrimaryTotalCount}";
            Log($"Авторежим: полностью подходящий профиль не найден. Лучший частичный: {partialBest.Value.ConfigName} ({coverage}).", "warn");
            PushNotice($"Полностью подходящий профиль не найден (лучший частичный: {partialBest.Value.ConfigName} · {coverage}). Служба не установлена.", "warn");
        }
        else
        {
            Log("Авторежим: подходящий профиль не найден, служба не установлена.", "warn");
            PushNotice("Подходящий профиль не найден. Служба автоматически не установлена.", "warn");
        }

        return false;
    }

    internal static bool HasFullPrimaryCoverage(ConfigProbeResult result)
        => !result.LaunchFailed &&
           result.PrimaryTotalCount > 0 &&
           result.PrimarySuccessCount == result.PrimaryTotalCount &&
           result.PrimaryFailedTargetNames.Count == 0 &&
           result.PrimaryPartialTargetNames.Count == 0;

    private void CompleteProbe(ProbeRun run, string id, CheckResult result)
    {
        run.Results[id] = result;
        run.Done++;
        Changed?.Invoke();
    }

    private void SaveRunToHistory(ProbeRun run)
    {
        try
        {
            var serializedResults = run.Results.ToDictionary(
                pair => pair.Key,
                pair => JsonSerializer.SerializeToElement(pair.Value, Json),
                StringComparer.OrdinalIgnoreCase);

            var persisted = new ProbeHistoryService.PersistedProbeRun(
                run.RunId,
                run.Mode,
                run.InstallationPath,
                run.Version,
                run.TargetGroup,
                run.Ids,
                run.ScheduledProfiles,
                run.Targets,
                run.StartedAt,
                run.EndedAt,
                serializedResults,
                run.Done,
                run.Status,
                run.RecommendedId,
                run.Auto);

            _probeHistory.Record(persisted);
            _historyRuns.RemoveAll(item => string.Equals(item.RunId, run.RunId, StringComparison.OrdinalIgnoreCase));
            _historyRuns.Insert(0, run);
            if (_historyRuns.Count > 20)
            {
                _historyRuns.RemoveRange(20, _historyRuns.Count - 20);
            }
        }
        catch
        {
        }
    }

    private static ProbeRun FromPersisted(ProbeHistoryService.PersistedProbeRun persisted)
    {
        var run = new ProbeRun(
            persisted.RunId,
            persisted.Mode,
            persisted.InstallationPath,
            persisted.Version,
            persisted.TargetGroup,
            persisted.Ids,
            persisted.ScheduledProfiles,
            persisted.Targets,
            persisted.Auto)
        {
            StartedAt = persisted.StartedAt,
            EndedAt = persisted.EndedAt,
            Done = persisted.Done,
            Status = persisted.Status,
            RecommendedId = persisted.RecommendedId
        };

        foreach (var (id, elem) in persisted.Results)
        {
            try
            {
                var check = elem.Deserialize<CheckResult>(Json);
                if (check is not null) run.Results[id] = check;
            }
            catch
            {
            }
        }

        return run;
    }

    internal static CheckResult StandardResult(ConfigProbeResult result)
    {
        if (result.LaunchFailed)
        {
            var failureKind = ClassifyLaunchFailure(result.Details);
            return new CheckResult("error", failureKind, result.Details);
        }

        var targets = result.TargetResults.Select(target => new StandardTarget(target.TargetName, target.Checks.ToDictionary(
            check => check.Protocol switch
            {
                "HTTP" => "http", "TLS1.2" => "tls12", "TLS1.3" => "tls13", "WS" => "discordWs", _ => "ping"
            },
            check => new StandardCheck(check.Status switch
            {
                "UNSUP" => "UNSUPPORTED", "OK" or "TIMEOUT" or "DNS_FALLBACK" => check.Status, _ => "ERROR"
            }, check.TimeMs)))).ToArray();
        var latency = result.TargetResults.SelectMany(target => target.Checks)
            .Where(check => check.Protocol == "HTTP" && check.Status == "OK" && check.TimeMs.HasValue)
            .Select(check => (double)check.TimeMs!.Value).ToArray();
        return new CheckResult(result.Outcome switch
        {
            ProbeOutcomeKind.Success => "success",
            ProbeOutcomeKind.Partial => "partial",
            _ => "blocked"
        }, Standard: targets, Metrics: new ProbeMetrics(result.SuccessCount, result.TotalCount,
            latency.Length > 0 ? (long)Math.Round(latency.Average()) : null));
    }

    internal static CheckResult TcpResult(TcpFreezeConfigResult result)
    {
        if (result.LaunchError is not null)
        {
            return new CheckResult("error", ClassifyLaunchFailure(result.LaunchError), result.LaunchError);
        }

        var checks = result.TargetResults.SelectMany(target => target.Checks.Select(check =>
        {
            var measured = int.TryParse(check.Code, out var code);
            return new TcpCheck(
                target.Host,
                check.Label switch { "TLS1.2" => "tls12", "TLS1.3" => "tls13", _ => "http" },
                check.Status switch
                {
                    TcpFreezeProtocolStatus.Ok => "OK",
                    TcpFreezeProtocolStatus.LikelyBlocked => "LIKELY_BLOCKED",
                    TcpFreezeProtocolStatus.Unsupported => "UNSUPPORTED",
                    _ => "FAIL"
                },
                measured ? code : null,
                measured ? check.UpBytes : null,
                measured ? check.DownBytes : null,
                measured ? (long)Math.Round(check.TimeSeconds * 1000) : null);
        })).ToArray();

        // Network FAILs with a healthy launched engine must NEVER be misclassified as "error" ("Ошибка запуска").
        var status = result.BlockedCount > 0
            ? "blocked"
            : result.FailCount > 0
                ? (result.OkCount > 0 ? "partial" : "blocked")
                : result.OkCount > 0 ? "success" : "unsupported";

        return new CheckResult(status, Tcp: checks);
    }

    private static string ClassifyLaunchFailure(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "not-started";
        if (message.Contains("не успел", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("вовремя", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("таймаут", StringComparison.OrdinalIgnoreCase))
        {
            return "timeout";
        }

        if (message.Contains("завершился с кодом", StringComparison.OrdinalIgnoreCase))
        {
            return "exited";
        }

        return "not-started";
    }

    private sealed record ProbeRequest(
        [property: JsonRequired] string Mode,
        [property: JsonRequired] string[] Ids,
        [property: JsonRequired] string[] Targets,
        bool? Auto,
        string? TargetGroup);
    private sealed record TargetGroupInput(string? Id, [property: JsonRequired] string Name, [property: JsonRequired] string TargetsText);
    private sealed record TargetGroupsSaveRequest([property: JsonRequired] TargetGroupInput[] Groups);

    private sealed class ProbeRun(
        string runId,
        string mode,
        string installationPath,
        string version,
        string targetGroup,
        string[] ids,
        ProbeHistoryService.ProfileSnapshot[] scheduledProfiles,
        string[] targets,
        bool auto)
    {
        public string RunId { get; } = runId;
        public string Mode { get; } = mode;
        public string InstallationPath { get; } = installationPath;
        public string Version { get; } = version;
        public string TargetGroup { get; } = targetGroup;
        public string[] Ids { get; } = ids;
        public ProbeHistoryService.ProfileSnapshot[] ScheduledProfiles { get; } = scheduledProfiles;
        public string[] Targets { get; set; } = targets;
        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? EndedAt { get; set; }
        public Dictionary<string, CheckResult> Results { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Done { get; set; }
        public string Status { get; set; } = "running";
        public string? RecommendedId { get; set; }
        public bool Auto { get; } = auto;
    }

    internal sealed record CheckResult(string Status, string? LaunchFailure = null, string? ErrorMessage = null,
        StandardTarget[]? Standard = null, TcpCheck[]? Tcp = null, ProbeMetrics? Metrics = null);
    internal sealed record ProbeMetrics(int Passed, int Total, long? Latency);
    internal sealed record StandardTarget(string Target, Dictionary<string, StandardCheck> Checks);
    internal sealed record StandardCheck(string Status, long? TimeMs);
    internal sealed record TcpCheck(string Target, string Protocol, string Status, int? HttpCode, long? SentBytes, long? ReceivedBytes, long? TimeMs);
}
