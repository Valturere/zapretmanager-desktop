using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ZapretManager.Desktop;
using ZapretManager.Services;
using Xunit;

namespace ZapretManager.Tests;

public sealed class ProductionIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ZapretManager.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DesktopSettingsPersistAndBridgeRejectsInvalidOperations()
    {
        var old = """{"CloseToTrayEnabled":true,"ApplicationThemeMode":"system","LastSelectedConfigPath":"C:\\zapret\\general.bat"}""";
        Write("settings.json", old);
        var settings = new AppSettingsService(_root);
        var session = new DesktopSession(settings, isolated: true);
        session.Initialize();

        await Assert.ThrowsAsync<JsonException>(() => session.ExecuteAsync("saveGeneral", Parse("""{"theme":"light","command":"whoami"}"""), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync("zapretVersion", Parse("""{"action":"attach","path":"C:\\other"}"""), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync("executeShell", Parse("{}"), default));
        Assert.Equal(old, File.ReadAllText(Path.Combine(_root, "settings.json")));

        await session.ExecuteAsync("saveGeneral", Parse("""{"theme":"light","startup":false,"closeToTray":false,"minimizeToTray":true,"updates":false,"interval":"2h","channel":"stable"}"""), default);
        var reopened = new DesktopSession(settings, isolated: true);
        reopened.Initialize();
        Assert.False(reopened.CloseToTray);
        Assert.True(reopened.MinimizeToTray);
        Assert.Equal(@"C:\zapret\general.bat", settings.LoadForMigration().LastSelectedConfigPath);
        Assert.Equal(old, File.ReadAllText(Path.Combine(_root, "settings.json.v1.1.0.bak")));
    }

    [Fact]
    public void CorruptSettingsSurviveMigrationAttempt()
    {
        const string corrupt = "{\"CloseToTrayEnabled\":";
        Write("settings.json", corrupt);
        var service = new AppSettingsService(_root);
        Assert.Throws<JsonException>(() => service.SaveMigrated(new()));
        Assert.Equal(corrupt, File.ReadAllText(Path.Combine(_root, "settings.json")));
        Assert.False(File.Exists(Path.Combine(_root, "settings.json.v1.1.0.bak")));
    }

    [Theory]
    [InlineData("https://zapretmanager.local/main.js", true)]
    [InlineData("https://zapretmanager.local/index.html", true)]
    [InlineData("https://zapretmanager.local/docs/config.json", false)]
    [InlineData("https://zapretmanager.local:444/main.js", false)]
    [InlineData("http://zapretmanager.local/main.js", false)]
    [InlineData("https://example.com/main.js", false)]
    public void DesktopAllowsOnlyItsFourPackagedResources(string url, bool accepted) =>
        Assert.Equal(accepted, DesktopWindow.AllowedResource(url));

    [Fact]
    public async Task CatalogOmitsDraftsAndRequiresOfficialWindowsAssets()
    {
        using var client = new HttpClient(new ReleaseHandler());
        var catalog = new ZapretReleaseCatalog(client);
        var page = await catalog.LoadAsync("", includePrerelease: false, null, default);
        var stable = Assert.Single(page.Releases);
        Assert.Equal("2.0.0", stable.Version);
        Assert.Equal(stable.Tag, page.LatestStableTag);
        Assert.Equal("sha256:0123", stable.Archive?.Digest);
        Assert.Equal("2", page.NextCursor);

        var previewPage = await catalog.LoadAsync("rc10", includePrerelease: true, "2", default);
        var preview = Assert.Single(previewPage.Releases);
        Assert.True(preview.Prerelease);
        Assert.Null(preview.Archive);
        Assert.Null(previewPage.NextCursor);
    }

    [Fact]
    public void GameAndYoutubeSettingsUseUpstreamFilesAndKeepCustomPorts()
    {
        Write("service.bat", "set LOCAL_VERSION=2.0.0\n:validate_game_filter_range\n:youtube_ws_status");
        Write(@"bin\winws2.exe", "fixture");
        Write(@"lua\zapret-lib.lua", "fixture");
        var installation = new ZapretDiscoveryService().TryLoad(_root)!;

        var game = new GameModeService();
        game.Save(installation, new("all", "1024-1934, 1936–65535", "53, 1024-65535"));
        game.SetMode(installation, "disabled");
        Assert.Equal(new GameModeService.Settings("disabled", "1024-1934,1936-65535", "53,1024-65535"), game.Read(installation));
        Assert.Throws<ArgumentException>(() => game.Save(installation, new("tcp", "70000", "1")));
        Assert.Throws<ArgumentException>(() => game.Save(installation, new("tcp", "443&dir", "1")));

        var youtube = new YouTubeWsService();
        Assert.Equal("ws-disorder", youtube.GetMode(installation));
        youtube.SetMode(installation, "disabled");
        Assert.Equal("disabled", youtube.GetMode(installation));
        Assert.Contains("mode=disabled", File.ReadAllText(Path.Combine(_root, YouTubeWsService.RelativePath)));
        Assert.Throws<ArgumentException>(() => youtube.SetMode(installation, "unknown"));
    }

    [Fact]
    public void TcpIpSetScopeRestoresExactBytesAndPreservesConcurrentEdits()
    {
        Write("service.bat", "set LOCAL_VERSION=1.10.4");
        Write(@"bin\winws.exe", "fixture");
        Write(@"lists\ipset-all.txt", "192.0.2.0/24\r\n198.51.100.0/24\n");
        Write(@"lists\ipset-all.txt.backup", "previous user list");
        var original = File.ReadAllBytes(Path.Combine(_root, "lists", "ipset-all.txt"));
        var installation = new ZapretDiscoveryService().TryLoad(_root)!;

        using (var scope = TcpProbeIpSetScope.Begin(installation))
        {
            Assert.NotNull(scope);
            Assert.True(TcpProbeIpSetScope.HasPending(installation));
            Assert.Empty(File.ReadAllBytes(Path.Combine(_root, "lists", "ipset-all.txt")));
        }
        Assert.False(TcpProbeIpSetScope.HasPending(installation));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(_root, "lists", "ipset-all.txt")));

        var conflict = TcpProbeIpSetScope.Begin(installation)!;
        Write(@"lists\ipset-all.txt", "external edit");
        Assert.Throws<InvalidOperationException>(conflict.Dispose);
        Assert.True(TcpProbeIpSetScope.HasPending(installation));
        Assert.Equal("external edit", File.ReadAllText(Path.Combine(_root, "lists", "ipset-all.txt")));
        Assert.Equal("previous user list", File.ReadAllText(Path.Combine(_root, "lists", "ipset-all.txt.backup")));
    }

    [Fact]
    public async Task AFailedBatReturnsItsOwnLaunchError()
    {
        Write("service.bat", "set LOCAL_VERSION=1.10.4");
        Write(@"bin\winws.exe", "fixture");
        Write("broken.bat", "@exit /b 17\r\n");
        var installation = new ZapretDiscoveryService().TryLoad(_root)!;
        var error = await Assert.ThrowsAsync<ProfileLaunchException>(() => ZapretBatchLauncher.StartAndAttachWinwsAsync(
            installation, Assert.Single(installation.Profiles), TimeSpan.FromSeconds(4)));
        Assert.Contains("broken.bat", error.Message);
        Assert.Contains("17", error.Message);
    }

    private void Write(string file, string text)
    {
        var path = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static JsonElement Parse(string input) => JsonSerializer.Deserialize<JsonElement>(input);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class ReleaseHandler : HttpMessageHandler
    {
        private const string Stable = """
            {"tag_name":"2.0.0","published_at":"2026-12-03T11:34:00Z","draft":false,"prerelease":false,
             "assets":[{"name":"zapret-discord-youtube-2.0.0.zip","digest":"sha256:0123",
             "browser_download_url":"https://github.com/Flowseal/zapret-discord-youtube/releases/download/2.0.0/zapret-discord-youtube-2.0.0.zip"}]}
            """;
        private const string Draft = """{"tag_name":"2.0.1","published_at":"2026-12-04T11:34:00Z","draft":true,"prerelease":false,"assets":[]}""";
        private const string Preview = """
            {"tag_name":"2.0.0-rc10","published_at":"2026-12-02T11:34:00Z","draft":false,"prerelease":true,
             "assets":[{"name":"zapret-discord-youtube-2.0.0-rc10.zip","browser_download_url":"https://example.com/zapret-discord-youtube-2.0.0-rc10.zip"}]}
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var latest = uri.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal);
            var secondPage = uri.Query.EndsWith("page=2", StringComparison.Ordinal);
            var content = latest ? Stable : secondPage ? $"[{Preview}]" : $"[{Stable},{Draft},{Preview}]";
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
            if (!latest && !secondPage) response.Headers.Add("Link", "<https://api.github.com/?page=2>; rel=\"next\"");
            return Task.FromResult(response);
        }
    }
}
