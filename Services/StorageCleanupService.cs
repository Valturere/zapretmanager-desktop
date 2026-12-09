using System.Text.Json;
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
    private static readonly Regex SettingsBackupPattern = new(
        @"^settings-[0-9a-f]{32}\.bak\.json$",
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
        bool allowBackupExeCleanup = false,
        string? currentDisplayVersion = null)
    {
        var deletedFiles = 0;
        var deletedDirs = 0;
        var deferred = new List<string>();
        var updateDir = AppDataPaths.GetManagerUpdateDirectory(appDataRoot);

        // Never run cleanup while an active updater process holds the self-update mutex.
        if (!string.IsNullOrWhiteSpace(activeManagerExecutablePath) &&
            ManagerUpdateService.IsUpdaterMutexHeld(activeManagerExecutablePath))
        {
            deferred.Add(updateDir);
            return new CleanupReport(0, 0, deferred);
        }

        if (Directory.Exists(updateDir) && !IsReparsePoint(updateDir))
        {
            var allFiles = SafeEnumerateFiles(updateDir).ToArray();
            var hasUnfinishedTx = HasUnfinishedOrProtectingTransaction(allFiles, activeTransactionId);
            var verifiedCommitFile = FindVerifiedCommittedTransaction(allFiles, activeManagerExecutablePath, currentDisplayVersion);

            // Preserve staging, scripts, journals, settings backups, and .old whenever ANY unfinished or failed transaction exists!
            if (!hasUnfinishedTx)
            {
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

                // Delete ZapretManager.exe.old ONLY when explicitly permitted AND a verified committed transaction proves
                // the active EXE is valid, matches ExpectedVersion, and runtime restoration succeeded.
                var backupDeletedOrAbsent = true;
                if (allowBackupExeCleanup &&
                    verifiedCommitFile is not null &&
                    !string.IsNullOrWhiteSpace(activeManagerExecutablePath))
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
                            backupDeletedOrAbsent = false;
                            deferred.Add(backupExe);
                        }
                    }
                }
                else if (allowBackupExeCleanup && !string.IsNullOrWhiteSpace(activeManagerExecutablePath))
                {
                    var unknownBackup = Path.GetFullPath(activeManagerExecutablePath) + ".old";
                    if (File.Exists(unknownBackup))
                    {
                        // Do NOT blindly delete an unknown .old without verified commit evidence!
                        deferred.Add(unknownBackup);
                    }
                }

                foreach (var file in allFiles)
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".failed.json", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("manager-update.log", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("manager-update.previous.log", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (name.EndsWith(".committed.json", StringComparison.OrdinalIgnoreCase))
                    {
                        // Keep the committed proof file if .old deletion was deferred!
                        if (!backupDeletedOrAbsent && string.Equals(file, verifiedCommitFile, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (TryDeleteFileWithin(file, updateDir)) deletedFiles++;
                        else deferred.Add(file);
                        continue;
                    }

                    var isOwnedTemp =
                        ManagerUpdateScriptPattern.IsMatch(name) ||
                        SettingsBackupPattern.IsMatch(name) ||
                        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("recover-manager-update.ps1", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("recover-manager-update.cmd", StringComparison.OrdinalIgnoreCase) ||
                        (name.StartsWith("ack-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) ||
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
            }
            else if (!string.IsNullOrWhiteSpace(activeManagerExecutablePath))
            {
                var preservedBackup = Path.GetFullPath(activeManagerExecutablePath) + ".old";
                if (File.Exists(preservedBackup))
                {
                    deferred.Add(preservedBackup);
                }
            }

            RotateLogIfNeeded(Path.Combine(updateDir, "manager-update.log"));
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

    private static bool HasUnfinishedOrProtectingTransaction(string[] files, string? activeTransactionId)
    {
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith("tx-", StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (name.EndsWith(".committed.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".reported.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".recovered.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (name.EndsWith(".failed.json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    ReadOnlySpan<byte> bytes = File.ReadAllBytes(file);
                    if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
                    using var doc = JsonDocument.Parse(bytes.ToArray());
                    var root = doc.RootElement;
                    var hasUsableFalse = root.TryGetProperty("usableExeAvailable", out var ua) && ua.ValueKind == JsonValueKind.False;
                    var hasBackupPreserved = root.TryGetProperty("backupPreserved", out var bp) && bp.ValueKind == JsonValueKind.True;
                    var isRollbackFailed = root.TryGetProperty("rollbackOutcome", out var ro) &&
                        string.Equals(ro.GetString(), "RollbackFailed", StringComparison.OrdinalIgnoreCase);
                    if (hasUsableFalse || hasBackupPreserved || isRollbackFailed)
                    {
                        return true;
                    }
                }
                catch
                {
                    return true;
                }

                continue;
            }

            if (!string.IsNullOrWhiteSpace(activeTransactionId) &&
                name.Contains(activeTransactionId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Plain uncommitted tx-<id>.json -> unfinished transaction!
            return true;
        }

        return false;
    }

    private static string? FindVerifiedCommittedTransaction(
        string[] files,
        string? activeManagerExecutablePath,
        string? currentDisplayVersion)
    {
        if (string.IsNullOrWhiteSpace(activeManagerExecutablePath) || !File.Exists(activeManagerExecutablePath))
        {
            return null;
        }

        var fullExe = Path.GetFullPath(activeManagerExecutablePath);
        try
        {
            PortableExecutableValidator.ValidateWindowsExecutable(fullExe, requireMatchingOsArchitecture: true);
        }
        catch
        {
            return null;
        }

        var actualVersion = ManagerUpdateService.NormalizeVersion(
            currentDisplayVersion ?? PortableExecutableValidator.ReadProductOrFileVersion(fullExe) ?? string.Empty);

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith("tx-", StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".committed.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                ReadOnlySpan<byte> bytes = File.ReadAllBytes(file);
                if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
                using var doc = JsonDocument.Parse(bytes.ToArray());
                var root = doc.RootElement;
                var target = root.TryGetProperty("targetExecutablePath", out var targetProp) ? targetProp.GetString() : null;
                var expectedVersion = root.TryGetProperty("expectedVersion", out var verProp) ? verProp.GetString() : null;
                var runtimeVerified = root.TryGetProperty("runtimeVerified", out var rvProp) && rvProp.ValueKind == JsonValueKind.True;

                if (!runtimeVerified || string.IsNullOrWhiteSpace(target))
                {
                    continue;
                }

                if (!string.Equals(Path.GetFullPath(target), fullExe, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(expectedVersion) &&
                    !string.IsNullOrWhiteSpace(actualVersion) &&
                    !string.Equals(ManagerUpdateService.NormalizeVersion(expectedVersion), actualVersion, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return file;
            }
            catch
            {
            }
        }

        return null;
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
