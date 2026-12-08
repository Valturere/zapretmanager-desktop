using System.Text.RegularExpressions;

namespace ZapretManager.Services;

internal sealed class StorageCleanupService
{
    private const long MaxLogSizeBytes = 512 * 1024;
    private static readonly Regex OrphanedTgDownloadPattern = new(
        @"^tg-ws-proxy-.*-[0-9a-f]{32}\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ManagerUpdateScriptPattern = new(
        @"^apply-manager-update-[0-9a-f]{32}\.ps1$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CompletedTxPattern = new(
        @"^(tx|ack)-[0-9a-f]{32}\.json$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public sealed record CleanupReport(int DeletedFiles, int DeletedDirectories, IReadOnlyList<string> DeferredPaths);

    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsWithinDirectory(string candidatePath, string allowedRoot)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(allowedRoot))
        {
            return false;
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowedRoot)) + Path.DirectorySeparatorChar;
        var fullCandidate = Path.GetFullPath(candidatePath);
        return fullCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    public CleanupReport CleanupManagerUpdateArtifacts(
        string? appDataRoot = null,
        string? activeManagerExecutablePath = null,
        string? activeTransactionId = null,
        bool allowBackupExeCleanup = false)
    {
        var deletedFiles = 0;
        var deletedDirs = 0;
        var deferred = new List<string>();
        var updateDir = AppDataPaths.GetManagerUpdateDirectory(appDataRoot);

        if (Directory.Exists(updateDir) && !IsReparsePoint(updateDir))
        {
            var hasFailedTransaction = Directory.EnumerateFiles(updateDir, "tx-*.failed.json").Any();

            foreach (var dir in SafeEnumerateDirectories(updateDir))
            {
                var name = Path.GetFileName(dir);
                if (!name.StartsWith("staging-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(activeTransactionId) &&
                    name.EndsWith(activeTransactionId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryDeleteDirectoryWithin(dir, updateDir))
                {
                    deletedDirs++;
                }
                else
                {
                    deferred.Add(dir);
                }
            }

            foreach (var file in SafeEnumerateFiles(updateDir))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".failed.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("manager-update.log", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("manager-update.previous.log", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isOwnedTemp =
                    ManagerUpdateScriptPattern.IsMatch(name) ||
                    CompletedTxPattern.IsMatch(name) ||
                    name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                     name.StartsWith("ZapretManager", StringComparison.OrdinalIgnoreCase));

                if (!isOwnedTemp)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(activeTransactionId) &&
                    name.Contains(activeTransactionId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryDeleteFileWithin(file, updateDir))
                {
                    deletedFiles++;
                }
                else
                {
                    deferred.Add(file);
                }
            }

            RotateLogIfNeeded(Path.Combine(updateDir, "manager-update.log"));

            // Only remove temporary manager backup EXE when explicitly confirmed and no failed transaction exists.
            if (allowBackupExeCleanup && !hasFailedTransaction && !string.IsNullOrWhiteSpace(activeManagerExecutablePath))
            {
                var fullExe = Path.GetFullPath(activeManagerExecutablePath);
                var exeDir = Path.GetDirectoryName(fullExe);
                var backupExe = fullExe + ".old";
                if (!string.IsNullOrWhiteSpace(exeDir) && File.Exists(backupExe) && File.Exists(fullExe))
                {
                    if (TryDeleteFileWithin(backupExe, exeDir))
                    {
                        deletedFiles++;
                    }
                    else
                    {
                        deferred.Add(backupExe);
                    }
                }
            }
        }

        var tempWork = AppDataPaths.GetTempWorkDirectory();
        if (Directory.Exists(tempWork) && !IsReparsePoint(tempWork))
        {
            foreach (var dir in SafeEnumerateDirectories(tempWork))
            {
                if (IsReparsePoint(dir))
                {
                    continue;
                }

                var info = new DirectoryInfo(dir);
                if (DateTime.UtcNow - info.LastWriteTimeUtc < TimeSpan.FromMinutes(2))
                {
                    continue;
                }

                if (TryDeleteDirectoryWithin(dir, tempWork))
                {
                    deletedDirs++;
                }
                else
                {
                    deferred.Add(dir);
                }
            }

            foreach (var file in SafeEnumerateFiles(tempWork))
            {
                var name = Path.GetFileName(file);
                if (!name.StartsWith("tcp-freeze-", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = new FileInfo(file);
                if (DateTime.UtcNow - info.LastWriteTimeUtc < TimeSpan.FromMinutes(2))
                {
                    continue;
                }

                if (TryDeleteFileWithin(file, tempWork))
                {
                    deletedFiles++;
                }
                else
                {
                    deferred.Add(file);
                }
            }
        }

        return new CleanupReport(deletedFiles, deletedDirs, deferred);
    }

    public CleanupReport CleanupTgWsProxyTempFiles(string directoryPath)
    {
        var deletedFiles = 0;
        var deferred = new List<string>();
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath) || IsReparsePoint(directoryPath))
        {
            return new CleanupReport(0, 0, deferred);
        }

        foreach (var file in SafeEnumerateFiles(directoryPath))
        {
            var name = Path.GetFileName(file);
            var isOrphanTemp = OrphanedTgDownloadPattern.IsMatch(name) ||
                (name.StartsWith("TgWsProxy", StringComparison.OrdinalIgnoreCase) &&
                 name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

            if (!isOrphanTemp)
            {
                continue;
            }

            if (TryDeleteFileWithin(file, directoryPath))
            {
                deletedFiles++;
            }
            else
            {
                deferred.Add(file);
            }
        }

        return new CleanupReport(deletedFiles, 0, deferred);
    }

    public CleanupReport CleanupFlowsealStagingArtifacts(string activeRootPath, string storageDirectory)
    {
        var deletedDirs = 0;
        var deferred = new List<string>();
        var parentDir = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(activeRootPath)))?.FullName;

        if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir) && !IsReparsePoint(parentDir))
        {
            foreach (var dir in SafeEnumerateDirectories(parentDir))
            {
                var name = Path.GetFileName(dir);
                if (!name.StartsWith(".zapret-staging-", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith(".zapret-install-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryDeleteDirectoryWithin(dir, parentDir))
                {
                    deletedDirs++;
                }
                else
                {
                    deferred.Add(dir);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(storageDirectory) && Directory.Exists(storageDirectory) && !IsReparsePoint(storageDirectory))
        {
            foreach (var dir in SafeEnumerateDirectories(storageDirectory))
            {
                var name = Path.GetFileName(dir);
                if (!name.StartsWith("staging-", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("previous.retained-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryDeleteDirectoryWithin(dir, storageDirectory))
                {
                    deletedDirs++;
                }
                else
                {
                    deferred.Add(dir);
                }
            }
        }

        return new CleanupReport(0, deletedDirs, deferred);
    }

    public static bool TryDeleteFileWithin(string filePath, string allowedRoot)
    {
        try
        {
            if (!IsWithinDirectory(filePath, allowedRoot) || !File.Exists(filePath) || IsReparsePoint(filePath))
            {
                return false;
            }

            File.SetAttributes(filePath, FileAttributes.Normal);
            File.Delete(filePath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryDeleteDirectoryWithin(string directoryPath, string allowedRoot)
    {
        try
        {
            if (!IsWithinDirectory(directoryPath, allowedRoot) || !Directory.Exists(directoryPath) || IsReparsePoint(directoryPath))
            {
                return false;
            }

            DeleteDirectorySafely(directoryPath, allowedRoot);
            return !Directory.Exists(directoryPath);
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteDirectorySafely(string directoryPath, string allowedRoot)
    {
        if (!IsWithinDirectory(directoryPath, allowedRoot) || IsReparsePoint(directoryPath))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directoryPath))
        {
            if (IsReparsePoint(file))
            {
                continue;
            }

            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }

        foreach (var subDirectory in Directory.EnumerateDirectories(directoryPath))
        {
            if (IsReparsePoint(subDirectory))
            {
                continue;
            }

            DeleteDirectorySafely(subDirectory, allowedRoot);
        }

        if (!Directory.EnumerateFileSystemEntries(directoryPath).Any())
        {
            File.SetAttributes(directoryPath, FileAttributes.Normal);
            Directory.Delete(directoryPath, recursive: false);
        }
    }

    private static void RotateLogIfNeeded(string logPath)
    {
        try
        {
            if (!File.Exists(logPath) || IsReparsePoint(logPath))
            {
                return;
            }

            var info = new FileInfo(logPath);
            if (info.Length < MaxLogSizeBytes)
            {
                return;
            }

            var previous = Path.Combine(Path.GetDirectoryName(logPath)!, "manager-update.previous.log");
            if (File.Exists(previous))
            {
                File.Delete(previous);
            }

            File.Move(logPath, previous);
        }
        catch
        {
        }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root).ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string root)
    {
        try
        {
            return Directory.EnumerateFiles(root).ToArray();
        }
        catch
        {
            return [];
        }
    }
}
