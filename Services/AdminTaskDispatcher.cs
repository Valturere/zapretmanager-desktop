using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ZapretManager.Models;

namespace ZapretManager.Services;

public static class AdminTaskDispatcher
{
    private static readonly Regex LogTimestampRegex = new(
        @"^\[(?<ts>\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}\.\d{3})\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    public static async Task<int?> TryRunAsync(string[] args)
    {
        if (args.Length == 0)
        {
            return null;
        }

        var discovery = new ZapretDiscoveryService();
        var serviceManager = new WindowsServiceManager();
        var updateService = new UpdateService();
        var processService = new ZapretProcessService();
        var connectivityService = new ConnectivityTestService();
        var gameModeService = new GameModeService();
        var dnsService = new DnsService();

        switch (args[0])
        {
            case "--start-profile" when args.Length >= 3:
            {
                var installation = discovery.TryLoad(args[1]) ?? throw new InvalidOperationException("Папка zapret не найдена.");
                var profile = installation.Profiles.FirstOrDefault(item =>
                    string.Equals(item.FilePath, args[2], StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.Name, args[2], StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.FileName, args[2], StringComparison.OrdinalIgnoreCase));

                if (profile is null)
                {
                    throw new InvalidOperationException("Выбранный конфиг не найден.");
                }

                await processService.StartAsync(installation, profile);
                return 0;
            }

            case "--stop-profile" when args.Length >= 2:
            {
                var installation = discovery.TryLoad(args[1]) ?? throw new InvalidOperationException("Папка zapret не найдена.");
                await processService.StopAsync(installation);
                return 0;
            }

            case "--install-service" when args.Length >= 3:
            {
                var installation = discovery.TryLoad(args[1]) ?? throw new InvalidOperationException("Папка zapret не найдена.");
                var profile = installation.Profiles.FirstOrDefault(item =>
                    string.Equals(item.FilePath, args[2], StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.Name, args[2], StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.FileName, args[2], StringComparison.OrdinalIgnoreCase));

                if (profile is null)
                {
                    throw new InvalidOperationException("Выбранный конфиг не найден.");
                }

                var existingRegistration = serviceManager.CaptureRegistrationSnapshot(installation);
                bool startImmediately;
                var explicitStartArg = args.Skip(3).FirstOrDefault(arg =>
                    arg.StartsWith("--start-immediately=", StringComparison.OrdinalIgnoreCase));

                if (explicitStartArg is not null &&
                    bool.TryParse(explicitStartArg["--start-immediately=".Length..], out var parsedStart))
                {
                    startImmediately = parsedStart;
                }
                else
                {
                    startImmediately = ShouldStartServiceOnLegacyInstall(existingRegistration);
                }

                var isLegacyUpdateInPlace = existingRegistration.IsRegistered &&
                    existingRegistration.UsesManagerServiceHost &&
                    string.Equals(existingRegistration.InstallationRootPath, installation.RootPath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(existingRegistration.ProfileToken, profile.FileName, StringComparison.OrdinalIgnoreCase) &&
                    !startImmediately;

                if (isLegacyUpdateInPlace)
                {
                    await serviceManager.UpdateServiceConfigurationInPlaceAsync(
                        installation,
                        profile,
                        serviceHostExecutablePath: null,
                        preservedRegistration: existingRegistration);
                }
                else
                {
                    await serviceManager.InstallAsync(
                        installation,
                        profile,
                        serviceHostExecutablePath: null,
                        startImmediately: startImmediately,
                        preservedRegistration: existingRegistration.IsRegistered ? existingRegistration : null,
                        configureTcpTimestamps: !existingRegistration.IsRegistered);
                }
                return 0;
            }

            case "--remove-service":
                await serviceManager.RemoveAsync();
                return 0;

            case "--apply-update" when args.Length >= 4:
                await updateService.ApplyUpdateAsync(args[1], args[2], args[3]);
                return 0;

            case "--set-game-mode" when args.Length >= 3:
            {
                var installation = discovery.TryLoad(args[1]) ?? throw new InvalidOperationException("Папка zapret не найдена.");
                gameModeService.SetMode(installation, args[2]);
                return 0;
            }

            case "--set-dns-profile" when args.Length >= 2:
            {
                var customPrimary = args.Length >= 3 && !string.Equals(args[2], "__EMPTY__", StringComparison.Ordinal)
                    ? args[2]
                    : null;
                var customSecondary = args.Length >= 4 && !string.Equals(args[3], "__EMPTY__", StringComparison.Ordinal)
                    ? args[3]
                    : null;
                var useDoh = args.Length >= 5 &&
                             bool.TryParse(args[4], out var parsedUseDoh) &&
                             parsedUseDoh;
                var customDohTemplate = args.Length >= 6 && !string.Equals(args[5], "__EMPTY__", StringComparison.Ordinal)
                    ? args[5]
                    : null;
                var resultPath = args.Length >= 7 && !string.IsNullOrWhiteSpace(args[6]) ? args[6] : null;

                try
                {
                    await dnsService.ApplyProfileAsync(args[1], customPrimary, customSecondary, useDoh, customDohTemplate);
                    await WriteAdminTaskResultAsync(resultPath, null);
                    return 0;
                }
                catch (Exception ex)
                {
                    await WriteAdminTaskResultAsync(resultPath, ex.Message);
                    return 1;
                }
            }

            case "--probe-configs" when args.Length >= 4:
            {
                var installation = discovery.TryLoad(args[1]) ?? throw new InvalidOperationException("Папка zapret не найдена.");
                var customTarget = string.Equals(args[2], "__DEFAULT__", StringComparison.Ordinal) ? null : args[2];
                var outputPath = args[3];
                var results = new List<ConfigProbeResult>();

                foreach (var profile in installation.Profiles)
                {
                    results.Add(await connectivityService.ProbeConfigAsync(installation, profile, customTarget));
                }

                var recommended = results
                    .OrderByDescending(item => item.SuccessRate)
                    .ThenByDescending(item => item.SuccessCount)
                    .ThenByDescending(item => item.SupplementarySuccessRate)
                    .ThenByDescending(item => item.SupplementarySuccessCount)
                    .ThenBy(item => item.ConfigName, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();

                var payload = new ProbeBatchResult
                {
                    Results = results,
                    RecommendedConfigName = recommended?.ConfigName
                };

                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                await File.WriteAllTextAsync(
                    outputPath,
                    System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

                return 0;
            }

            case "--probe-configs-progress" when args.Length >= 4:
            {
                var installation = discovery.TryLoad(args[1]) ?? throw new InvalidOperationException("Папка zapret не найдена.");
                var customTarget = string.Equals(args[2], "__DEFAULT__", StringComparison.Ordinal) ? null : args[2];
                var outputPath = args[3];
                var results = new List<ConfigProbeResult>();
                var total = installation.Profiles.Count;

                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                await WriteProgressAsync(outputPath, results, null, 0, total, isCompleted: false);

                foreach (var profile in installation.Profiles)
                {
                    await WriteProgressAsync(outputPath, results, profile.Name, results.Count, total, isCompleted: false);
                    results.Add(await connectivityService.ProbeConfigAsync(installation, profile, customTarget));
                    await WriteProgressAsync(outputPath, results, profile.Name, results.Count, total, isCompleted: false);
                }

                var recommended = results
                    .OrderByDescending(item => item.SuccessRate)
                    .ThenByDescending(item => item.SuccessCount)
                    .ThenByDescending(item => item.SupplementarySuccessRate)
                    .ThenByDescending(item => item.SupplementarySuccessCount)
                    .ThenBy(item => item.AveragePingMilliseconds ?? long.MaxValue)
                    .ThenBy(item => item.ConfigName, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();

                await WriteProgressAsync(outputPath, results, null, results.Count, total, isCompleted: true, recommended?.ConfigName);
                return 0;
            }

            default:
                return null;
        }
    }

    private static async Task WriteProgressAsync(
        string outputPath,
        List<ConfigProbeResult> results,
        string? currentConfigName,
        int completed,
        int total,
        bool isCompleted,
        string? recommendedConfigName = null)
    {
        var payload = new ProbeProgressState
        {
            Results = [.. results],
            CurrentConfigName = currentConfigName,
            CompletedConfigs = completed,
            TotalConfigs = total,
            IsCompleted = isCompleted,
            RecommendedConfigName = recommendedConfigName
        };

        await File.WriteAllTextAsync(
            outputPath,
            System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task WriteAdminTaskResultAsync(string? outputPath, string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        await File.WriteAllTextAsync(outputPath, errorMessage ?? string.Empty);
    }

    internal static bool ShouldStartServiceOnLegacyInstall(
        ServiceRegistrationSnapshot existingRegistration,
        string? managerUpdateLogPath = null,
        string? serviceStartLogPath = null,
        Func<DateTime, bool>? scmStoppedSinceCheck = null,
        DateTime? nowLocal = null)
    {
        if (!existingRegistration.IsRegistered)
        {
            return true;
        }

        if (existingRegistration.IsRunning)
        {
            return true;
        }

        var now = nowLocal ?? DateTime.Now;
        var updateLog = managerUpdateLogPath
            ?? Path.Combine(AppDataPaths.GetManagerUpdateDirectory(), "manager-update.log");
        var legacyUpdateStart = TryReadRecentLegacyUpdateStartLocalTime(updateLog, now);
        if (!legacyUpdateStart.HasValue)
        {
            // Normal explicit --install-service call (not inside active v1.1.0 updater script).
            ZapretServiceLogger.Info("Legacy --install-service: активный сеанс v1.1.0 updater не обнаружен — сохраняем стандартный запуск службы.");
            return true;
        }

        var windowStart = legacyUpdateStart.Value.AddSeconds(-5);
        var windowEnd = now.AddSeconds(30);
        var serviceLog = serviceStartLogPath ?? ZapretServiceLogger.CurrentLogPath;
        if (HasServiceStopEntryInWindow(serviceLog, windowStart, windowEnd))
        {
            ZapretServiceLogger.Info($"Legacy --install-service: найдена остановка службы в журнале в окне [{windowStart:HH:mm:ss}..{windowEnd:HH:mm:ss}] — служба будет запущена.");
            return true;
        }

        var scmStopped = scmStoppedSinceCheck is not null
            ? SafeInvokeScmCheck(scmStoppedSinceCheck, windowStart)
            : HasScmStopEventInWindow(windowStart, windowEnd);
        if (scmStopped)
        {
            ZapretServiceLogger.Info($"Legacy --install-service: найдено SCM-событие остановки в окне [{windowStart:HH:mm:ss}..{windowEnd:HH:mm:ss}] — служба будет запущена.");
            return true;
        }

        // Legacy v1.1.0 updater called --install-service while the service was already Stopped prior to update
        // (or no stop evidence exists in the active update window). Keep stopped rather than auto-starting.
        ZapretServiceLogger.Info($"Legacy --install-service: доказательств работы службы до обновления в окне [{windowStart:HH:mm:ss}..{windowEnd:HH:mm:ss}] нет — оставляем службу остановленной.");
        return false;
    }

    internal static DateTime? TryReadRecentLegacyUpdateStartLocalTime(string logPath, DateTime nowLocal)
    {
        try
        {
            if (!File.Exists(logPath))
            {
                return null;
            }

            var lines = ReadLinesShared(logPath);
            if (lines.Length == 0)
            {
                return null;
            }

            // Find the latest legacy v1.1.0 update start line (distinct from v2.0 transactional log line).
            var startIndex = -1;
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                if (lines[i].Contains("Старт обновления программы.", StringComparison.OrdinalIgnoreCase))
                {
                    startIndex = i;
                    break;
                }
            }

            if (startIndex < 0)
            {
                return null;
            }

            // If that legacy update already logged completion or fatal failure, this --install-service call is NOT part of it!
            for (var i = startIndex + 1; i < lines.Length; i++)
            {
                if (lines[i].Contains("Обновление программы завершено", StringComparison.OrdinalIgnoreCase) ||
                    lines[i].Contains("Ошибка обновления программы", StringComparison.OrdinalIgnoreCase) ||
                    lines[i].Contains("ОШИБКА ОБНОВЛЕНИЯ", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }

            var startLine = lines[startIndex];
            var match = LogTimestampRegex.Match(startLine);
            if (match.Success &&
                DateTime.TryParseExact(
                    match.Groups["ts"].Value,
                    "yyyy-MM-dd HH:mm:ss.fff",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal,
                    out var timestamp))
            {
                var elapsed = nowLocal - timestamp;
                // Allow up to 10 minutes for slow disks/AV scans and up to 30s backward clock skew.
                if (elapsed <= TimeSpan.FromMinutes(10) && elapsed >= TimeSpan.FromSeconds(-30))
                {
                    return timestamp;
                }

                // If Windows clock jumped significantly during the update, fall back to recent file mtime ONLY when the log clearly ends in-progress.
                var lastWriteLocal = File.GetLastWriteTime(logPath);
                var mtimeAge = nowLocal - lastWriteLocal;
                if (mtimeAge <= TimeSpan.FromMinutes(10) && mtimeAge >= TimeSpan.FromSeconds(-30) &&
                    lines.Skip(startIndex).Any(l => l.Contains("Переустанавливаем службу", StringComparison.OrdinalIgnoreCase) ||
                                                    l.Contains("Останавливаем службу", StringComparison.OrdinalIgnoreCase)))
                {
                    return lastWriteLocal.AddSeconds(-30);
                }

                return null;
            }

            // Timestamp missing/corrupt on start line: use file mtime only if written within the last 10 minutes.
            var writeTime = File.GetLastWriteTime(logPath);
            var age = nowLocal - writeTime;
            if (age <= TimeSpan.FromMinutes(10) && age >= TimeSpan.FromSeconds(-30))
            {
                return writeTime.AddSeconds(-30);
            }
        }
        catch
        {
        }

        return null;
    }

    internal static bool HasServiceStopEntrySince(string serviceLogPath, DateTime sinceLocal)
        => HasServiceStopEntryInWindow(serviceLogPath, sinceLocal, DateTime.MaxValue);

    internal static bool HasServiceStopEntryInWindow(string serviceLogPath, DateTime sinceLocal, DateTime untilLocal)
    {
        try
        {
            if (!File.Exists(serviceLogPath))
            {
                return false;
            }

            var lines = ReadLinesShared(serviceLogPath);
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                if (!line.Contains("Получен запрос на остановку службы zapret.", StringComparison.OrdinalIgnoreCase) &&
                    !line.Contains("Служба zapret остановлена.", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var match = LogTimestampRegex.Match(line);
                if (match.Success &&
                    DateTime.TryParseExact(
                        match.Groups["ts"].Value,
                        "yyyy-MM-dd HH:mm:ss.fff",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeLocal,
                        out var timestamp))
                {
                    if (timestamp >= sinceLocal && timestamp <= untilLocal)
                    {
                        return true;
                    }

                    if (timestamp < sinceLocal)
                    {
                        // Older than window; earlier entries are even older.
                        break;
                    }
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static string[] ReadLinesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }
        return [.. lines];
    }

    private static bool SafeInvokeScmCheck(Func<DateTime, bool> check, DateTime windowStart)
    {
        try
        {
            return check(windowStart);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasScmStopEventInWindow(DateTime sinceLocal, DateTime untilLocal)
    {
        try
        {
            var sinceUtc = sinceLocal.ToUniversalTime();
            var untilUtc = untilLocal == DateTime.MaxValue ? DateTime.MaxValue : untilLocal.ToUniversalTime();
            using var log = new EventLog("System");
            for (var i = log.Entries.Count - 1; i >= 0 && i >= log.Entries.Count - 250; i--)
            {
                var entry = log.Entries[i];
                var entryUtc = entry.TimeGenerated.ToUniversalTime();
                if (entryUtc < sinceUtc)
                {
                    break;
                }

                if (entryUtc > untilUtc)
                {
                    continue;
                }

                if (!string.Equals(entry.Source, "Service Control Manager", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var eventId = entry.InstanceId & 0xFFFF;
                if (eventId != 7036)
                {
                    continue;
                }

                var msg = entry.Message ?? string.Empty;
                if (msg.Contains("zapret", StringComparison.OrdinalIgnoreCase) &&
                    (msg.Contains("stopped", StringComparison.OrdinalIgnoreCase) ||
                     msg.Contains("остановлена", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }
}
