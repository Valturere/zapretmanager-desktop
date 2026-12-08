using System.Diagnostics;
using System.Text.Json;
using ZapretManager.Models;

namespace ZapretManager.Services;

public sealed class ZapretProcessService
{
    public async Task StartAsync(ZapretInstallation installation, ConfigProfile profile, bool silentMode = false,
        CancellationToken cancellationToken = default)
    {
        if (silentMode)
        {
            using var process = await ZapretBatchLauncher.StartAndAttachWinwsAsync(
                installation,
                profile,
                ZapretBatchLauncher.DefaultSilentStartTimeout, cancellationToken: cancellationToken);
            await Task.Delay(350, cancellationToken);
            if (process.HasExited)
            {
                throw new ProfileLaunchException(
                    $"Профиль {profile.FileName}: {installation.Engine.ExecutableName} завершился с кодом {process.ExitCode}.",
                    ProfileLaunchFailureKind.ExitedEarly);
            }
            return;
        }

        await EnableTcpTimestampsAsync();
        using var starter = Process.Start(ZapretBatchLauncher.CreateBatchStartInfo(installation, profile, suppressUpdateCheck: false))
            ?? throw new InvalidOperationException($"Не удалось запустить профиль {profile.FileName}.");
    }

    public async Task StopAsync(ZapretInstallation? installation)
    {
        if (installation is null)
        {
            return;
        }

        foreach (var process in ZapretBatchLauncher.EnumerateMatchingWinwsProcesses(installation))
        {
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }

        foreach (var processId in GetRelatedCmdProcessIds(installation))
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            catch
            {
            }
        }
    }

    public async Task StopCheckUpdatesShellsAsync(ZapretInstallation installation)
    {
        foreach (var processId in GetCheckUpdatesShellProcessIds(installation.RootPath))
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            catch
            {
            }
        }
    }

    public async Task StopProcessesUsingInstallationAsync(ZapretInstallation? installation)
    {
        if (installation is null)
        {
            return;
        }

        foreach (var processId in GetProcessIdsUsingInstallationRoot(installation.RootPath))
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            catch
            {
            }
        }
    }

    public int GetRunningProcessCount(ZapretInstallation? installation)
    {
        if (installation is null)
        {
            return 0;
        }

        var count = 0;
        foreach (var process in ZapretBatchLauncher.EnumerateMatchingWinwsProcesses(installation))
        {
            process.Dispose();
            count++;
        }

        return count;
    }

    internal async Task WaitForStateAsync(ZapretInstallation installation, bool shouldBeRunning, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(6))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((GetRunningProcessCount(installation) > 0) == shouldBeRunning)
            {
                return;
            }
            await Task.Delay(250, cancellationToken);
        }

        var state = shouldBeRunning ? "не запустился" : "не остановился";
        var message = $"{installation.Engine.ExecutableName} {state} вовремя.";
        if (shouldBeRunning) throw new ProfileLaunchException(message, ProfileLaunchFailureKind.Timeout);
        throw new TimeoutException(message);
    }

    public int GetProcessCountUsingInstallation(ZapretInstallation? installation)
    {
        if (installation is null)
        {
            return 0;
        }

        return GetProcessIdsUsingInstallationRoot(installation.RootPath).Length;
    }

    private static async Task EnableTcpTimestampsAsync()
    {
        try
        {
            await RunHiddenAsync("netsh.exe", "interface tcp set global timestamps=enabled");
        }
        catch
        {
        }
    }

    private static async Task<string> RunHiddenAsync(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException($"Не удалось запустить {fileName}");

        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}{Environment.NewLine}{stderr}";
    }

    private static IEnumerable<int> GetRelatedCmdProcessIds(ZapretInstallation? installation)
    {
        if (installation is null)
        {
            return [];
        }

        try
        {
            var snapshots = GetProcessSnapshots("cmd.exe", "powershell.exe");
            var seedIds = snapshots
                .Where(snapshot =>
                    snapshot.Name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) &&
                    ReferencesInstallationRoot(snapshot.ExecutablePath, snapshot.CommandLine, installation.RootPath))
                .Select(snapshot => snapshot.ProcessId)
                .ToHashSet();

            return ExpandDescendantProcessIds(snapshots, seedIds)
                .Where(processId => processId != Environment.ProcessId)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static IEnumerable<int> GetCheckUpdatesShellProcessIds(string rootPath)
    {
        try
        {
            var snapshots = GetProcessSnapshots("cmd.exe", "powershell.exe");
            var seedIds = snapshots
                .Where(snapshot => IsCheckUpdatesShell(snapshot.CommandLine) &&
                    ReferencesInstallationRoot(snapshot.ExecutablePath, snapshot.CommandLine, rootPath))
                .Select(snapshot => snapshot.ProcessId)
                .ToHashSet();

            return ExpandDescendantProcessIds(snapshots, seedIds)
                .Where(processId => processId != Environment.ProcessId)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static int[] GetProcessIdsUsingInstallationRoot(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return [];
        }

        try
        {
            var snapshots = GetProcessSnapshots();
            var seedIds = snapshots
                .Where(snapshot => ReferencesInstallationRoot(snapshot.ExecutablePath, snapshot.CommandLine, rootPath))
                .Select(snapshot => snapshot.ProcessId)
                .ToHashSet();

            return ExpandDescendantProcessIds(snapshots, seedIds)
                .Where(processId => processId != Environment.ProcessId)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static IReadOnlyList<ProcessSnapshot> GetProcessSnapshots(params string[] names)
    {
        var filter = names is { Length: > 0 }
            ? string.Join(" or ", names.Select(name => $"Name = '{name.Replace("'", "''")}'"))
            : string.Empty;
        var command = string.IsNullOrWhiteSpace(filter)
            ? "Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name,ExecutablePath,CommandLine | ConvertTo-Json -Depth 2 -Compress"
            : $"Get-CimInstance Win32_Process -Filter \\\"{filter}\\\" | Select-Object ProcessId,ParentProcessId,Name,ExecutablePath,CommandLine | ConvertTo-Json -Depth 2 -Compress";

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });

        if (process is null)
        {
            return [];
        }

        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        try
        {
            if (output.TrimStart().StartsWith("[", StringComparison.Ordinal))
            {
                return JsonSerializer.Deserialize<List<ProcessSnapshot>>(output, options) ?? [];
            }

            var item = JsonSerializer.Deserialize<ProcessSnapshot>(output, options);
            return item is null ? [] : [item];
        }
        catch
        {
            return [];
        }
    }

    private static IEnumerable<int> ExpandDescendantProcessIds(IReadOnlyList<ProcessSnapshot> snapshots, HashSet<int> seedIds)
    {
        if (seedIds.Count == 0)
        {
            return [];
        }

        var childrenByParentId = snapshots
            .GroupBy(snapshot => snapshot.ParentProcessId)
            .ToDictionary(group => group.Key, group => group.Select(item => item.ProcessId).ToArray());

        var result = new HashSet<int>(seedIds);
        var queue = new Queue<int>(seedIds);
        while (queue.Count > 0)
        {
            var parentId = queue.Dequeue();
            if (!childrenByParentId.TryGetValue(parentId, out var children))
            {
                continue;
            }

            foreach (var childId in children)
            {
                if (result.Add(childId))
                {
                    queue.Enqueue(childId);
                }
            }
        }

        return result;
    }

    private static bool IsCheckUpdatesShell(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        return commandLine.Contains("check_updates", StringComparison.OrdinalIgnoreCase) ||
               commandLine.Contains("service check_updates", StringComparison.OrdinalIgnoreCase) ||
               (commandLine.Contains("Flowseal/zapret-discord-youtube", StringComparison.OrdinalIgnoreCase) &&
                (commandLine.Contains("version.txt", StringComparison.OrdinalIgnoreCase) ||
                 commandLine.Contains("releases/latest", StringComparison.OrdinalIgnoreCase) ||
                 commandLine.Contains("Invoke-WebRequest", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool ReferencesInstallationRoot(string executablePath, string commandLine, string rootPath)
    {
        var rootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)) + Path.DirectorySeparatorChar;
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            try
            {
                if (Path.GetFullPath(executablePath).StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
            }
        }

        return !string.IsNullOrWhiteSpace(commandLine) &&
               commandLine.Contains(rootPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ProcessSnapshot
    {
        public int ProcessId { get; init; }
        public int ParentProcessId { get; init; }
        public string Name { get; init; } = string.Empty;
        public string ExecutablePath { get; init; } = string.Empty;
        public string CommandLine { get; init; } = string.Empty;
    }
}
