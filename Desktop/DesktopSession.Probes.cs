using System.Text.Json.Serialization;
using ZapretManager.Models;
using ZapretManager.Services;

namespace ZapretManager.Desktop;

internal sealed partial class DesktopSession
{
    private readonly Dictionary<string, ProbeRun> _runs = new(StringComparer.Ordinal);

    private async Task RunProbesAsync(ProbeRequest request, CancellationToken token)
    {
        EnsureLiveOperation();
        var install = RequireInstallation();
        if (request.Mode is not ("connectivity" or "tcp") || request.Ids is null || request.Ids.Length is < 1 or > 200 ||
            request.Targets is null || request.Targets.Length != 0)
            throw new ArgumentException("Выберите профили и режим проверки.");
        var profiles = request.Ids.Distinct(StringComparer.OrdinalIgnoreCase).Select(RequireProfile).ToArray();
        if (profiles.Any(profile => _settings.HiddenConfigPaths.Contains(profile.FilePath, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Скрытый профиль не включён в доступные конфиги.");

        ReadRuntime();
        if (!_service.IsStopped && (!_service.IsRunning || !OwnsService(install, _service)))
            throw new InvalidOperationException("Служба другой установки активна, либо служба Zapret меняет состояние.");
        var wasRunningAsService = _service.IsRunning;
        var previousProfile = !wasRunningAsService && _running > 0
            ? install.Profiles.FirstOrDefault(profile =>
                string.Equals(profile.FilePath, _settings.LastStartedConfigPath, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Не удалось определить активный профиль для восстановления после проверки.")
            : null;
        var standard = new ConnectivityTestService();
        var targets = request.Mode == "tcp" ? [] : standard.LoadTargets(install, null).Select(target => target.Name).ToArray();
        var run = new ProbeRun(request.Mode, profiles.Select(profile => profile.FileName).ToArray(), targets,
            install.Version, request.Auto ?? false);
        _runs[request.Mode] = run;
        Changed?.Invoke();

        var restoreService = false;
        var restoreProfile = false;
        var normalResults = new Dictionary<string, ConfigProbeResult>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (wasRunningAsService)
            {
                await _services.StopAsync();
                restoreService = true;
            }
            if (previousProfile is not null)
            {
                await _processes.StopAsync(install);
                await _processes.WaitForStateAsync(install, false, CancellationToken.None);
                restoreProfile = true;
            }

            if (request.Mode == "tcp")
            {
                var report = await new DpiTcpFreezeTestService().RunAsync(install, profiles, cancellationToken: token,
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
                    var result = await standard.ProbeConfigAsync(install, profile, null, doh, token);
                    normalResults.Add(profile.FileName, result);
                    CompleteProbe(run, profile.FileName, StandardResult(result));
                }
                run.RecommendedId = normalResults
                    .Where(entry => !entry.Value.LaunchFailed && entry.Value.PrimarySuccessCount > 0)
                    .OrderBy(entry => entry.Value.PrimaryFailedTargetNames.Count)
                    .ThenBy(entry => entry.Value.PrimaryPartialTargetNames.Count)
                    .ThenBy(entry => entry.Value.SupplementaryFailedTargetNames.Count)
                    .ThenByDescending(entry => entry.Value.PrimarySuccessCount)
                    .ThenByDescending(entry => entry.Value.SuccessCount)
                    .ThenBy(entry => entry.Value.AveragePingMilliseconds ?? long.MaxValue)
                    .ThenBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(entry => entry.Key).FirstOrDefault();
            }
            run.Status = "complete";
            Log("Проверка профилей завершена.");
        }
        catch (OperationCanceledException)
        {
            run.Status = "cancelled";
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
            if (TcpProbeIpSetScope.HasPending(install))
                throw new InvalidOperationException("IPSet требуется восстановить перед запуском Zapret. Резервная копия сохранена.");
            if (restoreService)
                await _services.StartAsync();
            else if (restoreProfile)
                await _processes.StartAsync(install, previousProfile!, silentMode: true);
        }
    }

    private void CompleteProbe(ProbeRun run, string id, CheckResult result)
    {
        run.Results[id] = result;
        run.Done++;
        Changed?.Invoke();
    }

    private static CheckResult StandardResult(ConfigProbeResult result)
    {
        if (result.LaunchFailed) return new CheckResult("error", "not-started", result.Details);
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

    private static CheckResult TcpResult(TcpFreezeConfigResult result)
    {
        if (result.LaunchError is not null) return new CheckResult("error", "not-started", result.LaunchError);
        var checks = result.TargetResults.SelectMany(target => target.Checks.Select(check =>
        {
            var measured = int.TryParse(check.Code, out var code);
            return new TcpCheck(target.Host,
                check.Label switch { "TLS1.2" => "tls12", "TLS1.3" => "tls13", _ => "http" },
                check.Status switch
                {
                    TcpFreezeProtocolStatus.Ok => "OK", TcpFreezeProtocolStatus.LikelyBlocked => "LIKELY_BLOCKED",
                    TcpFreezeProtocolStatus.Unsupported => "UNSUPPORTED", _ => "FAIL"
                },
                measured ? code : null, measured ? check.UpBytes : null, measured ? check.DownBytes : null,
                measured ? (long)Math.Round(check.TimeSeconds * 1000) : null);
        })).ToArray();
        var status = result.BlockedCount > 0 ? "blocked" : result.FailCount > 0
            ? result.OkCount > 0 ? "partial" : "error"
            : result.OkCount > 0 ? "success" : "unsupported";
        return new CheckResult(status, Tcp: checks);
    }

    private sealed record ProbeRequest([property: JsonRequired] string Mode, [property: JsonRequired] string[] Ids,
        [property: JsonRequired] string[] Targets, bool? Auto);
    private sealed class ProbeRun(string mode, string[] ids, string[] targets, string version, bool auto)
    {
        public string Mode { get; } = mode;
        public string[] Ids { get; } = ids;
        public string[] Targets { get; set; } = targets;
        public string Version { get; } = version;
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? EndedAt { get; set; }
        public Dictionary<string, CheckResult> Results { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Done { get; set; }
        public string Status { get; set; } = "running";
        public string? RecommendedId { get; set; }
        public bool Auto { get; } = auto;
    }
    private sealed record CheckResult(string Status, string? LaunchFailure = null, string? ErrorMessage = null,
        StandardTarget[]? Standard = null, TcpCheck[]? Tcp = null, ProbeMetrics? Metrics = null);
    private sealed record ProbeMetrics(int Passed, int Total, long? Latency);
    private sealed record StandardTarget(string Target, Dictionary<string, StandardCheck> Checks);
    private sealed record StandardCheck(string Status, long? TimeMs);
    private sealed record TcpCheck(string Target, string Protocol, string Status, int? HttpCode, long? SentBytes, long? ReceivedBytes, long? TimeMs);
}
