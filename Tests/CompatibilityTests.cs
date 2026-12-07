using System.Text;
using System.Text.Json.Nodes;
using ZapretManager.Models;
using ZapretManager.Services;
using Xunit;

namespace ZapretManager.Tests;

public sealed class CompatibilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ZapretManager.Tests", Guid.NewGuid().ToString("N"));
    private string Put(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }
    private TgWsProxyService Proxy(string json)
    {
        Put("TgWsProxy.exe", "test executable");
        Put(@"TgWsProxy_data\config.json", json);
        return new TgWsProxyService { SelectedExecutablePath = Path.Combine(_root, "TgWsProxy.exe") };
    }

    [Theory]
    [InlineData("\"old.example\"", 1)]
    [InlineData("[\"a.example\",\"b.example\"]", 2)]
    [InlineData("[]", 0)]
    public void LegacyAndModernDomainsReadAndSaveWithoutLosingFields(string domains, int count)
    {
        var service = Proxy("""
            {"host":"localhost","port":2443,"secret":"1234567890abcdef1234567890abcdef",
            "dc_ip":[],"cfproxy":false,"cfproxy_priority":true,"autostart":false,
            "language":"en","appearance":"light","check_updates":true,
            "future":{"nested":[1,true,null]},"cfproxy_user_domain":DOMAINS}
            """.Replace("DOMAINS", domains));
        var config = service.LoadConfig();
        Assert.Equal(count, config.UserCfProxyDomains.Count);
        Assert.Equal(count > 0, config.UserCfProxyDomainEnabled);
        Assert.False(config.EnableCfProxy);
        Assert.False(config.AutoStart);
        Assert.Empty(config.DcIpRules);
        config.WorkerEnabled = true;
        config.WorkerDomains = ["worker.example", "second.example"];
        config.ForceTestDc = true;
        var original = JsonNode.Parse(File.ReadAllText(service.ConfigPath))!;
        service.SaveConfig(config);
        var saved = JsonNode.Parse(File.ReadAllText(service.ConfigPath))!;
        foreach (var key in new[] { "secret", "dc_ip", "autostart", "language", "appearance", "check_updates", "future", "cfproxy_priority" })
            Assert.True(JsonNode.DeepEquals(original[key], saved[key]), key);
        Assert.IsType<JsonArray>(saved["cfproxy_user_domain"]);
        Assert.True(saved["cfproxy_worker_enabled"]!.GetValue<bool>());
        Assert.Equal(2, saved["cfproxy_worker_domain"]!.AsArray().Count);
        Assert.True(service.LoadConfig().ForceTestDc);
        Assert.Equal(config.WorkerDomains, service.LoadConfig().WorkerDomains);
        Assert.True(File.Exists(service.FirstRunMarkerPath));
    }

    [Fact]
    public void TelegramV112SecurityOptionsSurviveLegacyAndCurrentWrites()
    {
        var service = Proxy("""{"h2":false,"no_secure":true,"force_test_dc":true,"future":{"enabled":true}}""");
        var config = service.LoadConfig();
        Assert.False(config.Http2Enabled);
        Assert.True(config.DisableTls);
        Assert.True(config.ForceTestDc);

        service.SaveConfig(new TgWsProxyConfig { Secret = config.Secret });
        var preserved = service.LoadConfig();
        Assert.False(preserved.Http2Enabled);
        Assert.True(preserved.DisableTls);

        preserved.Http2Enabled = true;
        preserved.DisableTls = false;
        service.SaveConfig(preserved);
        var written = JsonNode.Parse(File.ReadAllText(service.ConfigPath))!;
        Assert.True(written["h2"]!.GetValue<bool>());
        Assert.False(written["no_secure"]!.GetValue<bool>());
        Assert.True(written["future"]!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void ModernDisabledDomainsAreKeptAndUnknownChangesBeforeSaveSurvive()
    {
        var service = Proxy("""{"cfproxy_user_domain":["a.example"],"cfproxy_user_domain_enabled":false,"cfproxy_worker_domain":"w.example","cfproxy_worker_enabled":false} """);
        var config = service.LoadConfig();
        Assert.False(config.UserCfProxyDomainEnabled);
        Assert.False(config.WorkerEnabled);
        Assert.Single(config.WorkerDomains);
        var json = JsonNode.Parse(File.ReadAllText(service.ConfigPath))!;
        json["added_by_upstream"] = 42;
        File.WriteAllText(service.ConfigPath, json.ToJsonString());
        service.SaveConfig(config);
        Assert.Equal(42, JsonNode.Parse(File.ReadAllText(service.ConfigPath))!["added_by_upstream"]!.GetValue<int>());
        Assert.Single(service.LoadConfig().UserCfProxyDomains);
    }

    [Fact]
    public void MalformedConfigIsNeverOverwritten()
    {
        var service = Proxy("{broken");
        Assert.NotNull(service.LoadConfig());
        Assert.ThrowsAny<Exception>(() => service.SaveConfig(new TgWsProxyConfig()));
        Assert.Equal("{broken", File.ReadAllText(service.ConfigPath));
    }

    [Fact]
    public void ConfigWriteLockLeavesOriginalIntact()
    {
        var service = Proxy("{\"custom\":17}");
        using (var locked = new FileStream(service.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => service.SaveConfig(new TgWsProxyConfig()));
        Assert.Equal("{\"custom\":17}", File.ReadAllText(service.ConfigPath));
        Assert.Empty(Directory.GetFiles(service.ConfigDirectoryPath, "*.tmp"));
    }

    [Fact]
    public void PortableAndStandardPathsAndFreshConfig()
    {
        var executable = Put("TgWsProxy.exe", "test");
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TgWsProxy"), TgWsProxyService.ResolveDataDirectory(executable));
        Directory.CreateDirectory(Path.Combine(_root, "TgWsProxy_data"));
        Put(@"TgWsProxy_data\test-marker", "isolated");
        var proxy = new TgWsProxyService { SelectedExecutablePath = executable };
        Assert.Equal(Path.Combine(_root, "TgWsProxy_data"), proxy.ConfigDirectoryPath);
        proxy.EnsureConfigExists();
        var json = JsonNode.Parse(File.ReadAllText(proxy.ConfigPath))!;
        Assert.IsType<JsonArray>(json["cfproxy_worker_domain"]);
        Assert.Null(json["cfproxy_priority"]);
        Assert.Equal(32, proxy.LoadConfig().Secret.Length);
        Assert.Equal(Path.Combine(proxy.ConfigDirectoryPath, "proxy.log"), proxy.LogPath);
        Assert.Equal(new[] { "a.example", "b.example" }, TgWsProxyService.ParseDomains(" a.example, b.example;A.example\n"));
    }

    [Fact]
    public void ActiveFakesDetectHashAndRejectTraversal()
    {
        Put(@"bin\a.bin", "alpha");
        Put(@"bin\b.bin", "beta");
        Put(@"bin\ACTIVE_OTHER.bin", "ignore");
        var active = Put(@"bin\ACTIVE_DISCORD_UDP.bin", "alpha");
        Put(@"bin\ACTIVE_GAME_UDP.bin", "unrecognized");
        var service = new ActiveFakesService();
        Assert.Equal(new[] { "a.bin", "b.bin" }, service.GetCandidates(_root));
        Assert.Equal("a.bin", service.Detect(_root, ActiveFakesService.Discord));
        Assert.Null(service.Detect(_root, ActiveFakesService.Game));
        var outside = Put("outside.bin", "outside");
        Assert.Throws<InvalidOperationException>(() => service.Apply(_root, ActiveFakesService.Discord, outside));
        Assert.Throws<InvalidOperationException>(() => service.Apply(_root, ActiveFakesService.Discord, @"..\outside.bin"));
        Assert.Throws<InvalidOperationException>(() => service.Apply(_root, ActiveFakesService.Discord, ActiveFakesService.Game));
        service.Apply(_root, ActiveFakesService.Discord, "b.bin");
        Assert.Equal("beta", File.ReadAllText(active));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "bin"), "*.tmp"));
    }

    [Fact]
    public void PairedFakeUpdateRestoresFirstFileWhenSecondIsLocked()
    {
        Put(@"bin\a.bin", "new");
        var discord = Put(@"bin\ACTIVE_DISCORD_UDP.bin", "old-discord");
        var game = Put(@"bin\ACTIVE_GAME_UDP.bin", "old-game");
        using (var locked = new FileStream(game, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => new ActiveFakesService().ApplySelection(_root, "a.bin", "a.bin"));
        Assert.Equal("old-discord", File.ReadAllText(discord));
        Assert.Equal("old-game", File.ReadAllText(game));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdatePreservesOnlyModifiedDefaultsAndAllUserLists(bool modified)
    {
        var old = Path.Combine(_root, "old");
        var fresh = Path.Combine(_root, "fresh");
        foreach (var relative in UpstreamDefaultsService.RelativePaths)
        {
            Put(Path.Combine("old", relative), "old-default");
            Put(Path.Combine("fresh", relative), "new-default");
        }
        UpstreamDefaultsService.Capture(old);
        UpstreamDefaultsService.Capture(fresh);
        if (modified)
            foreach (var relative in UpstreamDefaultsService.RelativePaths) Put(Path.Combine("old", relative), "custom");
        var userFiles = new[] { @"lists\list-general-user.txt", @"lists\list-exclude-user.txt", @"lists\ipset-exclude-user.txt", @"lists\ipset-all.txt", @"utils\game_filter.enabled" };
        foreach (var relative in userFiles) Put(Path.Combine("old", relative), "user");
        var backup = UpdateService.BackupPreservedFiles(old);
        UpdateService.RestorePreservedFiles(fresh, backup);
        foreach (var relative in UpstreamDefaultsService.RelativePaths)
        {
            Assert.Equal(modified ? "custom" : "new-default", File.ReadAllText(Path.Combine(fresh, relative)));
            Assert.Equal("new-default", File.ReadAllText(UpstreamDefaultsService.GetDefaultPath(fresh, relative)));
        }
        foreach (var relative in userFiles) Assert.Equal("user", File.ReadAllText(Path.Combine(fresh, relative)));
        new ActiveFakesService().RestoreDefaults(fresh);
        Assert.Equal("new-default", File.ReadAllText(Path.Combine(fresh, "bin", ActiveFakesService.Discord)));
        // No leaked file handles: both installations can immediately be moved.
        Directory.Move(old, old + "-moved");
        Directory.Move(fresh, fresh + "-moved");
    }

    [Fact]
    public void UnknownDefaultPreservesExistingFile()
    {
        Put(@"utils\targets.txt", "custom");
        Assert.True(UpstreamDefaultsService.ShouldPreserve(_root, @"utils\targets.txt"));
        Assert.False(UpstreamDefaultsService.ShouldPreserve(_root, @"bin\ACTIVE_GAME_UDP.bin"));
    }

    [Fact]
    public void TargetsLineEndingsDoNotCountAsCustomization()
    {
        Put(@"utils\targets.txt", "one\r\ntwo\r\n");
        Put(@".zapret-manager\upstream-defaults\utils\targets.txt", "one\ntwo\n");
        Assert.False(UpstreamDefaultsService.ShouldPreserve(_root, @"utils\targets.txt"));
        Put(@"utils\targets.txt", "one\r\ncustom\r\n");
        Assert.True(UpstreamDefaultsService.ShouldPreserve(_root, @"utils\targets.txt"));
    }

    [Fact]
    public void DiscordAllChannelsClearOnlyCacheDirectories()
    {
        var channels = new[] { "discord", "discordptb", "discordcanary", "discorddevelopment" };
        var caches = new[] { "Cache", "Code Cache", "GPUCache", @"Service Worker\CacheStorage" };
        foreach (var channel in channels)
        {
            Put(Path.Combine(channel, "settings.json"), "keep settings");
            Put(Path.Combine(channel, "Local Storage", "data"), "keep account data");
            foreach (var cache in caches) Put(Path.Combine(channel, cache, "nested", "data"), "cache");
        }
        Assert.Equal(16, new DiscordCacheService().Clear([_root]));
        foreach (var channel in channels)
        {
            Assert.Equal("keep settings", File.ReadAllText(Path.Combine(_root, channel, "settings.json")));
            Assert.Equal("keep account data", File.ReadAllText(Path.Combine(_root, channel, "Local Storage", "data")));
            foreach (var cache in caches) Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_root, channel, cache)));
        }
    }

    [Theory]
    [InlineData("2.0.0-rc2", "2.0.0-rc", true)]
    [InlineData("2.0.0-rc10", "2.0.0-rc2", true)]
    [InlineData("2.0.0", "2.0.0-rc10", true)]
    [InlineData("1.10.4", "2.0.0-rc10", false)]
    [InlineData("2.0.0-rc2", "2.0.0-rc.2", false)]
    [InlineData("2.0.1+rebuild", "v2.0.1", false)]
    [InlineData("stable-2026", "2.0.0", false)]
    [InlineData("2.0.0", "unknown", false)]
    public void StableAndPrereleaseVersionsAreComparedWithoutAutomaticDowngrades(string candidate, string installed, bool expected)
    {
        Assert.Equal(expected, new UpdateInfo { LatestVersion = candidate, CurrentVersion = installed }.IsUpdateAvailable);
    }

    [Fact]
    public void DetectsTheEngineAndCapabilitiesFromFilesInsteadOfVersion()
    {
        var discovery = new ZapretDiscoveryService();
        Put("service.bat", "rem LOCAL_VERSION=obsolete\nset \"LOCAL_VERSION=1.10.3\"\n:validate_game_filter_range");
        var first = Put(@"bin\winws.exe", "fixture");
        var legacy = Assert.IsType<ZapretInstallation>(discovery.TryLoad(_root));
        Assert.Equal("1.10.3", legacy.Version);
        Assert.Equal("winws", legacy.Engine.ProcessName);
        Assert.Equal(1, legacy.Engine.Generation);
        Assert.True(legacy.Engine.SupportsAdvancedGameFilter);
        Assert.False(legacy.Engine.SupportsYouTubeWs);

        Put(@"bin\winws2.exe", "fixture");
        Assert.Null(discovery.TryLoad(_root, out var mixed));
        Assert.Contains("winws.exe и winws2.exe", mixed);
        File.Delete(first);
        Assert.Null(discovery.TryLoad(_root, out var incomplete));
        Assert.Contains("lua", incomplete);

        Put(@"lua\zapret-lib.lua", "fixture");
        Put("service.bat", "set \"LOCAL_VERSION=2.0.0\"\n:youtube_ws_status");
        Put("future (strategy).bat", "fixture");
        var modern = Assert.IsType<ZapretInstallation>(discovery.TryLoad(_root));
        Assert.Equal(2, modern.Engine.Generation);
        Assert.Equal("winws2.exe", modern.Engine.ExecutableName);
        Assert.True(modern.Engine.SupportsYouTubeWs);
        Assert.False(modern.Engine.SupportsAdvancedGameFilter);
        Assert.Equal("future (strategy).bat", Assert.Single(modern.Profiles).FileName);
    }

    [Fact]
    public async Task OriginalBatRunsWithSpacesAndLiteralShellCharactersInItsPath()
    {
        Put("service.bat", "set LOCAL_VERSION=2.0.0");
        Put(@"bin\winws2.exe", "fixture");
        Put(@"lua\zapret-lib.lua", "fixture");
        Put("profile & %TEMP% (!).bat", "@echo off\r\necho original>marker.txt\r\n");
        var installation = Assert.IsType<ZapretInstallation>(new ZapretDiscoveryService().TryLoad(_root));
        var profile = Assert.Single(installation.Profiles);
        var startInfo = ZapretBatchLauncher.CreateBatchStartInfo(installation, profile, suppressUpdateCheck: true);

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, process.ExitCode);
        Assert.Equal("original", File.ReadAllText(Path.Combine(_root, "marker.txt")).Trim());
    }

    [Fact]
    public void ProfilesRemainDynamicallyDiscoveredAndOldAppSettingsRead()
    {
        Put("service.bat", "set LOCAL_VERSION=1.10.2");
        Put(@"bin\winws.exe", "test");
        Put("general (ALT999).bat", "test");
        Put("future EXP.bat", "test");
        Assert.Equal(2, new ZapretDiscoveryService().TryLoad(_root)!.Profiles.Count);
        var settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("""{"LastInstallationPath":"C:\\zapret","LastTgWsProxyExecutablePath":"C:\\TG\\TgWsProxy.exe","StartWithWindowsEnabled":true,"CustomTargetGroups":[]} """)!;
        Assert.Equal(@"C:\zapret", settings.LastInstallationPath);
        Assert.Equal(@"C:\TG\TgWsProxy.exe", settings.LastTgWsProxyExecutablePath);
        Assert.True(settings.StartWithWindowsEnabled);
    }

    [Theory]
    [InlineData(@"C:\zapret", false)]
    [InlineData(@"C:\Мои программы\zapret", true)]
    [InlineData(@"C:\Ёж\zapret", true)]
    public void CyrillicPathDetection(string path, bool expected) => Assert.Equal(expected, InstallationPathDiagnostics.ContainsCyrillic(path));

    [Theory]
    [InlineData(@"C:\Users\Test\Cloud\zapret", true)]
    [InlineData(@"c:\users\test\cloud", true)]
    [InlineData(@"C:\Users\Test\Cloud-other\zapret", false)]
    [InlineData(@"C:\OneDrive-unrelated\zapret", false)]
    [InlineData(@"C:\Users\Test\Cloud\..\zapret", false)]
    public void OneDriveUsesActualRootsAndPathBoundaries(string path, bool expected) =>
        Assert.Equal(expected, InstallationPathDiagnostics.IsInsideOneDrive(path, [@"C:\Users\Test\Cloud"]));

    [Fact]
    public async Task TgExecutableInstallIsAtomicAndClosesStreams()
    {
        var target = Put("TgWsProxy.exe", "old");
        var download = Put("download.exe", "new");
        var service = new TgWsProxyService();
        using (var locked = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<IOException>(() => service.InstallDownloadedReleaseAsync(download, target));
        Assert.Equal("old", File.ReadAllText(target));
        Assert.True(File.Exists(download));
        await service.InstallDownloadedReleaseAsync(download, target);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(target + ".old"));
        Assert.False(File.Exists(download));
        File.Move(target, target + ".moved");
    }

    [Fact]
    public async Task EmptyAndCancelledTgDownloadsKeepOldExecutable()
    {
        var target = Put("TgWsProxy.exe", "old");
        var empty = Put("empty.exe", "");
        var service = new TgWsProxyService();
        await Assert.ThrowsAsync<InvalidDataException>(() => service.InstallDownloadedReleaseAsync(empty, target));
        var download = Put("download.exe", "new");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.InstallDownloadedReleaseAsync(download, target, new CancellationToken(true)));
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void PortableMigrationKeepsOriginalConfigAndAutostartCommandsMatch()
    {
        var standard = Path.Combine(_root, "standard");
        var portable = Path.Combine(_root, "portable");
        Put(@"standard\config.json", "{\"secret\":\"keep\"}");
        Put(@"standard\.first_run_done_mtproto", "marker");
        Put(@"standard\proxy.log", "log");
        Directory.CreateDirectory(portable);
        TgWsProxyService.MigrateEmptyPortableDirectory(portable, standard);
        Assert.Equal(File.ReadAllText(Path.Combine(standard, "config.json")), File.ReadAllText(Path.Combine(portable, "config.json")));
        Assert.True(File.Exists(Path.Combine(portable, ".first_run_done_mtproto")));
        Assert.False(File.Exists(Path.Combine(portable, "proxy.log")));
        File.WriteAllText(Path.Combine(portable, "config.json"), "custom");
        TgWsProxyService.MigrateEmptyPortableDirectory(portable, standard);
        Assert.Equal("custom", File.ReadAllText(Path.Combine(portable, "config.json")));
        var exe = Path.Combine(_root, "TgWsProxy.exe");
        Assert.True(TgWsProxyService.IsAutoStartCommand($"\"{exe}\" --portable", exe));
        Assert.True(TgWsProxyService.IsAutoStartCommand($"\"{exe}\"", exe));
        Assert.False(TgWsProxyService.IsAutoStartCommand($"\"{exe}.other\"", exe));
    }

    [Fact]
    public async Task RollbackSwapsVersionsAndTheirDefaultsWithoutFileLocks()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var current = Path.Combine(_root, "current");
        Put(@"current\service.bat", "set LOCAL_VERSION=2.0.0");
        Put(@"current\bin\winws.exe", "test");
        Put(@"current\bin\ACTIVE_DISCORD_UDP.bin", "new-custom");
        Put(@"current\.zapret-manager\upstream-defaults\bin\ACTIVE_DISCORD_UDP.bin", "new-default");
        Put(@".zapret-manager\previous\service.bat", "set LOCAL_VERSION=1.0.0");
        Put(@".zapret-manager\previous\bin\winws.exe", "test");
        Put(@".zapret-manager\previous\bin\ACTIVE_DISCORD_UDP.bin", "old-custom");
        Put(@".zapret-manager\previous\.zapret-manager\upstream-defaults\bin\ACTIVE_DISCORD_UDP.bin", "old-default");
        var service = new UpdateService();
        var previous = service.TryGetStoredPreviousVersionPath(current)!;
        try
        {
            var result = await service.RestorePreviousVersionAsync(current);
            Assert.Equal("1.0.0", result.InstalledVersion);
            Assert.Equal("old-custom", File.ReadAllText(Path.Combine(result.ActiveRootPath, "bin", ActiveFakesService.Discord)));
            Assert.Equal("old-default", File.ReadAllText(UpstreamDefaultsService.GetDefaultPath(result.ActiveRootPath, @"bin\ACTIVE_DISCORD_UDP.bin")));
            Assert.Equal("new-custom", File.ReadAllText(Path.Combine(result.BackupRootPath!, "bin", ActiveFakesService.Discord)));
            var forward = await service.RestorePreviousVersionAsync(result.ActiveRootPath);
            Assert.Equal("2.0.0", forward.InstalledVersion);
            Assert.Equal("new-default", File.ReadAllText(UpstreamDefaultsService.GetDefaultPath(forward.ActiveRootPath, @"bin\ACTIVE_DISCORD_UDP.bin")));
        }
        finally
        {
            // The storage key belongs only to this randomly generated test root.
            await service.DeleteStoredPreviousVersionAsync(current);
            var storage = Path.GetDirectoryName(previous)!;
            if (Directory.Exists(storage) && !Directory.EnumerateFileSystemEntries(storage).Any()) Directory.Delete(storage);
        }
    }

    [Fact]
    public async Task IncompleteRollbackFilesAreNeverDeletedByRetry()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var current = Path.Combine(_root, "current");
        Put(@"current\service.bat", "set LOCAL_VERSION=2.0.0");
        Put(@"current\bin\winws.exe", "test");
        Put(@".zapret-manager\previous\service.bat", "set LOCAL_VERSION=1.0.0");
        Put(@".zapret-manager\previous\bin\winws.exe", "test");
        var service = new UpdateService();
        var previous = service.TryGetStoredPreviousVersionPath(current)!;
        var storage = Path.GetDirectoryName(previous)!;
        var swap = Path.Combine(storage, "swap-current");
        Directory.CreateDirectory(swap);
        var survivor = Path.Combine(swap, "only-surviving-file");
        File.WriteAllText(survivor, "must survive");
        try
        {
            await Assert.ThrowsAsync<IOException>(() => service.RestorePreviousVersionAsync(current));
            Assert.Equal("must survive", File.ReadAllText(survivor));
            Assert.True(File.Exists(Path.Combine(current, "service.bat")));
            Assert.True(File.Exists(Path.Combine(previous, "service.bat")));
        }
        finally
        {
            File.Delete(survivor);
            Directory.Delete(swap);
            await service.DeleteStoredPreviousVersionAsync(current);
            if (!Directory.EnumerateFileSystemEntries(storage).Any()) Directory.Delete(storage);
        }
    }

    public void Dispose()
    {
        var expectedParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ZapretManager.Tests")) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(_root).StartsWith(expectedParent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
