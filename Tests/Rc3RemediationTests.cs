using System.IO.Compression;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using ZapretManager.Desktop;
using ZapretManager.Models;
using ZapretManager.Services;
using Xunit;

namespace ZapretManager.Tests;

public sealed class Rc3RemediationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ZapretManager.Tests", "RC3-" + Guid.NewGuid().ToString("N"));
    private readonly string _appData;

    public Rc3RemediationTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _appData = Path.Combine(_root, "AppData");
        Directory.CreateDirectory(_appData);
    }

    // =========================================================================
    // 1. Flowseal Intermediate Crash Fault-Injection & Idempotency (Sections 4-5)
    // =========================================================================

    [Theory]
    [InlineData("AfterRotatePrevious_BeforeJournal", "1.10.4", "1.9.7", false)]
    [InlineData("AfterMoveActiveToBackup_BeforeJournal", "1.10.4", "1.9.7", false)]
    [InlineData("AfterInstallStaging_BeforeJournal", "2.0.0", "1.10.4", true)]
    [InlineData("AfterRuntimeRestore_BeforeJournal", "2.0.0", "1.10.4", true)]
    [InlineData("DuringFinalCleanup_BeforeTxDelete", "2.0.0", "1.10.4", true)]
    public async Task FlowsealUpdateCrashAtIntermediateStepRecoversCleanlyAndIdempotently(
        string faultPoint,
        string expectedActiveVersion,
        string expectedPreviousVersion,
        bool expectForward)
    {
        var activeRoot = Path.Combine(_root, "Fault-" + faultPoint + "-" + Guid.NewGuid().ToString("N")[..6], "Zapret");
        CreateFakeZapretTree(activeRoot, "1.10.4", 1, ["general.bat", "general (ALT).bat"]);

        var storageDir = new UpdateService(_appData).GetStorageDirectoryForRoot(activeRoot);
        var prevPath = Path.Combine(storageDir, "previous");
        CreateFakeZapretTree(prevPath, "1.9.7", 1, ["general.bat"]);

        var zipPath = CreateFakeZapretZip("2.0.0", 2, ["general.bat", "general (ALT).bat"]);
        var priorState = BuildPriorState(activeRoot, "1.10.4", ZapretRuntimeMode.Stopped, serviceRegistered: false, serviceRunning: false, profile: "general.bat");

        var faultyUpdater = new UpdateService(_appData)
        {
            FaultInjectionHook = step =>
            {
                if (string.Equals(step, faultPoint, StringComparison.Ordinal))
                {
                    throw new UpdateService.SimulatedCrashException(step);
                }
            }
        };

        await Assert.ThrowsAsync<UpdateService.SimulatedCrashException>(() =>
            faultyUpdater.ApplyLocalArchiveUpdateAsync(activeRoot, zipPath, "2.0.0", priorState));

        var txPath = faultyUpdater.GetTransactionFilePath(activeRoot);
        Assert.True(File.Exists(txPath), $"Expected transaction journal to remain on disk after simulated crash at {faultPoint}.");
        SimulateDeadOwner(txPath);

        // Recover with a fresh updater instance
        var recoveryUpdater = new UpdateService(_appData);
        var restoreCalls = new List<(string Version, ZapretRuntimeMode Mode, bool ServiceRunning)>();
        var first = await recoveryUpdater.RecoverIncompleteTransactionAsync(
            activeRoot,
            restoreRuntimeOverride: (install, state, _, _) =>
            {
                restoreCalls.Add((install.Version, state.RuntimeMode, state.Service.IsRunning));
                return Task.CompletedTask;
            });

        Assert.True(first.HadTransaction);
        Assert.True(first.Recovered, $"Expected clean recovery from {faultPoint}, got blocked={first.IsBlocked}, msg={first.Message}");
        Assert.False(first.IsBlocked);
        Assert.False(File.Exists(txPath));

        var loadedActive = new ZapretDiscoveryService().TryLoad(activeRoot);
        Assert.NotNull(loadedActive);
        Assert.Equal(expectedActiveVersion, loadedActive!.Version);

        var loadedPrev = new ZapretDiscoveryService().TryLoad(prevPath);
        Assert.NotNull(loadedPrev);
        Assert.Equal(expectedPreviousVersion, loadedPrev!.Version);

        // Idempotent second recovery call must be a complete no-op
        var second = await recoveryUpdater.RecoverIncompleteTransactionAsync(
            activeRoot,
            restoreRuntimeOverride: (install, state, _, _) =>
            {
                restoreCalls.Add((install.Version, state.RuntimeMode, state.Service.IsRunning));
                return Task.CompletedTask;
            });
        Assert.False(second.HadTransaction);
        Assert.False(second.IsBlocked);
        Assert.Empty(restoreCalls); // priorState was Stopped + no service -> never starts!
        _ = expectForward;
    }

    [Fact]
    public async Task FlowsealCrossVolumeIncompleteCopyCrashDoesNotTreatPartialBackupAsValidSource()
    {
        var activeRoot = Path.Combine(_root, "CrossVol-" + Guid.NewGuid().ToString("N")[..6], "Zapret");
        CreateFakeZapretTree(activeRoot, "1.10.4", 1, ["general.bat"]);
        var zipPath = CreateFakeZapretZip("2.0.0", 2, ["general.bat"]);
        var priorState = BuildPriorState(activeRoot, "1.10.4", ZapretRuntimeMode.Stopped, false, false, "general.bat");

        var faultyUpdater = new UpdateService(_appData)
        {
            ForceCrossVolumeCopyForTesting = true,
            FaultInjectionHook = step =>
            {
                if (step == "AfterCrossVolumeCopyActive_BeforeDeleteActive")
                {
                    throw new UpdateService.SimulatedCrashException(step);
                }
            }
        };

        await Assert.ThrowsAsync<UpdateService.SimulatedCrashException>(() =>
            faultyUpdater.ApplyLocalArchiveUpdateAsync(activeRoot, zipPath, "2.0.0", priorState));

        SimulateDeadOwner(faultyUpdater.GetTransactionFilePath(activeRoot));
        var recoveryUpdater = new UpdateService(_appData);
        var result = await recoveryUpdater.RecoverIncompleteTransactionAsync(activeRoot);

        Assert.True(result.HadTransaction);
        Assert.True(result.Recovered);
        Assert.False(result.IsBlocked);
        var loaded = new ZapretDiscoveryService().TryLoad(activeRoot);
        Assert.NotNull(loaded);
        Assert.Equal("1.10.4", loaded!.Version);
    }

    [Fact]
    public async Task FlowsealSameVersionReinstallDisambiguatesSourceAndTargetViaTransactionMarker()
    {
        var activeRoot = Path.Combine(_root, "SameVer-" + Guid.NewGuid().ToString("N")[..6], "Zapret");
        CreateFakeZapretTree(activeRoot, "2.0.0", 2, ["general.bat"]);
        File.AppendAllText(Path.Combine(activeRoot, "service.bat"), "rem source-build-marker\r\n");

        var zipPath = CreateFakeZapretZip("2.0.0", 2, ["general.bat"], extraFile: ("lists\\list-general.txt", "target-build-marker.example.com\n"));
        var priorState = BuildPriorState(activeRoot, "2.0.0", ZapretRuntimeMode.Stopped, false, false, "general.bat");

        var faultyUpdater = new UpdateService(_appData)
        {
            FaultInjectionHook = step =>
            {
                if (step == "AfterInstallStaging_BeforeJournal")
                {
                    throw new UpdateService.SimulatedCrashException(step);
                }
            }
        };

        await Assert.ThrowsAsync<UpdateService.SimulatedCrashException>(() =>
            faultyUpdater.ApplyLocalArchiveUpdateAsync(activeRoot, zipPath, "2.0.0", priorState, operationKind: "reinstall"));

        SimulateDeadOwner(faultyUpdater.GetTransactionFilePath(activeRoot));
        var recoveryUpdater = new UpdateService(_appData);
        var result = await recoveryUpdater.RecoverIncompleteTransactionAsync(activeRoot);

        Assert.True(result.HadTransaction);
        Assert.True(result.Recovered);
        Assert.False(result.IsBlocked);
        // Forward-completed reinstall: target build is active, original source build is in previous!
        Assert.Contains("target-build-marker.example.com", File.ReadAllText(Path.Combine(activeRoot, "lists", "list-general.txt")));
        var prevPath = Path.Combine(recoveryUpdater.GetStorageDirectoryForRoot(activeRoot), "previous");
        Assert.Contains("source-build-marker", File.ReadAllText(Path.Combine(prevPath, "service.bat")));
    }

    [Theory]
    [InlineData("AfterMoveActiveToBackup_BeforeJournal", "2.0.0", "1.10.4")]
    [InlineData("AfterInstallStaging_BeforeJournal", "1.10.4", "2.0.0")]
    [InlineData("AfterRuntimeRestore_BeforeJournal", "1.10.4", "2.0.0")]
    [InlineData("AfterSwapMovedToPrevious_BeforeCleanup", "1.10.4", "2.0.0")]
    [InlineData("DuringFinalCleanup_BeforeTxDelete", "1.10.4", "2.0.0")]
    public async Task FlowsealRollbackIntermediateCrashesRecoverReliably(
        string faultPoint,
        string expectedActiveVersion,
        string expectedPreviousVersion)
    {
        var activeRoot = Path.Combine(_root, "RollbackFault-" + faultPoint + "-" + Guid.NewGuid().ToString("N")[..6], "Zapret");
        CreateFakeZapretTree(activeRoot, "2.0.0", 2, ["general.bat"]);
        var storageDir = new UpdateService(_appData).GetStorageDirectoryForRoot(activeRoot);
        var prevPath = Path.Combine(storageDir, "previous");
        CreateFakeZapretTree(prevPath, "1.10.4", 1, ["general.bat"]);

        var priorState = BuildPriorState(activeRoot, "2.0.0", ZapretRuntimeMode.Stopped, false, false, "general.bat");
        var faultyUpdater = new UpdateService(_appData)
        {
            FaultInjectionHook = step =>
            {
                if (step == faultPoint)
                {
                    throw new UpdateService.SimulatedCrashException(step);
                }
            }
        };

        await Assert.ThrowsAsync<UpdateService.SimulatedCrashException>(() =>
            faultyUpdater.RestorePreviousVersionAsync(activeRoot, priorState, replacementProfileFileName: null));

        SimulateDeadOwner(faultyUpdater.GetTransactionFilePath(activeRoot));
        var recoveryUpdater = new UpdateService(_appData);
        var recovered = await recoveryUpdater.RecoverIncompleteTransactionAsync(activeRoot);
        Assert.True(recovered.HadTransaction);
        Assert.True(recovered.Recovered, $"Rollback crash recovery failed at {faultPoint}: {recovered.Message}");
        Assert.False(recovered.IsBlocked);

        var loadedActive = new ZapretDiscoveryService().TryLoad(activeRoot);
        Assert.NotNull(loadedActive);
        Assert.Equal(expectedActiveVersion, loadedActive!.Version);

        var loadedPrev = new ZapretDiscoveryService().TryLoad(prevPath);
        Assert.NotNull(loadedPrev);
        Assert.Equal(expectedPreviousVersion, loadedPrev!.Version);
    }

    [Theory]
    [InlineData(ZapretRuntimeMode.Service, true, true, true)]
    [InlineData(ZapretRuntimeMode.Stopped, true, false, true)]
    [InlineData(ZapretRuntimeMode.Manual, false, false, true)]
    [InlineData(ZapretRuntimeMode.Stopped, false, false, false)]
    public async Task FlowsealRecoveryPreservesExactRuntimeModeWhenActiveMissingAndBackupValid(
        ZapretRuntimeMode mode,
        bool serviceRegistered,
        bool serviceRunning,
        bool expectRestoreCall)
    {
        var activeRoot = Path.Combine(_root, "RuntimeMode-" + Guid.NewGuid().ToString("N")[..6], "Zapret");
        var updater = new UpdateService(_appData);
        var storageDir = updater.GetStorageDirectoryForRoot(activeRoot);
        var prevPath = Path.Combine(storageDir, "previous");
        CreateFakeZapretTree(prevPath, "1.10.4", 1, ["general.bat", "general (ALT2).bat"]);

        var txId = Guid.NewGuid().ToString("N");
        var priorState = BuildPriorState(activeRoot, "1.10.4", mode, serviceRegistered, serviceRunning, "general (ALT2).bat");
        var journal = new FlowsealTransactionJournal(
            TransactionId: txId,
            InstallationId: activeRoot + "|1.10.4",
            Operation: "update",
            Phase: FlowsealTransactionPhase.PreviousRotated,
            ActiveRootPath: activeRoot,
            StorageDirectoryPath: storageDir,
            SourceVersion: "1.10.4",
            TargetVersion: "2.0.0",
            PriorState: priorState,
            EffectiveReplacementProfile: "general.bat",
            StagingPath: Path.Combine(storageDir, "staging-missing"),
            SwapPath: null,
            PreviousBackupPath: prevPath,
            RetainedPreviousPath: null,
            HadPriorPreviousBackup: false,
            OwnerPid: 999998,
            OwnerStartTicks: 1,
            CreatedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-5),
            PendingStep: FlowsealTransactionStep.MovingActiveToBackup);

        AtomicFile.Write(updater.GetTransactionFilePath(activeRoot), JsonSerializer.SerializeToUtf8Bytes(journal));

        var restoreCalls = new List<(string Version, ZapretStateSnapshot State)>();
        var res = await updater.RecoverIncompleteTransactionAsync(
            activeRoot,
            restoreRuntimeOverride: (install, state, _, _) =>
            {
                restoreCalls.Add((install.Version, state));
                return Task.CompletedTask;
            });

        Assert.True(res.Recovered);
        Assert.False(res.IsBlocked);
        if (expectRestoreCall)
        {
            var call = Assert.Single(restoreCalls);
            Assert.Equal("1.10.4", call.Version);
            Assert.Equal(mode, call.State.RuntimeMode);
            Assert.Equal(serviceRegistered, call.State.Service.IsRegistered);
            Assert.Equal(serviceRunning, call.State.Service.IsRunning);
            Assert.Equal("general (ALT2).bat", call.State.SelectedProfileFileName);
            Assert.Equal(mode == ZapretRuntimeMode.Stopped ? null : "general (ALT2).bat", call.State.RunningProfileFileName);
        }
        else
        {
            Assert.Empty(restoreCalls);
        }

        // Second call is idempotent (no duplicate restore!)
        var res2 = await updater.RecoverIncompleteTransactionAsync(
            activeRoot,
            restoreRuntimeOverride: (install, state, _, _) =>
            {
                restoreCalls.Add((install.Version, state));
                return Task.CompletedTask;
            });
        Assert.False(res2.HadTransaction);
        Assert.Equal(expectRestoreCall ? 1 : 0, restoreCalls.Count);
    }

    [Fact]
    public async Task FlowsealRecoveryBlocksOnCorruptedJournalWithoutDeletingFiles()
    {
        var activeRoot = Path.Combine(_root, "CorruptTx-" + Guid.NewGuid().ToString("N")[..6], "Zapret");
        CreateFakeZapretTree(activeRoot, "1.10.4", 1, ["general.bat"]);
        var updater = new UpdateService(_appData);
        var txPath = updater.GetTransactionFilePath(activeRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(txPath)!);
        File.WriteAllText(txPath, "{ not-valid-json");

        var res = await updater.RecoverIncompleteTransactionAsync(activeRoot);
        Assert.True(res.HadTransaction);
        Assert.False(res.Recovered);
        Assert.True(res.IsBlocked);
        Assert.True(File.Exists(txPath));
        Assert.True(Directory.Exists(activeRoot));
    }

    [Fact]
    public async Task FlowsealSyncRecoveryDoesNotDeadlockOnSingleThreadedSynchronizationContext()
    {
        var activeRoot = Path.Combine(_root, "UiThreadSync-" + Guid.NewGuid().ToString("N")[..6], "Zapret");
        var updater = new UpdateService(_appData);
        var storageDir = updater.GetStorageDirectoryForRoot(activeRoot);
        var prevPath = Path.Combine(storageDir, "previous");
        CreateFakeZapretTree(prevPath, "1.10.4", 1, ["general.bat"]);

        var priorState = BuildPriorState(activeRoot, "1.10.4", ZapretRuntimeMode.Service, serviceRegistered: true, serviceRunning: true, profile: "general.bat");
        var journal = new FlowsealTransactionJournal(
            TransactionId: Guid.NewGuid().ToString("N"),
            InstallationId: activeRoot + "|1.10.4",
            Operation: "update",
            Phase: FlowsealTransactionPhase.PreviousRotated,
            ActiveRootPath: activeRoot,
            StorageDirectoryPath: storageDir,
            SourceVersion: "1.10.4",
            TargetVersion: "2.0.0",
            PriorState: priorState,
            EffectiveReplacementProfile: "general.bat",
            StagingPath: Path.Combine(storageDir, "staging-missing"),
            SwapPath: null,
            PreviousBackupPath: prevPath,
            RetainedPreviousPath: null,
            HadPriorPreviousBackup: false,
            OwnerPid: 999998,
            OwnerStartTicks: 1,
            CreatedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
            UpdatedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
            PendingStep: FlowsealTransactionStep.MovingActiveToBackup);

        var txPath = updater.GetTransactionFilePath(activeRoot);
        AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(journal, DesktopSession.Json));

        // Simulate WPF DispatcherSynchronizationContext: Post queues work to a thread that is blocked inside RecoverIncompleteTransaction.
        var task = Task.Run(() =>
        {
            var previousContext = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new NeverPumpingSynchronizationContext());
                return updater.RecoverIncompleteTransaction(
                    activeRoot,
                    restoreRuntimeOverride: async (_, _, _, ct) => await Task.Delay(40, ct));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }
        });

        var result = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Recovered);
        Assert.False(result.IsBlocked);
        Assert.False(File.Exists(txPath));
    }

    private sealed class NeverPumpingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Intentionally never pumps — mirrors a blocked WPF UI thread waiting on GetAwaiter().GetResult().
        }
    }

    // =========================================================================
    // 2. Persistent Update State, Windows Boot Check & Backoff (Sections 10-12)
    // =========================================================================

    [Fact]
    public void UpdateStateCacheDetectsWindowsBootChangesAndBoundedRetryBackoff()
    {
        var now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        var boot1 = new WindowsBootSession(BootId: 100, TickCount64: 60_000);
        var boot2 = new WindowsBootSession(BootId: 101, TickCount64: 15_000);

        // Fresh empty cache triggers immediate check when autoCheckEnabled
        var cache = new UpdateStateCacheData();
        Assert.True(UpdateStateCacheService.ShouldRunAutomaticCheck(cache, true, "6h", boot1, now));
        Assert.False(UpdateStateCacheService.ShouldRunAutomaticCheck(cache, false, "6h", boot1, now));

        // After success in boot1, no immediate re-check within interval
        cache = UpdateStateCacheService.RecordAutoCheckOutcome(cache, boot1, now, hadAnyError: false, hadAnySuccess: true);
        Assert.False(UpdateStateCacheService.ShouldRunAutomaticCheck(cache, true, "6h", boot1, now.AddMinutes(5)));
        // After Windows reboot (boot2), MUST trigger even if only 5 minutes elapsed!
        Assert.True(UpdateStateCacheService.ShouldRunAutomaticCheck(cache, true, "6h", boot2, now.AddMinutes(5)));
        // Same boot after interval expires -> triggers
        Assert.True(UpdateStateCacheService.ShouldRunAutomaticCheck(cache, true, "6h", boot1, now.AddHours(6).AddSeconds(1)));

        // Bounded retry backoff: 20s -> 60s -> 180s -> stop retrying until normal interval
        var fail1 = UpdateStateCacheService.RecordAutoCheckOutcome(cache, boot2, now, hadAnyError: true, hadAnySuccess: false);
        Assert.Equal(1, fail1.ConsecutiveAutoFailures);
        Assert.False(UpdateStateCacheService.ShouldRunAutomaticCheck(fail1, true, "6h", boot2, now.AddSeconds(10)));
        Assert.True(UpdateStateCacheService.ShouldRunAutomaticCheck(fail1, true, "6h", boot2, now.AddSeconds(21)));

        var fail2 = UpdateStateCacheService.RecordAutoCheckOutcome(fail1, boot2, now.AddSeconds(21), hadAnyError: true, hadAnySuccess: false);
        Assert.Equal(2, fail2.ConsecutiveAutoFailures);
        Assert.False(UpdateStateCacheService.ShouldRunAutomaticCheck(fail2, true, "6h", boot2, now.AddSeconds(50)));
        Assert.True(UpdateStateCacheService.ShouldRunAutomaticCheck(fail2, true, "6h", boot2, now.AddSeconds(82)));

        var fail3 = UpdateStateCacheService.RecordAutoCheckOutcome(fail2, boot2, now.AddSeconds(82), hadAnyError: true, hadAnySuccess: false);
        Assert.Equal(3, fail3.ConsecutiveAutoFailures);
        Assert.False(UpdateStateCacheService.ShouldRunAutomaticCheck(fail3, true, "6h", boot2, now.AddSeconds(200)));
        Assert.True(UpdateStateCacheService.ShouldRunAutomaticCheck(fail3, true, "6h", boot2, now.AddSeconds(263)));

        var fail4 = UpdateStateCacheService.RecordAutoCheckOutcome(fail3, boot2, now.AddSeconds(263), hadAnyError: true, hadAnySuccess: false);
        Assert.Null(fail4.NextRetryAfterUtc);
        Assert.False(UpdateStateCacheService.ShouldRunAutomaticCheck(fail4, true, "6h", boot2, now.AddMinutes(30)));
        Assert.True(UpdateStateCacheService.ShouldRunAutomaticCheck(fail4, true, "6h", boot2, now.AddHours(7)));
    }

    [Fact]
    public void UpdateStateCachePersistsAcrossDesktopSessionRestartsAndPreservesIncompatibleStatus()
    {
        var settingsDir = Path.Combine(_root, "UpdateCacheSession");
        Directory.CreateDirectory(settingsDir);
        var activeRoot = Path.Combine(_root, "InstalledZapret");
        CreateFakeZapretTree(activeRoot, "1.10.4", 1, ["general.bat"]);

        var settingsService = new AppSettingsService(settingsDir);
        settingsService.Save(new AppSettings
        {
            LastInstallationPath = activeRoot,
            ZapretUpdateChannel = "stable"
        });

        var cacheService = new UpdateStateCacheService(settingsDir);
        var now = DateTimeOffset.UtcNow;
        cacheService.Save(new UpdateStateCacheData(
            LastAutoCheckBootId: 50,
            LastAutoCheckAttemptUtc: now,
            LastAutoCheckSuccessUtc: now,
            ZapretStable: new ComponentUpdateCacheEntry(
                AvailableVersion: "2.0.0",
                CandidateCompatible: true,
                Channel: "stable",
                LastAttemptUtc: now,
                LastSuccessUtc: now,
                ZapretRelease: new CachedZapretRelease("2.0.0", "2.0.0", now, false, "zapret-discord-youtube-2.0.0.zip", "https://example.invalid/z.zip", null, 2)),
            Manager: new ComponentUpdateCacheEntry(
                AvailableVersion: "2.1.0",
                CandidateCompatible: false,
                IncompatibilityReason: "Не найден подходящий Windows EXE asset.",
                LastAttemptUtc: now,
                LastSuccessUtc: now)));

        // Reopen brand new DesktopSession -> cached updates must appear immediately!
        var session = new DesktopSession(new AppSettingsService(settingsDir), isolated: false);
        session.Initialize();
        var json = JsonSerializer.Serialize(session.Snapshot(), DesktopSession.Json);
        using var doc = JsonDocument.Parse(json);

        var zapret = doc.RootElement.GetProperty("components").GetProperty("zapret");
        Assert.True(zapret.GetProperty("updateAvailable").GetBoolean());
        Assert.Equal("update-available", zapret.GetProperty("comparisonStatus").GetString());
        Assert.Equal("2.0.0", zapret.GetProperty("available").GetProperty("version").GetString());

        var manager = doc.RootElement.GetProperty("components").GetProperty("manager");
        Assert.False(manager.GetProperty("updateAvailable").GetBoolean());
        Assert.Equal("incompatible", manager.GetProperty("comparisonStatus").GetString());

        // Incompatible comparison directly
        var inc = DesktopSession.EvaluateComponentComparison(true, "2.0.0-rc.3", "2.1.0", false, null, "Нет x64 asset");
        Assert.False(inc.UpdateAvailable);
        Assert.Equal("incompatible", inc.Status);
        Assert.Equal("Нет x64 asset", inc.Error);
    }

    // =========================================================================
    // 3. Partial Autosave & Sequential Settings Patches (Sections 13-16)
    // =========================================================================

    [Fact]
    public async Task SaveGeneralPartialPatchesDoNotOverwriteUnrelatedFields()
    {
        var settingsDir = Path.Combine(_root, "AutosaveGeneral");
        Directory.CreateDirectory(settingsDir);
        var session = new DesktopSession(new AppSettingsService(settingsDir), isolated: true);
        session.Initialize();

        // Patch 1: theme only
        using (var p1 = JsonDocument.Parse("""{"theme":"light"}"""))
        {
            await session.ExecuteAsync("saveGeneral", p1.RootElement, CancellationToken.None);
        }

        // Patch 2: interval only (must NOT reset theme back to dark!)
        using (var p2 = JsonDocument.Parse("""{"interval":"12h"}"""))
        {
            await session.ExecuteAsync("saveGeneral", p2.RootElement, CancellationToken.None);
        }

        // Patch 3: autoCheck only
        using (var p3 = JsonDocument.Parse("""{"updates":false}"""))
        {
            await session.ExecuteAsync("saveGeneral", p3.RootElement, CancellationToken.None);
        }

        var reloaded = new AppSettingsService(settingsDir).Load();
        Assert.Equal("light", reloaded.ApplicationThemeMode);
        Assert.Equal("12h", reloaded.UpdateCheckIntervalValue);
        Assert.False(reloaded.AutoCheckUpdatesEnabled);
    }

    [Fact]
    public async Task SaveTelegramRejectsInvalidValuesWithoutOverwritingValidConfig()
    {
        var settingsDir = Path.Combine(_root, "AutosaveTelegram");
        var fakeTgDir = Path.Combine(_root, "FakeTg");
        var portableDataDir = Path.Combine(fakeTgDir, "TgWsProxy_data");
        Directory.CreateDirectory(settingsDir);
        Directory.CreateDirectory(portableDataDir);

        var fakeExe = Path.Combine(fakeTgDir, "TgWsProxy_windows_64bit.exe");
        File.WriteAllBytes(fakeExe, CreateMinimalPe64Bytes());
        var configPath = Path.Combine(portableDataDir, "config.json");
        var initialConfig = """{"host":"127.0.0.1","port":1080,"secret":"0123456789abcdef0123456789abcdef"}""";
        File.WriteAllText(configPath, initialConfig);

        var settingsService = new AppSettingsService(settingsDir);
        settingsService.Save(new AppSettings
        {
            LastTgWsProxyExecutablePath = fakeExe,
            TgWsProxyAutoCheckUpdatesEnabled = false
        });
        var session = new DesktopSession(new AppSettingsService(settingsDir), isolated: false);
        session.Initialize();

        using var badPayload = JsonDocument.Parse("""
        {
          "host": "127.0.0.1",
          "port": "99999",
          "secret": "not-hex",
          "datacenters": "",
          "autostart": false,
          "cloudflare": false,
          "domainsEnabled": false,
          "domains": "",
          "workerEnabled": false,
          "worker": "",
          "http2": false,
          "noSecure": false,
          "verbose": false,
          "buffer": "128",
          "pool": "4",
          "logSize": "10",
          "forceTestDc": false,
          "checkUpdates": true
        }
        """);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            session.ExecuteAsync("saveTelegram", badPayload.RootElement, CancellationToken.None));
        // Valid portable config.json must remain untouched!
        Assert.Equal(initialConfig, File.ReadAllText(configPath));
    }

    // =========================================================================
    // 4. Diagnostics Non-False-Positive Outcomes (Section 17)
    // =========================================================================

    [Fact]
    public void DiagnosticsNeverReportsFalseGreenWhenServiceEnumerationFailsOrIsDenied()
    {
        var denied = new ServiceEnumerationResult(EnumerationOutcome.AccessDenied, [], 0, "Access denied");
        var failed = new ServiceEnumerationResult(EnumerationOutcome.Failed, [], 0, "SCM timeout");
        var partial = new ServiceEnumerationResult(EnumerationOutcome.Partial, [new ServiceEntry("zapret", "zapret")], 1, "Partial read");

        Assert.Equal(DiagnosticsSeverity.Warning, DiagnosticsService.EvaluateKillerServices(denied).Severity);
        Assert.Equal(DiagnosticsSeverity.Warning, DiagnosticsService.EvaluateKillerServices(failed).Severity);
        Assert.Equal(DiagnosticsSeverity.Warning, DiagnosticsService.EvaluateIntelConnectivity(denied).Severity);
        Assert.Equal(DiagnosticsSeverity.Warning, DiagnosticsService.EvaluateCheckPoint(failed).Severity);
        Assert.Equal(DiagnosticsSeverity.Warning, DiagnosticsService.EvaluateSmartByte(partial).Severity);

        var conflictingDenied = DiagnosticsService.EvaluateConflictingServices(
            [("GoodbyeDPI", new WindowsServiceQueryResult(WindowsServiceQueryState.AccessDenied, null, "Access denied"))]);
        Assert.Equal(DiagnosticsSeverity.Warning, conflictingDenied.Item.Severity);
        Assert.Empty(conflictingDenied.Services);

        var staleFailed = DiagnosticsService.EvaluateStaleWinDivert(
            winwsRunning: false,
            processError: null,
            windivertQuery: new WindowsServiceQueryResult(WindowsServiceQueryState.AccessDenied, null, "Access denied"),
            removable: false);
        Assert.Equal(DiagnosticsSeverity.Warning, staleFailed.Item.Severity);
        Assert.False(staleFailed.HasStaleWinDivert);

        var vpnFailed = DiagnosticsService.EvaluateVpn(
            new NetworkAdapterEnumerationResult(EnumerationOutcome.Failed, [], [], "NIC query error"),
            failed);
        Assert.Equal(DiagnosticsSeverity.Warning, vpnFailed.Severity);

        var tcpFailed = DiagnosticsService.EvaluateTcpTimestamps("", exitCode: 5);
        Assert.Equal(DiagnosticsSeverity.Warning, tcpFailed.Item.Severity);
        Assert.False(tcpFailed.NeedsFix);
    }

    // =========================================================================
    // 5. Large-File Chunked List Editor & ListValidator (Sections 18-24)
    // =========================================================================

    [Fact]
    public void ListValidatorValidatesLineNumbersRejectsBareIntegersAndPreservesSentinels()
    {
        // Reject bare integer in IPSet (IPAddress.TryParse would normally accept "12345"!)
        Assert.False(ListValidator.IsStrictIpAddress("12345", out _));
        Assert.True(ListValidator.IsStrictIpAddress("1.1.1.1", out _));
        Assert.True(ListValidator.IsStrictIpAddress("2606:4700:4700::1111", out _));

        var badIpSet = ListValidator.Validate("ipset", "# header\n1.1.1.1/32\n12345\n");
        Assert.False(badIpSet.IsValid);
        Assert.Equal(3, badIpSet.ErrorLine);

        var badCidr = ListValidator.Validate("ipset", "10.0.0.1/33\n");
        Assert.False(badCidr.IsValid);
        Assert.Equal(1, badCidr.ErrorLine);

        // Empty include/exclude preserves comments and appends Flowseal sentinel so winws doesn't break
        var emptyDomains = ListValidator.Validate("include", "# user domains\n", "\n");
        Assert.True(emptyDomains.IsValid);
        Assert.Contains("# user domains", emptyDomains.NormalizedTextToWrite);
        Assert.Contains(ListValidator.DummyDomainSentinel, emptyDomains.NormalizedTextToWrite);

        // Empty subnets appends dummy subnet sentinel
        var emptySubnets = ListValidator.Validate("subnets", "", "\r\n");
        Assert.True(emptySubnets.IsValid);
        Assert.Contains(ListValidator.DummySubnetSentinel, emptySubnets.NormalizedTextToWrite);

        // Targets duplicate key detection with line number
        var dupTargets = ListValidator.Validate("targets", "Discord = \"https://discord.com\"\nDiscord = \"PING:1.1.1.1\"\n");
        Assert.False(dupTargets.IsValid);
        Assert.Equal(2, dupTargets.ErrorLine);

        // Valid hosts preserving comments
        var hosts = ListValidator.Validate("hosts", "# comment\n127.0.0.1 example.com\n::1 localhost\n");
        Assert.True(hosts.IsValid);
        Assert.Contains("# comment", hosts.NormalizedTextToWrite);
    }

    [Fact]
    public async Task ChunkedListEditorHandles540KiBAnd1500KiBFilesConflictDetectionAnd8MiBLimit()
    {
        var settingsDir = Path.Combine(_root, "ListEditorSession");
        Directory.CreateDirectory(settingsDir);
        var activeRoot = Path.Combine(_root, "ListZapret");
        CreateFakeZapretTree(activeRoot, "1.10.4", 1, ["general.bat"]);

        // Create a > 540 KiB (~35,000 lines) IPSet file matching real user load
        var ipsetPath = Path.Combine(activeRoot, "lists", "ipset-all.txt");
        var sb = new StringBuilder(600_000);
        for (var i = 0; i < 35_000; i++)
        {
            sb.Append($"198.51.{(i / 250) % 255}.{i % 250}/32\n");
        }
        var original540 = sb.ToString();
        Assert.True(Encoding.UTF8.GetByteCount(original540) > 540 * 1024);
        File.WriteAllText(ipsetPath, original540, new UTF8Encoding(false));

        var settingsService = new AppSettingsService(settingsDir);
        settingsService.Save(new AppSettings { LastInstallationPath = activeRoot });

        var session = new DesktopSession(new AppSettingsService(settingsDir), isolated: false);
        session.Initialize();

        // 1. Open and read all chunks (> 540 KiB -> multiple 128 KiB chunks!)
        var openJson = JsonSerializer.Serialize(session.OpenEditableList("ipset"), DesktopSession.Json);
        using var openDoc = JsonDocument.Parse(openJson);
        Assert.False(openDoc.RootElement.GetProperty("tooLarge").GetBoolean());
        var revision = openDoc.RootElement.GetProperty("revision").GetString()!;
        var totalChars = openDoc.RootElement.GetProperty("totalChars").GetInt32();
        var reconstructed = new StringBuilder(totalChars);
        reconstructed.Append(openDoc.RootElement.GetProperty("chunk").GetString());
        var nextOffset = openDoc.RootElement.TryGetProperty("nextOffset", out var firstNext) && firstNext.ValueKind == JsonValueKind.Number
            ? firstNext.GetInt32()
            : totalChars;
        var chunkReads = 1;

        while (nextOffset < totalChars)
        {
            var chunkJson = JsonSerializer.Serialize(
                session.ReadEditableListChunk(new DesktopSession.ListChunkReadRequest("ipset", revision, nextOffset)),
                DesktopSession.Json);
            using var chunkDoc = JsonDocument.Parse(chunkJson);
            reconstructed.Append(chunkDoc.RootElement.GetProperty("chunk").GetString());
            nextOffset = chunkDoc.RootElement.TryGetProperty("nextOffset", out var nextEl) && nextEl.ValueKind == JsonValueKind.Number
                ? nextEl.GetInt32()
                : totalChars;
            chunkReads++;
        }

        Assert.True(chunkReads >= 4, $"Expected multiple chunks for >540 KiB file, got {chunkReads}");
        Assert.Equal(original540, reconstructed.ToString());

        // 2. Chunked save of a 1.5 MiB (~95,000 lines) IPSet file
        var bigSb = new StringBuilder(1_600_000);
        for (var i = 0; i < 95_000; i++)
        {
            bigSb.Append($"203.0.{(i / 250) % 255}.{i % 250}/32\n");
        }
        var payload1500 = bigSb.ToString();
        Assert.True(Encoding.UTF8.GetByteCount(payload1500) > 1_500_000);

        var beginJson = JsonSerializer.Serialize(
            session.BeginChunkedSaveList(new DesktopSession.ListSaveBeginRequest("ipset", revision, payload1500.Length)),
            DesktopSession.Json);
        using var beginDoc = JsonDocument.Parse(beginJson);
        var token = beginDoc.RootElement.GetProperty("token").GetString()!;

        for (var offset = 0; offset < payload1500.Length; offset += DesktopSession.ListChunkChars)
        {
            var len = Math.Min(DesktopSession.ListChunkChars, payload1500.Length - offset);
            session.AppendChunkedSaveList(new DesktopSession.ListSaveAppendRequest(token, payload1500.Substring(offset, len)));
        }

        var commitJson = JsonSerializer.Serialize(
            session.CommitChunkedSaveList(new DesktopSession.ListSaveCommitRequest(token)),
            DesktopSession.Json);
        using var commitDoc = JsonDocument.Parse(commitJson);
        var newRevision = commitDoc.RootElement.GetProperty("revision").GetString()!;
        Assert.NotEqual(revision, newRevision);
        Assert.Equal(payload1500, File.ReadAllText(ipsetPath, Encoding.UTF8));

        // 3. External modification detection (simulating Notepad edit)
        File.AppendAllText(ipsetPath, "1.1.1.1/32\n", new UTF8Encoding(false));
        var statusJson = JsonSerializer.Serialize(
            session.CheckEditableListStatus(new DesktopSession.ListStatusRequest("ipset", newRevision)),
            DesktopSession.Json);
        using var statusDoc = JsonDocument.Parse(statusJson);
        Assert.True(statusDoc.RootElement.GetProperty("externalChanged").GetBoolean());

        // Attempting to commit with stale revision MUST fail with conflict!
        var conflictBeginJson = JsonSerializer.Serialize(
            session.BeginChunkedSaveList(new DesktopSession.ListSaveBeginRequest("ipset", newRevision, 12)),
            DesktopSession.Json);
        using var conflictBeginDoc = JsonDocument.Parse(conflictBeginJson);
        var conflictToken = conflictBeginDoc.RootElement.GetProperty("token").GetString()!;
        session.AppendChunkedSaveList(new DesktopSession.ListSaveAppendRequest(conflictToken, "8.8.8.8/32\n"));
        Assert.Throws<InvalidOperationException>(() =>
            session.CommitChunkedSaveList(new DesktopSession.ListSaveCommitRequest(conflictToken)));

        // 4. Active IPSet probe transaction blocks opening and saving IPSet
        var installed = new ZapretDiscoveryService().TryLoad(activeRoot)!;
        using (var ipSetTx = TcpProbeIpSetScope.Begin(installed))
        {
            Assert.NotNull(ipSetTx);
            Assert.Throws<InvalidOperationException>(() => session.OpenEditableList("ipset"));
            var lockBeginJson = JsonSerializer.Serialize(
                session.BeginChunkedSaveList(new DesktopSession.ListSaveBeginRequest("ipset", "", 11)),
                DesktopSession.Json);
            using var lockBeginDoc = JsonDocument.Parse(lockBeginJson);
            var lockToken = lockBeginDoc.RootElement.GetProperty("token").GetString()!;
            session.AppendChunkedSaveList(new DesktopSession.ListSaveAppendRequest(lockToken, "8.8.8.8/32\n"));
            Assert.Throws<InvalidOperationException>(() =>
                session.CommitChunkedSaveList(new DesktopSession.ListSaveCommitRequest(lockToken)));
        }

        // 5. > 8 MiB file returns tooLarge=true without crashing or loading content into RAM
        using (var fs = File.Create(ipsetPath))
        {
            fs.SetLength(DesktopSession.MaxInlineEditorBytes + 1024);
        }
        var tooLargeJson = JsonSerializer.Serialize(session.OpenEditableList("ipset"), DesktopSession.Json);
        using var tooLargeDoc = JsonDocument.Parse(tooLargeJson);
        Assert.True(tooLargeDoc.RootElement.GetProperty("tooLarge").GetBoolean());
        await Task.CompletedTask;
    }

    // =========================================================================
    // 6. Streaming IpSetService Mode Read (Section 25 Memory Fix)
    // =========================================================================

    [Fact]
    public void IpSetServiceGetModeValueReadsStreamingWithoutLoadingWholeFile()
    {
        var dir = Path.Combine(_root, "IpSetStream");
        CreateFakeZapretTree(dir, "1.10.4", 1, ["general.bat"]);
        var install = new ZapretDiscoveryService().TryLoad(dir)!;
        var ipsetPath = Path.Combine(dir, "lists", "ipset-all.txt");

        File.WriteAllText(ipsetPath, "203.0.113.113/32\n");
        var svc = new IpSetService();
        Assert.Equal("none", svc.GetModeValue(install));

        File.WriteAllText(ipsetPath, "   \n\n");
        Assert.Equal("any", svc.GetModeValue(install));

        File.WriteAllText(ipsetPath, "1.1.1.1/32\n8.8.8.8/32\n");
        Assert.Equal("loaded", svc.GetModeValue(install));
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void SimulateDeadOwner(string txPath)
    {
        var journal = JsonSerializer.Deserialize<FlowsealTransactionJournal>(File.ReadAllBytes(txPath), DesktopSession.Json)!;
        var dead = journal with { OwnerPid = 999999, OwnerStartTicks = 1 };
        AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(dead, DesktopSession.Json));
    }

    private static ZapretStateSnapshot BuildPriorState(
        string activeRoot,
        string version,
        ZapretRuntimeMode mode,
        bool serviceRegistered,
        bool serviceRunning,
        string profile)
    {
        var service = serviceRegistered
            ? new ServiceRegistrationSnapshot(
                IsRegistered: true,
                IsRunning: serviceRunning,
                IsStopped: !serviceRunning,
                BelongsToInstallation: true,
                UsesManagerServiceHost: true,
                IsForeignService: false,
                ImagePath: $"\"C:\\ZM\\ZapretManager.exe\" --service-host \"{activeRoot}\" \"{profile}\"",
                ExecutablePath: @"C:\ZM\ZapretManager.exe",
                InstallationRootPath: activeRoot,
                ProfileToken: profile,
                ProfileName: Path.GetFileNameWithoutExtension(profile),
                StartType: 2,
                DelayedAutoStart: true,
                FailureActions: null,
                FailureActionsOnNonCrashFailures: null,
                Description: "Zapret")
            : ServiceRegistrationSnapshot.NotInstalled;

        var gen = version.StartsWith("2.", StringComparison.Ordinal) ? 2 : 1;
        return new ZapretStateSnapshot(
            IsInstalled: true,
            RootPath: activeRoot,
            Version: version,
            Generation: gen,
            ExecutablePath: Path.Combine(activeRoot, "bin", gen >= 2 ? "winws2.exe" : "winws.exe"),
            SelectedProfileFileName: profile,
            SelectedProfileName: Path.GetFileNameWithoutExtension(profile),
            RuntimeMode: mode,
            RunningProfileFileName: mode == ZapretRuntimeMode.Stopped ? null : profile,
            RunningProfileName: mode == ZapretRuntimeMode.Stopped ? null : Path.GetFileNameWithoutExtension(profile),
            RunningProcessCount: mode == ZapretRuntimeMode.Stopped ? 0 : 1,
            Service: service);
    }

    private static void CreateFakeZapretTree(string root, string version, int generation, string[] profiles, (string Name, string Content)? extraFile = null)
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        Directory.CreateDirectory(Path.Combine(root, "lists"));
        Directory.CreateDirectory(Path.Combine(root, "utils"));

        var serviceBat = generation == 2
            ? $"@echo off\r\nset \"LOCAL_VERSION={version}\"\r\n:youtube_ws_status\r\n"
            : $"@echo off\r\nset \"LOCAL_VERSION={version}\"\r\n:validate_game_filter_range\r\n";
        File.WriteAllText(Path.Combine(root, "service.bat"), serviceBat);
        var exeName = generation >= 2 ? "winws2.exe" : "winws.exe";
        var pe64 = CreateMinimalPe64Bytes();
        File.WriteAllBytes(Path.Combine(root, "bin", exeName), pe64);
        File.WriteAllBytes(Path.Combine(root, "bin", "cygwin1.dll"), pe64);
        File.WriteAllBytes(Path.Combine(root, "bin", "WinDivert.dll"), pe64);
        File.WriteAllBytes(Path.Combine(root, "bin", "WinDivert64.sys"), pe64);
        if (generation >= 2)
        {
            Directory.CreateDirectory(Path.Combine(root, "lua"));
            File.WriteAllText(Path.Combine(root, "lua", "zapret-lib.lua"), "-- lib\n");
            File.WriteAllText(Path.Combine(root, "lua", "zapret-antidpi.lua"), "-- antidpi\n");
        }
        File.WriteAllText(Path.Combine(root, "lists", "list-general.txt"), "example.com\n");
        File.WriteAllText(Path.Combine(root, "lists", "list-general-user.txt"), "domain.example.abc\n");
        File.WriteAllText(Path.Combine(root, "lists", "list-exclude-user.txt"), "domain.example.abc\n");
        File.WriteAllText(Path.Combine(root, "lists", "ipset-all.txt"), "1.1.1.1/32\n");
        File.WriteAllText(Path.Combine(root, "lists", "ipset-exclude-user.txt"), "203.0.113.113/32\n");
        File.WriteAllText(Path.Combine(root, "utils", "targets.txt"), "Cloudflare = \"https://1.1.1.1\"\n");

        foreach (var profile in profiles)
        {
            File.WriteAllText(Path.Combine(root, profile), $"@echo off\r\nstart \"zapret: {Path.GetFileNameWithoutExtension(profile)}\" /min \"%BIN%{exeName}\" --wf-tcp=443\r\n");
        }

        if (extraFile is { } ef)
        {
            File.WriteAllText(Path.Combine(root, ef.Name), ef.Content);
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

    private string CreateFakeZapretZip(string version, int generation, string[] profiles, (string Name, string Content)? extraFile = null)
    {
        var staging = Path.Combine(_root, "ZipSrc-" + Guid.NewGuid().ToString("N")[..6]);
        CreateFakeZapretTree(staging, version, generation, profiles, extraFile);
        var zipPath = Path.Combine(_root, $"zapret-{version}-{Guid.NewGuid():N}.zip");
        ZipFile.CreateFromDirectory(staging, zipPath);
        Directory.Delete(staging, recursive: true);
        return zipPath;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }
}
