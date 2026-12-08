using System.Diagnostics;
using ZapretManager.Models;

namespace ZapretManager.Services;

internal static class ZapretBatchLauncher
{
    public static readonly TimeSpan DefaultSilentStartTimeout = TimeSpan.FromSeconds(25);

    public static async Task<Process> StartAndAttachWinwsAsync(
        ZapretInstallation installation,
        ConfigProfile profile,
        TimeSpan detectionTimeout,
        bool suppressUpdateCheck = true,
        CancellationToken cancellationToken = default)
    {
        var knownProcessIds = new HashSet<int>();
        foreach (var process in EnumerateMatchingWinwsProcesses(installation))
        {
            using (process)
            {
                knownProcessIds.Add(process.Id);
            }
        }

        using var starterProcess = Process.Start(CreateBatchStartInfo(installation, profile, suppressUpdateCheck))
            ?? throw new InvalidOperationException($"Не удалось запустить профиль {profile.FileName}.");

        var timer = Stopwatch.StartNew();
        try
        {
            while (timer.Elapsed < detectionTimeout)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var matches = EnumerateMatchingWinwsProcesses(installation)
                    .OrderByDescending(GetSafeStartTimeUtc)
                    .ToList();
                var candidate = matches.FirstOrDefault(process => !knownProcessIds.Contains(process.Id));
                foreach (var process in matches)
                {
                    if (!ReferenceEquals(process, candidate)) process.Dispose();
                }
                if (candidate is not null) return candidate;

                if (starterProcess.HasExited && starterProcess.ExitCode != 0)
                {
                    throw new ProfileLaunchException(
                        $"Профиль {profile.FileName} завершился до запуска {installation.Engine.ExecutableName}. Код выхода: {starterProcess.ExitCode}.",
                        ProfileLaunchFailureKind.NotStarted);
                }
                await Task.Delay(250, cancellationToken);
            }
            throw new ProfileLaunchException(
                $"Профиль {profile.FileName} не успел запустить {installation.Engine.ExecutableName}.",
                ProfileLaunchFailureKind.Timeout);
        }
        catch
        {
            if (!starterProcess.HasExited)
            {
                starterProcess.Kill(entireProcessTree: true);
                await starterProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            throw;
        }
    }

    internal static ProcessStartInfo CreateBatchStartInfo(ZapretInstallation installation, ConfigProfile profile, bool suppressUpdateCheck)
    {
        var profilePath = Path.GetFullPath(profile.FilePath);
        if (!string.Equals(Path.GetDirectoryName(profilePath), installation.RootPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(profilePath), ".bat", StringComparison.OrdinalIgnoreCase) ||
            !installation.Profiles.Any(item => string.Equals(item.FilePath, profilePath, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Профиль не входит в выбранную установку Zapret.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            WorkingDirectory = installation.RootPath,
            Arguments = "/d /s /v:off /c \"\"%ZAPRETMANAGER_PROFILE_BAT%\"\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.Environment["ZAPRETMANAGER_PROFILE_BAT"] = profilePath;

        if (suppressUpdateCheck)
        {
            startInfo.Environment["NO_UPDATE_CHECK"] = "1";
        }

        return startInfo;
    }

    internal static IEnumerable<Process> EnumerateMatchingWinwsProcesses(ZapretInstallation installation)
    {
        foreach (var process in Process.GetProcessesByName(installation.Engine.ProcessName))
        {
            if (BelongsToInstallation(process, installation))
            {
                yield return process;
            }
            else
            {
                process.Dispose();
            }
        }
    }

    private static bool BelongsToInstallation(Process process, ZapretInstallation installation)
    {
        try
        {
            var path = process.MainModule?.FileName;
            return path is not null &&
                   string.Equals(Path.GetFullPath(path), installation.Engine.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    private static DateTime GetSafeStartTimeUtc(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime();
        }
        catch
        {
            return DateTime.MinValue;
        }
    }
}
