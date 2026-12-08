using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ZapretManager.Desktop;
using ZapretManager.Models;
using ZapretManager.Services;
using Xunit;

namespace ZapretManager.Tests;

public sealed class UpdaterAndParityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ZapretManager.Tests", "UAP-" + Guid.NewGuid().ToString("N"));
    private readonly string _appData;

    public UpdaterAndParityTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _appData = Path.Combine(_root, "AppData");
        Directory.CreateDirectory(_appData);
    }

    // =========================================================================
    // 1. Manager Updater & Official v1.1.0 Compatibility
    // =========================================================================

    [Theory]
    [InlineData("2.0.0-rc.1", "1.1.0", true)]
    [InlineData("2.0.0", "2.0.0-rc.1", true)]
    [InlineData("2.0.0-rc.2", "2.0.0-rc.1", true)]
    [InlineData("1.1.0", "2.0.0-rc.1", false)]
    [InlineData("2.0.0-rc.1", "2.0.0-rc.1", false)]
    [InlineData("v2.0.0", "2.0.0", false)]
    public void ManagerVersionComparisonHandlesPrereleasesAndStable(string candidate, string current, bool expectedNewer)
    {
        Assert.Equal(expectedNewer, ManagerUpdateService.IsNewerManagerVersion(candidate, current));
    }

    [Fact]
    public async Task ManagerUpdateInfoParsesApiDigestEnforcesOfficialUrlAndFallsBackOn403()
    {
        const string apiJson = """
            {
              "tag_name": "v2.0.0",
              "html_url": "https://github.com/Valturere/zapretmanager-desktop/releases/tag/v2.0.0",
              "assets": [
                {
                  "name": "ZapretManager.exe",
                  "digest": "sha256:abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789",
                  "browser_download_url": "https://github.com/Valturere/zapretmanager-desktop/releases/download/v2.0.0/ZapretManager.exe"
                }
              ]
            }
            """;

        using var apiClient = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(apiJson, Encoding.UTF8, "application/json")
        }));
        var apiService = new ManagerUpdateService(apiClient, _appData);
        var info = await apiService.GetUpdateInfoAsync("1.1.0");
        Assert.True(info.IsUpdateAvailable);
        Assert.Equal("2.0.0", info.LatestVersion);
        Assert.Equal("sha256:abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", info.DownloadDigest);
        Assert.Equal("ZapretManager.exe", info.AssetFileName);

        // Rejects third-party asset host even if name matches.
        const string rogueApiJson = """
            {
              "tag_name": "v2.0.0",
              "assets": [
                {
                  "name": "ZapretManager.exe",
                  "browser_download_url": "https://evil.example/Valturere/zapretmanager-desktop/releases/download/v2.0.0/ZapretManager.exe"
                }
              ]
            }
            """;
        using var rogueClient = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(rogueApiJson, Encoding.UTF8, "application/json")
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ManagerUpdateService(rogueClient, _appData).GetUpdateInfoAsync("1.1.0"));

        // Falls back to HTML when API returns 403 rate-limit.
        using var fallbackClient = new HttpClient(new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("api.github.com"))
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (url.EndsWith("/releases/latest"))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK);
                resp.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://github.com/Valturere/zapretmanager-desktop/releases/tag/v2.0.0");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""<a href="/Valturere/zapretmanager-desktop/releases/download/v2.0.0/ZapretManager.exe">ZapretManager.exe</a>""")
            };
        }));
        var fallbackInfo = await new ManagerUpdateService(fallbackClient, _appData).GetUpdateInfoAsync("1.1.0");
        Assert.True(fallbackInfo.IsUpdateAvailable);
        Assert.Equal("2.0.0", fallbackInfo.LatestVersion);
        Assert.EndsWith("/v2.0.0/ZapretManager.exe", fallbackInfo.DownloadUrl);
    }

    [Fact]
    public async Task PortableExecutableValidatorChecksPeHeaderAndSha256()
    {
        var nonPe = Put("fake.exe", "not an executable");
        Assert.Throws<InvalidDataException>(() => PortableExecutableValidator.ValidateWindowsExecutable(nonPe));

        var syntheticPe = Path.Combine(_root, "minimal-x64.exe");
        File.WriteAllBytes(syntheticPe, CreateMinimalPe64Bytes());
        PortableExecutableValidator.ValidateWindowsExecutable(syntheticPe, requireMatchingOsArchitecture: false);

        var expectedHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(syntheticPe))).ToLowerInvariant();
        await PortableExecutableValidator.VerifySha256DigestAsync(syntheticPe, "sha256:" + expectedHash);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PortableExecutableValidator.VerifySha256DigestAsync(syntheticPe, "sha256:" + new string('0', 64)));
    }

    [Fact]
    public void ManagerUpdateScriptUsesReadinessAckQuotedArgsAndFullBackupRollback()
    {
        var script = ManagerUpdateService.BuildUpdateScriptContent();
        Assert.Contains("--update-tx=", script);
        Assert.Contains("--update-ack=", script);
        Assert.Contains("return ,$list.ToArray()", script);
        Assert.Contains("Remove-Item -LiteralPath $TargetPath -Force", script);
        Assert.Contains("Move-Item -LiteralPath $BackupPath -Destination $TargetPath -Force", script);
        Assert.Contains("Copy-Item -LiteralPath $SettingsBackupPath -Destination $SettingsFilePath -Force", script);
        Assert.DoesNotContain("Start-Sleep -Seconds 2", script);

        var ackPath = Path.Combine(_root, "ack-test.json");
        ManagerUpdateService.WriteReadinessAck(new UpdateAckContext("tx123", ackPath, false), "ready", "2.0.0-rc.1", "visible-react");
        using var doc = JsonDocument.Parse(File.ReadAllText(ackPath));
        Assert.Equal("tx123", doc.RootElement.GetProperty("transactionId").GetString());
        Assert.Equal("ready", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal("2.0.0-rc.1", doc.RootElement.GetProperty("version").GetString());
        Assert.Equal("visible-react", doc.RootElement.GetProperty("mode").GetString());
    }

    [Fact]
    public void LegacyV110StoppedServiceMitigationKeepsPreviouslyStoppedServiceStopped()
    {
        var now = new DateTime(2026, 12, 8, 14, 0, 10, DateTimeKind.Local);
        var updateLog = Put(@"LegacyMitigation\manager-update.log",
            "[2026-12-08 14:00:05.120] Старт обновления программы.\r\n");
        var serviceLogEmpty = Put(@"LegacyMitigation\service-start-old.log",
            "[2026-12-08 12:00:00.000] Служба zapret остановлена.\r\n");
        var serviceLogRecentStop = Put(@"LegacyMitigation\service-start-recent.log",
            "[2026-12-08 14:00:06.500] Получен запрос на остановку службы zapret.\r\n");

        var stoppedReg = new ServiceRegistrationSnapshot(
            IsRegistered: true,
            IsRunning: false,
            IsStopped: true,
            BelongsToInstallation: true,
            UsesManagerServiceHost: true,
            IsForeignService: false,
            ImagePath: "\"C:\\ZapretManager\\ZapretManager.exe\" --service-host \"C:\\zapret\" \"general.bat\"",
            ExecutablePath: @"C:\ZapretManager\ZapretManager.exe",
            InstallationRootPath: @"C:\zapret",
            ProfileToken: "general.bat",
            ProfileName: "general",
            StartType: 2,
            DelayedAutoStart: true,
            FailureActions: null,
            FailureActionsOnNonCrashFailures: null,
            Description: "Zapret");

        // Case 1: v1.1.0 update ran, service was already stopped before update -> DO NOT start!
        Assert.False(AdminTaskDispatcher.ShouldStartServiceOnLegacyInstall(
            stoppedReg,
            managerUpdateLogPath: updateLog,
            serviceStartLogPath: serviceLogEmpty,
            scmStoppedSinceCheck: _ => false,
            nowLocal: now));

        // Case 2: v1.1.0 update ran and stopped a running service -> DO start!
        Assert.True(AdminTaskDispatcher.ShouldStartServiceOnLegacyInstall(
            stoppedReg,
            managerUpdateLogPath: updateLog,
            serviceStartLogPath: serviceLogRecentStop,
            scmStoppedSinceCheck: _ => false,
            nowLocal: now));

        // Case 3: No recent v1.1.0 update log (normal manual --install-service) -> DO start!
        Assert.True(AdminTaskDispatcher.ShouldStartServiceOnLegacyInstall(
            stoppedReg,
            managerUpdateLogPath: Path.Combine(_root, "nonexistent-update.log"),
            serviceStartLogPath: serviceLogEmpty,
            scmStoppedSinceCheck: _ => false,
            nowLocal: now));
    }

    // =========================================================================
    // 2. Flowseal Zapret Validation, Ownership Guard & Stable-Path Updates
    // =========================================================================

    [Fact]
    public void ZapretValidationClassifiesHealthyBrokenMixedAndIncompleteInstallations()
    {
        var discovery = new ZapretDiscoveryService();

        Assert.Equal(InstallationValidationKind.NotFound,
            discovery.ValidateInstallation(Path.Combine(_root, "missing")).Kind);

        var incompleteDir = Path.Combine(_root, "incomplete");
        CreateFakeZapretTree(incompleteDir, version: "2.0.0", generation: 2, includeWinDivert: false);
        Assert.Equal(InstallationValidationKind.Incomplete,
            discovery.ValidateInstallation(incompleteDir).Kind);

        var mixedDir = Path.Combine(_root, "mixed");
        CreateFakeZapretTree(mixedDir, version: "2.0.0", generation: 2);
        File.WriteAllBytes(Path.Combine(mixedDir, "bin", "winws.exe"), CreateMinimalPe64Bytes());
        Assert.Equal(InstallationValidationKind.MixedGeneration,
            discovery.ValidateInstallation(mixedDir).Kind);

        var corruptProfileDir = Path.Combine(_root, "corrupt-profile");
        CreateFakeZapretTree(corruptProfileDir, version: "1.10.4", generation: 1);
        File.WriteAllBytes(Path.Combine(corruptProfileDir, "empty.bat"), []);
        Assert.Equal(InstallationValidationKind.CorruptedProfile,
            discovery.ValidateInstallation(corruptProfileDir).Kind);

        var validDir = Path.Combine(_root, "valid-v2");
        CreateFakeZapretTree(validDir, version: "2.0.0", generation: 2);
        var valid = discovery.ValidateInstallation(validDir);
        Assert.Equal(InstallationValidationKind.Compatible, valid.Kind);
        Assert.True(valid.IsCompatible);
        Assert.NotNull(valid.Installation);
    }

    [Fact]
    public void OwnershipGuardBlocksForeignFilesAndAllowsCustomBatAndFlowsealLayout()
    {
        var dir = Path.Combine(_root, "owned-install");
        CreateFakeZapretTree(dir, version: "2.0.0", generation: 2);
        File.WriteAllText(Path.Combine(dir, "my-custom.bat"), "@echo custom\r\n");
        UpdateService.InspectInstallationOwnership(dir); // Allowed

        File.WriteAllText(Path.Combine(dir, "personal-notes.docx"), "user data");
        var ex = Assert.Throws<InvalidOperationException>(() => UpdateService.InspectInstallationOwnership(dir));
        Assert.Contains("personal-notes.docx", ex.Message);
    }

    [Fact]
    public async Task FlowsealStablePathUpdateAndRollbackPreserveUserDataCustomBatDeferredCapabilitiesAndSingleBackup()
    {
        var zipV1 = CreateZapretZip("1.10.4", generation: 1, profiles: ["general.bat", "general (ALT).bat"]);
        var zipV2 = CreateZapretZip("2.0.0", generation: 2, profiles: ["general.bat", "general (ALT20).bat"]);
        var installParent = Path.Combine(_root, "InstallTarget");
        Directory.CreateDirectory(installParent);
        File.WriteAllText(Path.Combine(installParent, "sibling-app.txt"), "existing folder content");
        var updateService = new UpdateService(_appData);

        // Fresh install -> stable folder <parent>\Zapret
        var fresh = updateService.InstallFromLocalArchiveFresh(installParent, zipV1, "1.10.4");
        var stableRoot = fresh.ActiveRootPath;
        Assert.Equal(Path.Combine(installParent, "Zapret"), stableRoot);
        Assert.Equal("1.10.4", fresh.InstalledVersion);

        // Customize user lists, targets, custom .bat, and custom GameFilter ranges on 1.10.4
        File.WriteAllText(Path.Combine(stableRoot, "lists", "list-general-user.txt"), "custom-user.example\n");
        File.WriteAllText(Path.Combine(stableRoot, "utils", "targets.txt"), "custom-target.example\n");
        File.WriteAllText(Path.Combine(stableRoot, "my-own-profile.bat"), "@echo custom bat\r\n");
        var discovery = new ZapretDiscoveryService();
        var instV1 = discovery.TryLoad(stableRoot)!;
        new GameModeService().Save(instV1, new("all", "1024-1934,1936-65535", "53,1024-65535"));

        // Update 1.10.4 -> 2.0.0 (same stable root!)
        var updated = await updateService.ApplyLocalArchiveUpdateAsync(stableRoot, zipV2, "2.0.0");
        Assert.Equal(stableRoot, updated.ActiveRootPath);
        Assert.Equal("2.0.0", updated.InstalledVersion);
        Assert.Equal("custom-user.example\n", File.ReadAllText(Path.Combine(stableRoot, "lists", "list-general-user.txt")));
        Assert.Equal("custom-target.example\n", File.ReadAllText(Path.Combine(stableRoot, "utils", "targets.txt")));
        // Cross-generation (1.x -> 2.x) custom .bat is safely archived in .zapret-manager\preserved-custom-profiles\1.10.4 rather than dropped into Gen 2 root.
        Assert.True(File.Exists(Path.Combine(stableRoot, ".zapret-manager", "preserved-custom-profiles", "1.10.4", "my-own-profile.bat")));

        // Set YouTube WS mode = disabled on 2.0.0
        var instV2 = discovery.TryLoad(stableRoot)!;
        new YouTubeWsService().SetMode(instV2, "disabled");
        Assert.Equal("disabled", new YouTubeWsService().GetMode(instV2));

        // Pre-stop MissingActiveProfileException check when running 2.0.0-only profile "general (ALT20).bat"
        var simulatedRunningAlt20 = new ZapretStateSnapshot(
            IsInstalled: true,
            RootPath: stableRoot,
            Version: "2.0.0",
            Generation: 2,
            ExecutablePath: Path.Combine(stableRoot, "bin", "winws2.exe"),
            SelectedProfileFileName: "general (ALT20).bat",
            SelectedProfileName: "general (ALT20)",
            RuntimeMode: ZapretRuntimeMode.Manual,
            RunningProfileFileName: "general (ALT20).bat",
            RunningProfileName: "general (ALT20)",
            RunningProcessCount: 1,
            Service: ServiceRegistrationSnapshot.NotInstalled);

        var missingEx = await Assert.ThrowsAsync<MissingActiveProfileException>(() =>
            updateService.RestorePreviousVersionAsync(stableRoot, simulatedRunningAlt20, replacementProfileFileName: null));
        Assert.Equal("general (ALT20).bat", missingEx.MissingProfileFileName);
        Assert.Contains("general.bat", missingEx.AvailableProfiles);
        // Active installation was NOT modified before user chose replacement!
        Assert.Equal("2.0.0", discovery.TryLoad(stableRoot)!.Version);

        // Rollback 2.0.0 -> 1.10.4 (stopped state) -> custom GameFilter ranges restored!
        var rolledBack = await updateService.RestorePreviousVersionAsync(stableRoot);
        Assert.Equal(stableRoot, rolledBack.ActiveRootPath);
        Assert.Equal("1.10.4", rolledBack.InstalledVersion);
        var instBackV1 = discovery.TryLoad(stableRoot)!;
        var gameAfterRollback = new GameModeService().Read(instBackV1);
        Assert.Equal("1024-1934,1936-65535", gameAfterRollback.Tcp);
        Assert.Equal("53,1024-65535", gameAfterRollback.Udp);

        // Reverse rollback 1.10.4 -> 2.0.0 -> YouTube WS = disabled restored!
        var forwardBack = await updateService.RestorePreviousVersionAsync(stableRoot);
        Assert.Equal(stableRoot, forwardBack.ActiveRootPath);
        Assert.Equal("2.0.0", forwardBack.InstalledVersion);
        var instForwardV2 = discovery.TryLoad(stableRoot)!;
        Assert.Equal("disabled", new YouTubeWsService().GetMode(instForwardV2));

        // Only ONE backup folder stored under PreviousVersions for this installation!
        var prevRoot = AppDataPaths.GetPreviousVersionsDirectory(_appData);
        var storedKeys = Directory.GetDirectories(prevRoot);
        Assert.Single(storedKeys);
    }

    // =========================================================================
    // 3. TG WS Proxy API Digest + Secret Redaction & Storage Cleanup
    // =========================================================================

    [Fact]
    public void StorageCleanupRemovesOrphanedTgFilesEnforcesBoundaryAndRotatesOversizedLogs()
    {
        var tgDir = Path.Combine(_root, "TgDir");
        Directory.CreateDirectory(tgDir);
        var liveExe = Put(@"TgDir\TgWsProxy.exe", "live");
        var backupExe = Put(@"TgDir\TgWsProxy.exe.old", "backup");
        var config = Put(@"TgDir\TgWsProxy_data\config.json", """{"secret":"keep"}""");
        var orphan1 = Put(@"TgDir\tg-ws-proxy-1.10.1-0123456789abcdef0123456789abcdef.exe", "orphan1");
        var orphan2 = Put(@"TgDir\TgWsProxy.exe.tmp", "orphan2");

        var cleanup = new StorageCleanupService();
        var report = cleanup.CleanupTgWsProxyTempFiles(tgDir);
        Assert.Equal(2, report.DeletedFiles);
        Assert.False(File.Exists(orphan1));
        Assert.False(File.Exists(orphan2));
        Assert.True(File.Exists(liveExe));
        Assert.True(File.Exists(backupExe));
        Assert.True(File.Exists(config));

        // Boundary enforcement: deleting a directory outside allowed root is rejected!
        var outsideDir = Path.Combine(_root, "OutsideSafe");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "keep.txt"), "safe");
        Assert.False(StorageCleanupService.TryDeleteDirectoryWithin(outsideDir, tgDir));
        Assert.True(File.Exists(Path.Combine(outsideDir, "keep.txt")));

        // Log rotation & manager update artifacts cleanup via CleanupManagerUpdateArtifacts.
        var updateDir = AppDataPaths.GetManagerUpdateDirectory(_appData);
        Directory.CreateDirectory(updateDir);
        var bigLog = Path.Combine(updateDir, "manager-update.log");
        var sb = new StringBuilder();
        for (var i = 0; i < 15000; i++)
        {
            sb.AppendLine($"line-{i:D5}-padding-abcdefghijklmnopqrstuvwxyz-0123456789");
        }
        File.WriteAllText(bigLog, sb.ToString());
        var failedTx = Path.Combine(updateDir, "tx-0123456789abcdef0123456789abcdef.failed.json");
        File.WriteAllText(failedTx, """{"error":"boom"}""");
        var oldStaging = Path.Combine(updateDir, "staging-0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(oldStaging);
        File.WriteAllText(Path.Combine(oldStaging, "ZapretManager.exe"), "old-staging");

        var mgrReport = cleanup.CleanupManagerUpdateArtifacts(appDataRoot: _appData);
        Assert.Equal(1, mgrReport.DeletedDirectories);
        Assert.False(Directory.Exists(oldStaging));
        Assert.True(File.Exists(failedTx));
        Assert.False(File.Exists(bigLog));
        Assert.True(File.Exists(Path.Combine(updateDir, "manager-update.previous.log")));
    }

    // =========================================================================
    // 4. Probes, History Fingerprints & DesktopSession Bridge Parity
    // =========================================================================

    [Fact]
    public void TcpResultNeverClassifiesNetworkFailAsLaunchError()
    {
        var networkOnlyFail = new TcpFreezeConfigResult
        {
            ConfigName = "general",
            FileName = "general.bat",
            FilePath = @"C:\zapret\general.bat",
            OkCount = 0,
            FailCount = 2,
            UnsupportedCount = 0,
            BlockedCount = 0,
            BlockedTargets = [],
            LaunchError = null,
            TargetResults =
            [
                new TcpFreezeTargetResult
                {
                    TargetId = "t1",
                    Provider = "Test",
                    Country = "DE",
                    Host = "example.com",
                    Checks =
                    [
                        new TcpFreezeProtocolResult { Label = "TLS1.2", Status = TcpFreezeProtocolStatus.Fail, Code = "000", UpBytes = 0, DownBytes = 0, TimeSeconds = 0.5, Details = "timeout" },
                        new TcpFreezeProtocolResult { Label = "TLS1.3", Status = TcpFreezeProtocolStatus.Fail, Code = "000", UpBytes = 0, DownBytes = 0, TimeSeconds = 0.5, Details = "timeout" }
                    ]
                }
            ]
        };
        var mappedFail = DesktopSession.TcpResult(networkOnlyFail);
        Assert.Equal("blocked", mappedFail.Status);
        Assert.Null(mappedFail.LaunchFailure);

        var partialFail = new TcpFreezeConfigResult
        {
            ConfigName = "general",
            FileName = "general.bat",
            FilePath = @"C:\zapret\general.bat",
            OkCount = 1,
            FailCount = 1,
            UnsupportedCount = 0,
            BlockedCount = 0,
            BlockedTargets = [],
            LaunchError = null,
            TargetResults =
            [
                new TcpFreezeTargetResult
                {
                    TargetId = "t1",
                    Provider = "Test",
                    Country = "DE",
                    Host = "example.com",
                    Checks =
                    [
                        new TcpFreezeProtocolResult { Label = "TLS1.2", Status = TcpFreezeProtocolStatus.Ok, Code = "200", UpBytes = 100, DownBytes = 20000, TimeSeconds = 0.2, Details = "ok" },
                        new TcpFreezeProtocolResult { Label = "TLS1.3", Status = TcpFreezeProtocolStatus.Fail, Code = "000", UpBytes = 0, DownBytes = 0, TimeSeconds = 0.5, Details = "fail" }
                    ]
                }
            ]
        };
        Assert.Equal("partial", DesktopSession.TcpResult(partialFail).Status);

        var launchCrash = new TcpFreezeConfigResult
        {
            ConfigName = "broken",
            FileName = "broken.bat",
            FilePath = @"C:\zapret\broken.bat",
            OkCount = 0,
            FailCount = 0,
            UnsupportedCount = 0,
            BlockedCount = 0,
            BlockedTargets = [],
            TargetResults = [],
            LaunchError = "Конфиг broken.bat завершился с кодом 17."
        };
        var mappedCrash = DesktopSession.TcpResult(launchCrash);
        Assert.Equal("error", mappedCrash.Status);
        Assert.Equal("exited", mappedCrash.LaunchFailure);
    }

    [Fact]
    public void AutomaticModeRequires100PercentPrimaryCoverage()
    {
        var fullPrimary = new ConfigProbeResult
        {
            ConfigName = "good",
            SuccessCount = 2,
            TotalCount = 3,
            PrimarySuccessCount = 2,
            PrimaryTotalCount = 2,
            SupplementarySuccessCount = 0,
            SupplementaryTotalCount = 1,
            Summary = "2/3",
            LaunchFailed = false
        };
        Assert.True(DesktopSession.HasFullPrimaryCoverage(fullPrimary));

        var partialPrimary = new ConfigProbeResult
        {
            ConfigName = "partial",
            SuccessCount = 1,
            TotalCount = 2,
            PrimarySuccessCount = 1,
            PrimaryTotalCount = 2,
            PrimaryPartialCount = 1,
            PrimaryPartialTargetNames = ["Discord"],
            Summary = "1/2",
            LaunchFailed = false
        };
        Assert.False(DesktopSession.HasFullPrimaryCoverage(partialPrimary));

        var noPrimaryTargets = new ConfigProbeResult
        {
            ConfigName = "ping-only",
            SuccessCount = 1,
            TotalCount = 1,
            PrimarySuccessCount = 0,
            PrimaryTotalCount = 0,
            SupplementarySuccessCount = 1,
            SupplementaryTotalCount = 1,
            Summary = "1/1",
            LaunchFailed = false
        };
        Assert.False(DesktopSession.HasFullPrimaryCoverage(noPrimaryTargets));
    }

    [Fact]
    public void ProbeHistoryInvalidatesWhenBatFingerprintOrVersionChanges()
    {
        var installDir = Path.Combine(_root, "HistInstall");
        CreateFakeZapretTree(installDir, version: "2.0.0", generation: 2);
        var discovery = new ZapretDiscoveryService();
        var install = discovery.TryLoad(installDir)!;
        var profile = Assert.Single(install.Profiles);

        var history = new ProbeHistoryService(_appData);
        var run = new ProbeHistoryService.PersistedProbeRun(
            RunId: "run-1",
            Mode: "connectivity",
            InstallationPath: install.RootPath,
            Version: install.Version,
            TargetGroup: "all",
            Ids: [profile.FileName],
            ScheduledProfiles: [new(profile.FileName, profile.Name, profile.FileName, ProbeHistoryService.ComputeProfileFingerprint(profile.FilePath))],
            Targets: ["YouTube"],
            StartedAt: DateTimeOffset.UtcNow,
            EndedAt: DateTimeOffset.UtcNow,
            Results: new Dictionary<string, JsonElement>
            {
                [profile.FileName] = JsonSerializer.Deserialize<JsonElement>("""{"status":"success"}""")
            },
            Done: 1,
            Status: "complete",
            RecommendedId: profile.FileName,
            Auto: false);

        history.Record(run);
        var loaded = Assert.Single(history.Load());
        Assert.True(ProbeHistoryService.MatchesCurrentInstallation(loaded, install));

        // Modify .bat content -> fingerprint mismatch invalidates match!
        File.AppendAllText(profile.FilePath, "\r\nrem edited\r\n");
        var reloadedInstall = discovery.TryLoad(installDir)!;
        Assert.False(ProbeHistoryService.MatchesCurrentInstallation(loaded, reloadedInstall));
    }

    [Fact]
    public async Task DesktopSessionSupportsCustomTargetGroupsCrudAndRejectsUnmappedFields()
    {
        var settingsDir = Path.Combine(_root, "SessionSettings");
        Directory.CreateDirectory(settingsDir);
        var settings = new AppSettingsService(settingsDir);
        var session = new DesktopSession(settings, isolated: true);
        session.Initialize();

        // Reject invalid/empty targets
        await Assert.ThrowsAsync<ArgumentException>(() => session.ExecuteAsync(
            "saveTargetGroups",
            Parse("""{"groups":[{"name":"Empty","targetsText":"   "}]}"""),
            default));

        // Reject unknown fields (strict bridge allowlist)
        await Assert.ThrowsAsync<JsonException>(() => session.ExecuteAsync(
            "saveTargetGroups",
            Parse("""{"groups":[],"unexpected":true}"""),
            default));

        // Save valid custom target group and verify persistence in Snapshot
        await session.ExecuteAsync(
            "saveTargetGroups",
            Parse("""{"groups":[{"name":"Custom Gaming","targetsText":"example.com, PING:1.1.1.1"}]}"""),
            default);

        var snapJson = JsonSerializer.Serialize(session.Snapshot(), DesktopSession.Json);
        Assert.Contains("Custom Gaming", snapJson);
        Assert.Single(settings.LoadForMigration().CustomTargetGroups);
    }

    [Fact]
    public void WebView2LoaderConfigurationDetectsInstalledRuntime()
    {
        Assert.True(ManagerUpdateService.IsWebView2RuntimeAvailable(out var version));
        Assert.False(string.IsNullOrWhiteSpace(version));
    }

    [Fact]
    public void Utf8BomSettingsLoadAndMigrateCleanly()
    {
        var dir = Path.Combine(_root, "BomSettings");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        var payload = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
            .GetBytes("""{"CloseToTrayEnabled":true,"ApplicationThemeMode":"light","LastSelectedConfigPath":"C:\\zapret\\general.bat"}""");
        File.WriteAllBytes(path, payload);

        var svc = new AppSettingsService(dir);
        var loaded = svc.LoadForMigration();
        Assert.True(loaded.CloseToTrayEnabled);
        Assert.Equal("light", loaded.ApplicationThemeMode);
        Assert.Equal(@"C:\zapret\general.bat", loaded.LastSelectedConfigPath);

        svc.SaveMigrated(loaded);
        Assert.True(File.Exists(path + ".v1.1.0.bak"));
        Assert.Equal(2, svc.LoadForMigration().SchemaVersion);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private string Put(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private void CreateFakeZapretTree(
        string directory,
        string version,
        int generation,
        string[]? profiles = null,
        bool includeWinDivert = true)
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
        if (includeWinDivert)
        {
            File.WriteAllBytes(Path.Combine(directory, "bin", "WinDivert.dll"), CreateMinimalPe64Bytes());
            File.WriteAllBytes(Path.Combine(directory, "bin", "WinDivert64.sys"), CreateMinimalPe64Bytes());
        }

        if (generation == 2)
        {
            Directory.CreateDirectory(Path.Combine(directory, "lua"));
            File.WriteAllText(Path.Combine(directory, "lua", "zapret-lib.lua"), "-- zapret lib\n");
            File.WriteAllText(Path.Combine(directory, "lua", "zapret-antidpi.lua"), "-- zapret antidpi\n");
        }

        File.WriteAllText(Path.Combine(directory, "lists", "list-general.txt"), "example.com\n");
        File.WriteAllText(Path.Combine(directory, "lists", "ipset-all.txt"), "192.0.2.0/24\n");
        File.WriteAllText(Path.Combine(directory, "utils", "targets.txt"), "youtube.com\n");

        foreach (var profile in profiles ?? ["general.bat"])
        {
            File.WriteAllText(Path.Combine(directory, profile), $"@echo off\r\nrem {profile} {version}\r\n");
        }
    }

    private string CreateZapretZip(string version, int generation, string[] profiles)
    {
        var sourceDir = Path.Combine(_root, "zip-src-" + version + "-" + Guid.NewGuid().ToString("N")[..6]);
        CreateFakeZapretTree(sourceDir, version, generation, profiles);
        var zipPath = Path.Combine(_root, $"zapret-discord-youtube-{version}.zip");
        if (File.Exists(zipPath)) File.Delete(zipPath);
        ZipFile.CreateFromDirectory(sourceDir, zipPath);
        return zipPath;
    }

    private static byte[] CreateMinimalPe64Bytes()
    {
        var bytes = new byte[256];
        // DOS header "MZ"
        bytes[0] = 0x4D;
        bytes[1] = 0x5A;
        // e_lfanew = 0x80
        bytes[0x3C] = 0x80;
        // PE\0\0 at 0x80
        bytes[0x80] = 0x50;
        bytes[0x81] = 0x45;
        bytes[0x82] = 0x00;
        bytes[0x83] = 0x00;
        // Machine = IMAGE_FILE_MACHINE_AMD64 (0x8664)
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

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
