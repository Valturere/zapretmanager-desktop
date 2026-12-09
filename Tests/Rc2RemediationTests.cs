using System.Diagnostics;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using ZapretManager.Desktop;
using ZapretManager.Models;
using ZapretManager.Services;
using Xunit;

namespace ZapretManager.Tests;

public sealed class Rc2RemediationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ZapretManager.Tests", "RC2-" + Guid.NewGuid().ToString("N"));
    private readonly string _appData;

    public Rc2RemediationTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _appData = Path.Combine(_root, "AppData");
        Directory.CreateDirectory(_appData);
    }

    // =========================================================================
    // 1. Flowseal Multi-Phase Crash Recovery (Section 4)
    // =========================================================================

    [Theory]
    [InlineData(ZapretRuntimeMode.Service, true, true, true)]
    [InlineData(ZapretRuntimeMode.Stopped, true, false, true)]
    [InlineData(ZapretRuntimeMode.Manual, false, false, true)]
    [InlineData(ZapretRuntimeMode.Stopped, false, false, false)]
    public async Task FlowsealRecoveryActiveMovedToBackupRestoresFilesAndExactRuntimeState(
        ZapretRuntimeMode mode,
        bool serviceRegistered,
        bool serviceRunning,
        bool expectRestoreCall)
    {
        var activeRoot = Path.Combine(_root, "Flowseal-" + Guid.NewGuid().ToString("N")[..6], "Zapret");
        var updateService = new UpdateService(_appData);
        var storageDir = updateService.GetStorageDirectoryForRoot(activeRoot);
        Directory.CreateDirectory(storageDir);

        var prevPath = Path.Combine(storageDir, "previous");
        var retainedPath = Path.Combine(storageDir, "previous.retained-test");
        var stagingPath = Path.Combine(storageDir, "staging-update-test");
        CreateFakeZapretTree(prevPath, "1.10.4", 1, ["general.bat", "general (ALT).bat"]);
        CreateFakeZapretTree(retainedPath, "1.9.7", 1, ["general.bat"]);
        CreateFakeZapretTree(stagingPath, "2.0.0", 2, ["general.bat"]);

        var priorState = BuildPriorState(activeRoot, "1.10.4", mode, serviceRegistered, serviceRunning, "general (ALT).bat");
        var journal = new FlowsealTransactionJournal(
            TransactionId: Guid.NewGuid().ToString("N"),
            InstallationId: activeRoot + "|1.10.4",
            Operation: "update",
            Phase: FlowsealTransactionPhase.ActiveMovedToBackup,
            ActiveRootPath: activeRoot,
            StorageDirectoryPath: storageDir,
            SourceVersion: "1.10.4",
            TargetVersion: "2.0.0",
            PriorState: priorState,
            EffectiveReplacementProfile: "general.bat",
            StagingPath: stagingPath,
            SwapPath: null,
            PreviousBackupPath: prevPath,
            RetainedPreviousPath: retainedPath,
            HadPriorPreviousBackup: true,
            OwnerPid: 999999,
            OwnerStartTicks: 1,
            CreatedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
            UpdatedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-2));

        var txPath = updateService.GetTransactionFilePath(activeRoot);
        AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(journal));

        var restoreCalls = new List<(string Version, ZapretStateSnapshot State, string? Replacement)>();
        var result = await updateService.RecoverIncompleteTransactionAsync(
            activeRoot,
            restoreRuntimeOverride: (install, state, replacement, _) =>
            {
                restoreCalls.Add((install.Version, state, replacement));
                return Task.CompletedTask;
            });

        Assert.True(result.HadTransaction);
        Assert.True(result.Recovered);
        Assert.False(result.IsBlocked);
        Assert.False(File.Exists(txPath));
        Assert.False(Directory.Exists(stagingPath));

        // Active root restored to 1.10.4; retained previous 1.9.7 restored to previous slot!
        var loadedActive = new ZapretDiscoveryService().TryLoad(activeRoot);
        Assert.NotNull(loadedActive);
        Assert.Equal("1.10.4", loadedActive!.Version);
        var loadedPrev = new ZapretDiscoveryService().TryLoad(prevPath);
        Assert.NotNull(loadedPrev);
        Assert.Equal("1.9.7", loadedPrev!.Version);

        if (expectRestoreCall)
        {
            var call = Assert.Single(restoreCalls);
            Assert.Equal("1.10.4", call.Version);
            Assert.Equal(serviceRunning, call.State.Service.IsRunning);
            Assert.Equal(mode, call.State.RuntimeMode);
            Assert.Null(call.Replacement);
        }
        else
        {
            Assert.Empty(restoreCalls);
        }
    }

    [Fact]
    public async Task FlowsealRecoveryHandlesPreparedPreviousRotatedNewInstalledForwardAndRollbackAndRuntimeRestored()
    {
        var updateService = new UpdateService(_appData);

        // 1. Prepared (before stop) -> cleans staging only, does not touch runtime.
        {
            var activeRoot = Path.Combine(_root, "P1", "Zapret");
            CreateFakeZapretTree(activeRoot, "1.10.4", 1, ["general.bat"]);
            var storageDir = updateService.GetStorageDirectoryForRoot(activeRoot);
            var stagingPath = Path.Combine(storageDir, "staging-p1");
            CreateFakeZapretTree(stagingPath, "2.0.0", 2, ["general.bat"]);
            var txPath = updateService.GetTransactionFilePath(activeRoot);
            AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(new FlowsealTransactionJournal(
                Guid.NewGuid().ToString("N"), activeRoot + "|1.10.4", "update", FlowsealTransactionPhase.Prepared,
                activeRoot, storageDir, "1.10.4", "2.0.0", BuildPriorState(activeRoot, "1.10.4", ZapretRuntimeMode.Service, true, true, "general.bat"),
                "general.bat", stagingPath, null, Path.Combine(storageDir, "previous"), null, false, 999999, 1,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)));

            var called = false;
            var res = await updateService.RecoverIncompleteTransactionAsync(activeRoot, (_, _, _, _) => { called = true; return Task.CompletedTask; });
            Assert.True(res.Recovered);
            Assert.False(called);
            Assert.False(Directory.Exists(stagingPath));
            Assert.False(File.Exists(txPath));
        }

        // 2. PreviousRotated -> restores retained previous back to previous slot and restores runtime.
        {
            var activeRoot = Path.Combine(_root, "P2", "Zapret");
            CreateFakeZapretTree(activeRoot, "1.10.4", 1, ["general.bat"]);
            var storageDir = updateService.GetStorageDirectoryForRoot(activeRoot);
            var prevPath = Path.Combine(storageDir, "previous");
            var retainedPath = Path.Combine(storageDir, "previous.retained-p2");
            CreateFakeZapretTree(retainedPath, "1.9.7", 1, ["general.bat"]);
            var txPath = updateService.GetTransactionFilePath(activeRoot);
            AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(new FlowsealTransactionJournal(
                Guid.NewGuid().ToString("N"), activeRoot + "|1.10.4", "update", FlowsealTransactionPhase.PreviousRotated,
                activeRoot, storageDir, "1.10.4", "2.0.0", BuildPriorState(activeRoot, "1.10.4", ZapretRuntimeMode.Service, true, true, "general.bat"),
                "general.bat", null, null, prevPath, retainedPath, true, 999999, 1,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)));

            var restoredVersions = new List<string>();
            var res = await updateService.RecoverIncompleteTransactionAsync(activeRoot, (i, _, _, _) => { restoredVersions.Add(i.Version); return Task.CompletedTask; });
            Assert.True(res.Recovered);
            Assert.True(Directory.Exists(prevPath));
            Assert.Equal(["1.10.4"], restoredVersions);
        }

        // 3. NewInstalled -> forward runtime restore fails on 2.0.0 -> automatically rolls back to 1.10.4!
        {
            var activeRoot = Path.Combine(_root, "P3", "Zapret");
            CreateFakeZapretTree(activeRoot, "2.0.0", 2, ["general.bat"]);
            var storageDir = updateService.GetStorageDirectoryForRoot(activeRoot);
            var prevPath = Path.Combine(storageDir, "previous");
            var retainedPath = Path.Combine(storageDir, "previous.retained-p3");
            CreateFakeZapretTree(prevPath, "1.10.4", 1, ["general.bat"]);
            CreateFakeZapretTree(retainedPath, "1.9.7", 1, ["general.bat"]);
            var txPath = updateService.GetTransactionFilePath(activeRoot);
            AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(new FlowsealTransactionJournal(
                Guid.NewGuid().ToString("N"), activeRoot + "|1.10.4", "update", FlowsealTransactionPhase.NewInstalled,
                activeRoot, storageDir, "1.10.4", "2.0.0", BuildPriorState(activeRoot, "1.10.4", ZapretRuntimeMode.Service, true, true, "general.bat"),
                "general.bat", null, null, prevPath, retainedPath, true, 999999, 1,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)));

            var attempts = new List<string>();
            var res = await updateService.RecoverIncompleteTransactionAsync(activeRoot, (install, _, _, _) =>
            {
                attempts.Add(install.Version);
                if (install.Version == "2.0.0") throw new InvalidOperationException("Simulated service start error");
                return Task.CompletedTask;
            });

            Assert.True(res.Recovered);
            Assert.False(res.IsBlocked);
            Assert.Equal(["2.0.0", "1.10.4"], attempts);
            Assert.Equal("1.10.4", new ZapretDiscoveryService().TryLoad(activeRoot)!.Version);
            Assert.Equal("1.9.7", new ZapretDiscoveryService().TryLoad(prevPath)!.Version);
        }

        // 4. RuntimeRestored -> cleans retained backup and journal.
        {
            var activeRoot = Path.Combine(_root, "P4", "Zapret");
            CreateFakeZapretTree(activeRoot, "2.0.0", 2, ["general.bat"]);
            var storageDir = updateService.GetStorageDirectoryForRoot(activeRoot);
            var retainedPath = Path.Combine(storageDir, "previous.retained-p4");
            CreateFakeZapretTree(retainedPath, "1.9.7", 1, ["general.bat"]);
            var txPath = updateService.GetTransactionFilePath(activeRoot);
            AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(new FlowsealTransactionJournal(
                Guid.NewGuid().ToString("N"), activeRoot + "|1.10.4", "update", FlowsealTransactionPhase.RuntimeRestored,
                activeRoot, storageDir, "1.10.4", "2.0.0", BuildPriorState(activeRoot, "1.10.4", ZapretRuntimeMode.Stopped, false, false, null),
                null, null, null, Path.Combine(storageDir, "previous"), retainedPath, true, 999999, 1,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)));

            var res = await updateService.RecoverIncompleteTransactionAsync(activeRoot);
            Assert.True(res.Recovered);
            Assert.False(Directory.Exists(retainedPath));
            Assert.False(File.Exists(txPath));
        }
    }

    [Fact]
    public async Task FlowsealRecoveryRejectsCorruptJournalAndArbitraryPathsAndBlocksDesktopSession()
    {
        var activeRoot = Path.Combine(_root, "CorruptTest", "Zapret");
        CreateFakeZapretTree(activeRoot, "1.10.4", 1, ["general.bat"]);
        var arbitraryUserDir = Path.Combine(_root, "MyPersonalDocs");
        Directory.CreateDirectory(arbitraryUserDir);
        File.WriteAllText(Path.Combine(arbitraryUserDir, "important.txt"), "do not delete");

        var updateService = new UpdateService(_appData);
        var storageDir = updateService.GetStorageDirectoryForRoot(activeRoot);
        Directory.CreateDirectory(storageDir);
        var txPath = updateService.GetTransactionFilePath(activeRoot);

        // Case A: Journal pointing StagingPath to an arbitrary user directory MUST be blocked!
        AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(new FlowsealTransactionJournal(
            Guid.NewGuid().ToString("N"), activeRoot + "|1.10.4", "update", FlowsealTransactionPhase.Prepared,
            activeRoot, storageDir, "1.10.4", "2.0.0", null, null,
            StagingPath: arbitraryUserDir, SwapPath: null, PreviousBackupPath: null, RetainedPreviousPath: null,
            HadPriorPreviousBackup: false, OwnerPid: 999999, OwnerStartTicks: 1,
            CreatedAtUtc: DateTimeOffset.UtcNow, UpdatedAtUtc: DateTimeOffset.UtcNow)));

        var blockedPathResult = await updateService.RecoverIncompleteTransactionAsync(activeRoot);
        Assert.True(blockedPathResult.IsBlocked);
        Assert.True(File.Exists(Path.Combine(arbitraryUserDir, "important.txt")));
        Assert.True(File.Exists(txPath));

        // Case B: Corrupted JSON journal MUST be blocked and surfaced in DesktopSession!
        File.WriteAllText(txPath, "{ broken-json");
        var corruptResult = await updateService.RecoverIncompleteTransactionAsync(activeRoot);
        Assert.True(corruptResult.IsBlocked);
        Assert.True(File.Exists(txPath));

        // DesktopSession.Initialize surfaces blocked recovery and blocks mutating operations (no silent catch).
        var settingsDir = Path.Combine(_root, "SessionBlocked");
        Directory.CreateDirectory(settingsDir);
        var settingsSvc = new AppSettingsService(settingsDir);
        settingsSvc.SaveMigrated(new AppSettings { LastInstallationPath = activeRoot });

        // Point DesktopSession's UpdateService to the same AppData root via environment variable override
        const string appDataEnvVar = "ZAPRETMANAGER_APPDATA_ROOT";
        var prevEnv = Environment.GetEnvironmentVariable(appDataEnvVar);
        Environment.SetEnvironmentVariable(appDataEnvVar, _appData);
        try
        {
            var session = new DesktopSession(settingsSvc, isolated: false);
            session.Initialize();
            Assert.True(session.HasBlockedFlowsealRecovery);
            var snapJson = JsonSerializer.Serialize(session.Snapshot(), DesktopSession.Json);
            using var snapDoc = JsonDocument.Parse(snapJson);
            var names = snapDoc.RootElement.GetProperty("diagnostic").GetProperty("checks")
                .EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToArray();
            Assert.Contains("Аварийное восстановление Zapret", names);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                session.ExecuteAsync("startZapret", Parse("{}"), default));
        }
        finally
        {
            Environment.SetEnvironmentVariable(appDataEnvVar, prevEnv);
        }
    }

    // =========================================================================
    // 2. Manager Self-Update Pre-Swap Rollback, Interrupted Recovery & .old Cleanup (Sections 5, 6, 7)
    // =========================================================================

    [Fact]
    public async Task ManagerUpdaterPreSwapLockedExeRecordsOriginalIntactAndPreservesOriginalWithoutOld()
    {
        var workDir = Path.Combine(_root, "PreSwapLock");
        var updateDir = Path.Combine(workDir, "Update");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(updateDir);

        // Use a real minimal PE that exits immediately if relaunched (hostname.exe copy).
        var realSmallExe = ResolveSystemSmallExecutable();
        var targetExe = Path.Combine(workDir, "ZapretManager.exe");
        var sourceExe = Path.Combine(updateDir, "candidate.exe");
        var backupExe = targetExe + ".old";
        File.Copy(realSmallExe, targetExe);
        File.Copy(realSmallExe, sourceExe);

        var txId = Guid.NewGuid().ToString("N");
        var txPath = Path.Combine(updateDir, $"tx-{txId}.json");
        var ackPath = Path.Combine(updateDir, $"ack-{txId}.json");
        var logPath = Path.Combine(updateDir, "manager-update.log");
        var scriptPath = Path.Combine(updateDir, $"apply-manager-update-{txId}.ps1");
        File.WriteAllText(txPath, JsonSerializer.Serialize(new { transactionId = txId, phase = "Prepared", targetExecutablePath = targetExe }));
        File.WriteAllText(scriptPath, ManagerUpdateService.BuildUpdateScriptContent(), new UTF8Encoding(true));

        // Hold an exclusive lock on targetExe to force pre-swap lock failure BEFORE .old is created!
        using (var lockStream = new FileStream(targetExe, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var (exitCode, stderr) = await RunPowerShellScriptAsync(
                scriptPath,
                $"-CurrentProcessId 0 -TransactionId \"{txId}\" -ExpectedVersion \"2.0.0-rc.2\" " +
                $"-SourcePath \"{sourceExe}\" -TargetPath \"{targetExe}\" -BackupPath \"{backupExe}\" " +
                $"-AckPath \"{ackPath}\" -TransactionFilePath \"{txPath}\" -LogPath \"{logPath}\" " +
                $"-ServiceBelongsFlag 0 -ServiceWasRunningFlag 0 -AckTimeoutSeconds 5 -UnlockTimeoutMs 900");

            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrWhiteSpace(stderr), stderr);
        }

        var failedPath = Path.ChangeExtension(txPath, ".failed.json");
        Assert.True(File.Exists(failedPath));
        Assert.False(File.Exists(backupExe));
        Assert.True(File.Exists(targetExe));

        using var failedDoc = JsonDocument.Parse(File.ReadAllText(failedPath));
        var root = failedDoc.RootElement;
        Assert.Equal("OriginalIntact", root.GetProperty("rollbackOutcome").GetString());
        Assert.True(root.GetProperty("usableExeAvailable").GetBoolean());
        Assert.False(root.GetProperty("targetMovedToBackup").GetBoolean());
        Assert.False(root.GetProperty("candidateInstalled").GetBoolean());
        Assert.Contains("занят", root.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ManagerUpdaterPostBackupFailureRestoresOldExeAndSettingsBackup()
    {
        var workDir = Path.Combine(_root, "PostBackupRollback");
        var updateDir = Path.Combine(workDir, "Update");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(updateDir);

        var realSmallExe = ResolveSystemSmallExecutable();
        var targetExe = Path.Combine(workDir, "ZapretManager.exe");
        var sourceExe = Path.Combine(updateDir, "candidate.exe");
        var backupExe = targetExe + ".old";
        File.Copy(realSmallExe, targetExe);
        File.Copy(realSmallExe, sourceExe);
        var originalBytes = File.ReadAllBytes(targetExe);

        var settingsPath = Path.Combine(workDir, "settings.json");
        var settingsBackupPath = Path.Combine(updateDir, "settings-backup.json");
        File.WriteAllText(settingsPath, """{"ApplicationThemeMode":"corrupted-by-candidate"}""");
        File.WriteAllText(settingsBackupPath, """{"ApplicationThemeMode":"dark"}""");

        var txId = Guid.NewGuid().ToString("N");
        var txPath = Path.Combine(updateDir, $"tx-{txId}.json");
        var ackPath = Path.Combine(updateDir, $"ack-{txId}.json");
        var logPath = Path.Combine(updateDir, "manager-update.log");
        var scriptPath = Path.Combine(updateDir, $"apply-manager-update-{txId}.ps1");
        File.WriteAllText(txPath, JsonSerializer.Serialize(new { transactionId = txId, phase = "Prepared", targetExecutablePath = targetExe }));
        File.WriteAllText(scriptPath, ManagerUpdateService.BuildUpdateScriptContent(), new UTF8Encoding(true));

        // Candidate exits immediately without writing readiness ack -> triggers post-backup rollback!
        var (exitCode, stderr) = await RunPowerShellScriptAsync(
            scriptPath,
            $"-CurrentProcessId 0 -TransactionId \"{txId}\" -ExpectedVersion \"2.0.0-rc.2\" " +
            $"-SourcePath \"{sourceExe}\" -TargetPath \"{targetExe}\" -BackupPath \"{backupExe}\" " +
            $"-AckPath \"{ackPath}\" -TransactionFilePath \"{txPath}\" -SettingsFilePath \"{settingsPath}\" " +
            $"-SettingsBackupPath \"{settingsBackupPath}\" -LogPath \"{logPath}\" " +
            $"-ServiceBelongsFlag 0 -ServiceWasRunningFlag 0 -AckTimeoutSeconds 5 -UnlockTimeoutMs 2000");

        Assert.Equal(0, exitCode);
        Assert.True(string.IsNullOrWhiteSpace(stderr), stderr);

        var failedPath = Path.ChangeExtension(txPath, ".failed.json");
        Assert.True(File.Exists(failedPath));
        using var failedDoc = JsonDocument.Parse(File.ReadAllText(failedPath));
        Assert.Equal("RestoredFromBackup", failedDoc.RootElement.GetProperty("rollbackOutcome").GetString());
        Assert.True(failedDoc.RootElement.GetProperty("restoredFromBackup").GetBoolean());
        Assert.True(failedDoc.RootElement.GetProperty("usableExeAvailable").GetBoolean());

        Assert.True(File.Exists(targetExe));
        Assert.False(File.Exists(backupExe));
        Assert.Equal(originalBytes, File.ReadAllBytes(targetExe));
        Assert.Contains("\"dark\"", File.ReadAllText(settingsPath));
    }

    [Fact]
    public async Task InterruptedUpdaterPreservesOldAndStandaloneRecoveryRestoresExecutable()
    {
        var workDir = Path.Combine(_root, "InterruptedUpdater");
        var appData = Path.Combine(workDir, "AppData");
        var updateDir = AppDataPaths.GetManagerUpdateDirectory(appData);
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(updateDir);

        var targetExe = Path.Combine(workDir, "ZapretManager.exe");
        var backupExe = targetExe + ".old";
        File.WriteAllBytes(backupExe, CreateMinimalPe64Bytes());

        var txId = Guid.NewGuid().ToString("N");
        var txPath = Path.Combine(updateDir, $"tx-{txId}.json");
        var settingsBackup = Path.Combine(updateDir, $"settings-{txId}.bak.json");
        var stagingDir = Path.Combine(updateDir, $"staging-{txId}");
        Directory.CreateDirectory(stagingDir);
        File.WriteAllText(settingsBackup, """{"ApplicationThemeMode":"light"}""");

        var tx = new ManagerUpdateTransaction(
            TransactionId: txId,
            ExpectedVersion: "2.0.0-rc.2",
            SourceExecutablePath: Path.Combine(stagingDir, "ZapretManager.exe"),
            TargetExecutablePath: targetExe,
            BackupExecutablePath: backupExe,
            SettingsDirectory: appData,
            SettingsBackupPath: settingsBackup,
            AckFilePath: Path.Combine(updateDir, $"ack-{txId}.json"),
            LogPath: Path.Combine(updateDir, "manager-update.log"),
            RestoreHiddenInTray: false,
            ServiceInstalled: false,
            ServiceBelongsToTargetExecutable: false,
            ServiceWasRunning: false,
            ServiceName: "zapret",
            CreatedAtUtc: DateTimeOffset.UtcNow,
            Phase: "MovedToBackup",
            UpdatedAtUtc: DateTimeOffset.UtcNow);
        AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(tx, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        // Cleanup MUST preserve .old, tx-<id>.json, staging, and settings backup!
        var cleanup = new StorageCleanupService();
        cleanup.CleanupManagerUpdateArtifacts(appData, targetExe, allowBackupExeCleanup: true);
        Assert.True(File.Exists(backupExe));
        Assert.True(File.Exists(txPath));
        Assert.True(Directory.Exists(stagingDir));
        Assert.True(File.Exists(settingsBackup));
        Assert.True(ManagerUpdateService.HasUnfinishedTransactionProtectingBackup(updateDir, targetExe, backupExe));

        // Standalone recovery script restores .old -> targetExe and settings.json without needing GUI!
        var recoveryScript = Path.Combine(updateDir, "recover-manager-update.ps1");
        File.WriteAllText(recoveryScript, ManagerUpdateService.BuildRecoveryScriptContent(), new UTF8Encoding(true));
        var (exitCode, stderr) = await RunPowerShellScriptAsync(recoveryScript, $"-UpdateDirectory \"{updateDir}\"");

        Assert.Equal(0, exitCode);
        Assert.True(string.IsNullOrWhiteSpace(stderr), stderr);
        Assert.True(File.Exists(targetExe));
        Assert.False(File.Exists(backupExe));
        Assert.True(File.Exists(Path.Combine(appData, "settings.json")));
        Assert.True(File.Exists(Path.ChangeExtension(txPath, ".recovered.json")));
    }

    [Fact]
    public void StorageCleanupRemovesManagerOldOnlyWithVerifiedCommittedTransaction()
    {
        var workDir = Path.Combine(_root, "CleanupCriteria");
        var appData = Path.Combine(workDir, "AppData");
        var updateDir = AppDataPaths.GetManagerUpdateDirectory(appData);
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(updateDir);

        var exePath = Path.Combine(workDir, "ZapretManager.exe");
        var oldPath = exePath + ".old";
        File.WriteAllBytes(exePath, CreateMinimalPe64Bytes());
        File.WriteAllBytes(oldPath, CreateMinimalPe64Bytes());

        var cleanup = new StorageCleanupService();

        // Case 1: Unknown .old WITHOUT tx-*.committed.json -> MUST NOT be deleted!
        var r1 = cleanup.CleanupManagerUpdateArtifacts(appData, exePath, allowBackupExeCleanup: true, currentDisplayVersion: "2.0.0-rc.2");
        Assert.True(File.Exists(oldPath));
        Assert.Contains(oldPath, r1.DeferredPaths);

        // Case 2: Valid tx-*.committed.json with matching version & valid PE -> .old IS deleted!
        var txId = Guid.NewGuid().ToString("N");
        var committedPath = Path.Combine(updateDir, $"tx-{txId}.committed.json");
        File.WriteAllText(committedPath, JsonSerializer.Serialize(new
        {
            transactionId = txId,
            expectedVersion = "2.0.0-rc.2",
            targetExecutablePath = exePath,
            backupExecutablePath = oldPath,
            runtimeVerified = true,
            committedAtUtc = DateTimeOffset.UtcNow.ToString("O")
        }));

        var r2 = cleanup.CleanupManagerUpdateArtifacts(appData, exePath, allowBackupExeCleanup: true, currentDisplayVersion: "2.0.0-rc.2");
        Assert.False(File.Exists(oldPath));
        Assert.False(File.Exists(committedPath));
        Assert.True(r2.DeletedFiles >= 2);
    }

    // =========================================================================
    // 3. Direct v1.1.0 Migration Hardening (Sections 3 & 8)
    // =========================================================================

    [Fact]
    public void LegacyInstallServiceHeuristicsHandlesSlowUpdateCompletedLogStaleStopAndThrowingScm()
    {
        var now = new DateTime(2026, 12, 9, 5, 30, 0, DateTimeKind.Local);
        var stoppedReg = new ServiceRegistrationSnapshot(
            true, false, true, true, true, false,
            "\"C:\\ZM\\ZapretManager.exe\" --service-host \"C:\\zapret\" \"general.bat\"",
            @"C:\ZM\ZapretManager.exe", @"C:\zapret", "general.bat", "general", 2, true, null, null, "Zapret");

        // 1. Slow 5-minute update, service stopped 1 hour BEFORE update (stale event!) -> MUST return false!
        var slowUpdateLog = Put(@"Legacy\slow-update.log",
            $"[{now.AddMinutes(-5):yyyy-MM-dd HH:mm:ss.fff}] Старт обновления программы.\r\n");
        var staleStopLog = Put(@"Legacy\stale-stop.log",
            $"[{now.AddHours(-1):yyyy-MM-dd HH:mm:ss.fff}] [INFO] Служба zapret остановлена.\r\n");
        Assert.False(AdminTaskDispatcher.ShouldStartServiceOnLegacyInstall(
            stoppedReg, slowUpdateLog, staleStopLog, _ => throw new UnauthorizedAccessException("SCM denied"), now));

        // 2. Slow 5-minute update, service stopped INSIDE the update window -> MUST return true!
        var inWindowStopLog = Put(@"Legacy\in-window-stop.log",
            $"[{now.AddMinutes(-4):yyyy-MM-dd HH:mm:ss.fff}] [INFO] Служба zapret остановлена.\r\n");
        Assert.True(AdminTaskDispatcher.ShouldStartServiceOnLegacyInstall(
            stoppedReg, slowUpdateLog, inWindowStopLog, _ => false, now));

        // 3. Completed update log followed by normal explicit --install-service -> MUST return true!
        var completedUpdateLog = Put(@"Legacy\completed-update.log",
            $"[{now.AddSeconds(-30):yyyy-MM-dd HH:mm:ss.fff}] Старт обновления программы.\r\n" +
            $"[{now.AddSeconds(-15):yyyy-MM-dd HH:mm:ss.fff}] Обновление программы завершено.\r\n");
        Assert.True(AdminTaskDispatcher.ShouldStartServiceOnLegacyInstall(
            stoppedReg, completedUpdateLog, staleStopLog, _ => false, now));
    }

    [Fact]
    public void StartupLegacySettingsSnapshotCreatesBackupWithoutMutatingSettings()
    {
        var dir = Path.Combine(_root, "V110Snapshot");
        Directory.CreateDirectory(dir);
        var settingsPath = Path.Combine(dir, "settings.json");
        var originalJson = """{"LastSelectedConfigPath":"C:\\zapret\\general.bat","CloseToTrayEnabled":true}""";
        File.WriteAllText(settingsPath, originalJson);

        var svc = new AppSettingsService(dir);
        Assert.True(svc.EnsureLegacySnapshotOnStartup());
        Assert.True(File.Exists(settingsPath + ".v1.1.0.bak"));
        Assert.Equal(originalJson, File.ReadAllText(settingsPath));
        Assert.Equal(originalJson, File.ReadAllText(settingsPath + ".v1.1.0.bak"));
        // Idempotent second call:
        Assert.False(svc.EnsureLegacySnapshotOnStartup());
    }

    // =========================================================================
    // 4. Step-by-Step Diagnostics & ServiceController BFE Check (Sections 10 & 11)
    // =========================================================================

    [Fact]
    public void DiagnosticsServiceControllerQueriesRealBfeAndDistinguishesMissingAndUnknownStates()
    {
        Assert.Equal(13, DiagnosticsService.GetPlannedCheckCount(null));

        var bfeQuery = DiagnosticsService.QueryService("BFE");
        var mpsQuery = DiagnosticsService.QueryService("MpsSvc");
        using var bfeCtrl = new ServiceController("BFE");
        var expectedBfe = bfeCtrl.Status == ServiceControllerStatus.Running
            ? WindowsServiceQueryState.Running
            : WindowsServiceQueryState.Stopped;
        Assert.Equal(expectedBfe, bfeQuery.State);

        var bfeCheck = DiagnosticsService.EvaluateBaseFilteringEngine(bfeQuery, mpsQuery);
        if (bfeQuery.State == WindowsServiceQueryState.Running && mpsQuery.State == WindowsServiceQueryState.Running)
        {
            Assert.Equal(DiagnosticsSeverity.Success, bfeCheck.Severity);
        }

        // Missing service MUST be NotFound (never Stopped!).
        var missing = DiagnosticsService.QueryService("NonExistentService_ZapretTest_" + Guid.NewGuid().ToString("N")[..8]);
        Assert.Equal(WindowsServiceQueryState.NotFound, missing.State);

        // EvaluateBaseFilteringEngine matrix:
        Assert.Equal(DiagnosticsSeverity.Error,
            DiagnosticsService.EvaluateBaseFilteringEngine(
                new(WindowsServiceQueryState.Stopped), new(WindowsServiceQueryState.Running)).Severity);
        Assert.Equal(DiagnosticsSeverity.Warning,
            DiagnosticsService.EvaluateBaseFilteringEngine(
                new(WindowsServiceQueryState.Running), new(WindowsServiceQueryState.Stopped)).Severity);

        var accessDenied = DiagnosticsService.EvaluateBaseFilteringEngine(
            new(WindowsServiceQueryState.AccessDenied, ErrorMessage: "Access denied"),
            new(WindowsServiceQueryState.UnknownError));
        Assert.Equal(DiagnosticsSeverity.Warning, accessDenied.Severity);
        Assert.DoesNotContain("не запущена", accessDenied.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DesktopSessionDiagnosticsStreamsUpfrontTotalProgressWithoutDuplicates()
    {
        var dir = Path.Combine(_root, "DiagStream");
        Directory.CreateDirectory(dir);
        var session = new DesktopSession(new AppSettingsService(dir), isolated: true);
        session.Initialize();

        var observedBusyTotals = new List<int>();
        var observedDone = new List<int>();
        var observedCurrent = new List<string>();
        session.Changed += () =>
        {
            var json = JsonSerializer.Serialize(session.Snapshot(), DesktopSession.Json);
            using var doc = JsonDocument.Parse(json);
            var diag = doc.RootElement.GetProperty("diagnostic");
            if (diag.GetProperty("busy").GetBoolean())
            {
                observedBusyTotals.Add(diag.GetProperty("total").GetInt32());
                observedDone.Add(diag.GetProperty("done").GetInt32());
                var cur = diag.GetProperty("currentCheck").GetString();
                if (!string.IsNullOrWhiteSpace(cur)) observedCurrent.Add(cur);
            }
        };

        await session.ExecuteAsync("runDiagnostics", Parse("{}"), default);

        Assert.NotEmpty(observedBusyTotals);
        Assert.All(observedBusyTotals, total => Assert.True(total >= 13, $"Expected upfront total >= 13, got {total}"));
        Assert.True(observedDone.Count >= 10, "Expected incremental progress snapshots during diagnostics.");
        Assert.NotEmpty(observedCurrent);

        var finalJson = JsonSerializer.Serialize(session.Snapshot(), DesktopSession.Json);
        using var finalDoc = JsonDocument.Parse(finalJson);
        var finalDiag = finalDoc.RootElement.GetProperty("diagnostic");
        Assert.False(finalDiag.GetProperty("busy").GetBoolean());
        Assert.Equal("complete", finalDiag.GetProperty("status").GetString());
        var checkNames = finalDiag.GetProperty("checks").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString()!)
            .ToArray();
        Assert.Equal(checkNames.Length, checkNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(finalDiag.GetProperty("done").GetInt32(), checkNames.Length);
    }

    // =========================================================================
    // 5. Version Comparison & Backend Single Source of Truth (Section 12)
    // =========================================================================

    [Theory]
    [InlineData("1.11.4.0", "1.12.0", true, "update-available")]
    [InlineData("1.12.0.0", "1.12.0", false, "up-to-date")]
    [InlineData("1.12.0", "1.11.4", false, "ahead")]
    [InlineData("2.0.0-rc.1", "2.0.0", true, "update-available")]
    [InlineData("2.0.0-rc.2", "2.0.0-rc.10", true, "update-available")]
    [InlineData("неизвестно", "1.12.0", false, "unknown")]
    public void BackendComponentComparisonHandlesThreeAndFourPartVersionsAndUnknown(
        string installed,
        string available,
        bool expectedUpdate,
        string expectedStatus)
    {
        var cmp = DesktopSession.EvaluateComponentComparison(
            isInstalled: true,
            installedVersion: installed,
            availableVersion: available,
            candidateCompatible: true,
            checkError: null);

        Assert.Equal(expectedUpdate, cmp.UpdateAvailable);
        Assert.Equal(expectedStatus, cmp.Status);
    }

    [Fact]
    public void BackendComponentComparisonReportsErrorAndUncheckedStatesAccurately()
    {
        var errWithoutCache = DesktopSession.EvaluateComponentComparison(true, "1.11.4.0", null, true, "GitHub 403");
        Assert.False(errWithoutCache.UpdateAvailable);
        Assert.Equal("error", errWithoutCache.Status);
        Assert.True(errWithoutCache.IsStale);

        var errWithCachedUpdate = DesktopSession.EvaluateComponentComparison(true, "1.11.4.0", "1.12.0", true, "GitHub 403");
        Assert.True(errWithCachedUpdate.UpdateAvailable);
        Assert.Equal("update-available", errWithCachedUpdate.Status);
        Assert.Equal("GitHub 403", errWithCachedUpdate.Error);
        Assert.True(errWithCachedUpdate.IsStale);

        var uncheckedState = DesktopSession.EvaluateComponentComparison(true, "1.11.4.0", null, true, null);
        Assert.False(uncheckedState.UpdateAvailable);
        Assert.Equal("unchecked", uncheckedState.Status);
    }

    // =========================================================================
    // 6. Offline Licenses & XBOX DNS Removal (Sections 13, 14, 23)
    // =========================================================================

    [Fact]
    public void EmbeddedOfflineLicensesContainRequiredNoticesAndMit()
    {
        var json = JsonSerializer.Serialize(DesktopSession.ReadEmbeddedLicenses(), DesktopSession.Json);
        using var doc = JsonDocument.Parse(json);
        var notices = doc.RootElement.GetProperty("notices").GetString() ?? "";
        var mit = doc.RootElement.GetProperty("mit").GetString() ?? "";

        Assert.Contains("ZapretManager — независимый проект", notices);
        Assert.Contains("Flowseal/zapret-discord-youtube", notices);
        Assert.Contains("Flowseal/tg-ws-proxy", notices);
        Assert.Contains("bol-van/zapret", notices);
        Assert.Contains("bol-van/zapret2", notices);
        Assert.Contains("basil00/WinDivert", notices);
        Assert.Contains("hyperion-cs/dpi-checkers", notices);
        Assert.DoesNotContain("FrameFlow", notices);
        Assert.Contains("WebView2", notices);
        Assert.Contains("React", notices);
        Assert.Contains("Lucide", notices);
        Assert.Contains("MIT License", mit);
        Assert.Contains("Valturere", mit);
    }

    [Fact]
    public void XboxDnsRemovedFromPresetsAndLegacyXboxSettingsLoadSafelyPreservingCustomDns()
    {
        var dns = new DnsService();
        var presets = dns.GetPresetDefinitions("111.88.96.50", "111.88.96.51", "https://custom.example/dns-query");

        Assert.DoesNotContain(presets, p => p.Key.Equals("xbox", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(presets, p => p.Label.Contains("XBOX", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["system", "cloudflare", "google", "quad9", "custom"], presets.Select(p => p.Key).ToArray());

        var dir = Path.Combine(_root, "LegacyXboxSettings");
        Directory.CreateDirectory(dir);
        var svc = new AppSettingsService(dir);
        svc.SaveMigrated(new AppSettings
        {
            PreferredDnsProfileKey = "xbox",
            CustomDnsPrimary = "111.88.96.50",
            CustomDnsSecondary = "111.88.96.51"
        });

        var session = new DesktopSession(svc, isolated: true);
        session.Initialize();
        var snapJson = JsonSerializer.Serialize(session.Snapshot(), DesktopSession.Json);
        using var doc = JsonDocument.Parse(snapJson);
        var net = doc.RootElement.GetProperty("network");
        Assert.Equal("111.88.96.50", net.GetProperty("primary").GetString());
        Assert.Equal("111.88.96.51", net.GetProperty("secondary").GetString());
        var noticeText = doc.RootElement.GetProperty("notice").GetProperty("text").GetString() ?? "";
        Assert.Contains("XBOX DNS", noticeText, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static ZapretStateSnapshot BuildPriorState(
        string rootPath,
        string version,
        ZapretRuntimeMode mode,
        bool serviceRegistered,
        bool serviceRunning,
        string? profileFile)
    {
        var service = serviceRegistered
            ? new ServiceRegistrationSnapshot(
                IsRegistered: true,
                IsRunning: serviceRunning,
                IsStopped: !serviceRunning,
                BelongsToInstallation: true,
                UsesManagerServiceHost: true,
                IsForeignService: false,
                ImagePath: $"\"C:\\ZM\\ZapretManager.exe\" --service-host \"{rootPath}\" \"{profileFile}\"",
                ExecutablePath: @"C:\ZM\ZapretManager.exe",
                InstallationRootPath: rootPath,
                ProfileToken: profileFile,
                ProfileName: Path.GetFileNameWithoutExtension(profileFile),
                StartType: 2,
                DelayedAutoStart: true,
                FailureActions: null,
                FailureActionsOnNonCrashFailures: null,
                Description: "Zapret")
            : ServiceRegistrationSnapshot.NotInstalled;

        return new ZapretStateSnapshot(
            IsInstalled: true,
            RootPath: rootPath,
            Version: version,
            Generation: 1,
            ExecutablePath: Path.Combine(rootPath, "bin", "winws.exe"),
            SelectedProfileFileName: profileFile,
            SelectedProfileName: Path.GetFileNameWithoutExtension(profileFile),
            RuntimeMode: mode,
            RunningProfileFileName: mode == ZapretRuntimeMode.Stopped ? null : profileFile,
            RunningProfileName: mode == ZapretRuntimeMode.Stopped ? null : Path.GetFileNameWithoutExtension(profileFile),
            RunningProcessCount: mode == ZapretRuntimeMode.Stopped ? 0 : 1,
            Service: service);
    }

    private static async Task<(int ExitCode, string StdErr)> RunPowerShellScriptAsync(string scriptPath, string extraArgs)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" {extraArgs}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        proc.Start();
        var stdErrTask = proc.StandardError.ReadToEndAsync();
        _ = proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return (proc.ExitCode, await stdErrTask);
    }

    private static string ResolveSystemSmallExecutable()
    {
        var hostname = Path.Combine(Environment.SystemDirectory, "hostname.exe");
        if (File.Exists(hostname)) return hostname;
        return Path.Combine(Environment.SystemDirectory, "whoami.exe");
    }

    private string Put(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private void CreateFakeZapretTree(string directory, string version, int generation, string[] profiles)
    {
        Directory.CreateDirectory(Path.Combine(directory, "bin"));
        Directory.CreateDirectory(Path.Combine(directory, "lists"));
        Directory.CreateDirectory(Path.Combine(directory, "utils"));

        var serviceBat = generation == 2
            ? $"@echo off\r\nset \"LOCAL_VERSION={version}\"\r\n:youtube_ws_status\r\n"
            : $"@echo off\r\nset \"LOCAL_VERSION={version}\"\r\n:validate_game_filter_range\r\n";
        File.WriteAllText(Path.Combine(directory, "service.bat"), serviceBat);

        var exeName = generation == 2 ? "winws2.exe" : "winws.exe";
        File.WriteAllBytes(Path.Combine(directory, "bin", exeName), CreateMinimalPe64Bytes());
        File.WriteAllBytes(Path.Combine(directory, "bin", "cygwin1.dll"), CreateMinimalPe64Bytes());
        File.WriteAllBytes(Path.Combine(directory, "bin", "WinDivert.dll"), CreateMinimalPe64Bytes());
        File.WriteAllBytes(Path.Combine(directory, "bin", "WinDivert64.sys"), CreateMinimalPe64Bytes());

        if (generation == 2)
        {
            Directory.CreateDirectory(Path.Combine(directory, "lua"));
            File.WriteAllText(Path.Combine(directory, "lua", "zapret-lib.lua"), "-- lib\n");
            File.WriteAllText(Path.Combine(directory, "lua", "zapret-antidpi.lua"), "-- antidpi\n");
        }

        File.WriteAllText(Path.Combine(directory, "lists", "list-general.txt"), "example.com\n");
        File.WriteAllText(Path.Combine(directory, "lists", "ipset-all.txt"), "192.0.2.0/24\n");
        File.WriteAllText(Path.Combine(directory, "utils", "targets.txt"), "youtube.com\n");

        foreach (var profile in profiles)
        {
            File.WriteAllText(Path.Combine(directory, profile), $"@echo off\r\nrem {profile} {version}\r\n");
        }
    }

    private static byte[] CreateMinimalPe64Bytes()
    {
        var bytes = new byte[256];
        bytes[0] = 0x4D;
        bytes[1] = 0x5A;
        bytes[0x3C] = 0x80;
        bytes[0x80] = 0x50;
        bytes[0x81] = 0x45;
        bytes[0x82] = 0x00;
        bytes[0x83] = 0x00;
        bytes[0x84] = 0x64;
        bytes[0x85] = 0x86;
        return bytes;
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }
}
