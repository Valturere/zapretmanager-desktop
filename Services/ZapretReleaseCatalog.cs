using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using ZapretManager.Models;

namespace ZapretManager.Services;

internal sealed class ZapretReleaseCatalog(HttpClient? client = null)
{
    private const int PageSize = 30;
    private const string ApiRoot = "https://api.github.com/repos/Flowseal/zapret-discord-youtube/releases";
    private const string DownloadRoot = "/Flowseal/zapret-discord-youtube/releases/download/";
    private const string Distribution = "zapret-discord-youtube";
    private static readonly HttpClient DefaultClient = new() { Timeout = TimeSpan.FromSeconds(25) };
    private readonly HttpClient _client = client ?? DefaultClient;

    public async Task<ReleasePage> LoadAsync(string query, bool includePrerelease, string? cursor,
        CancellationToken cancellationToken)
    {
        var page = 1;
        if (cursor is not null &&
            (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out page) || page is < 1 or > 1000))
        {
            throw new ArgumentException("Недопустимая страница каталога.");
        }

        var (releases, hasNext) = await FetchPageAsync(page, cancellationToken);
        var visible = releases.Where(release =>
                !release.Draft && release.PublishedAt is not null &&
                (includePrerelease || !release.Prerelease) &&
                release.Tag.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(ToRelease)
            .ToArray();
        var latest = await GetLatestStableAsync(cancellationToken);
        return new ReleasePage(visible, latest, hasNext && page < 1000 ? (page + 1).ToString(CultureInfo.InvariantCulture) : null);
    }

    public async Task<Release> GetChannelCandidateAsync(bool includePrerelease, CancellationToken cancellationToken)
    {
        var stable = await GetLatestStableAsync(cancellationToken);
        if (!includePrerelease) return stable;
        var (releases, _) = await FetchPageAsync(1, cancellationToken);
        return releases.Where(release => !release.Draft && release.PublishedAt is not null)
            .Select(ToRelease)
            .Append(stable)
            .Where(release => release.Generation is not null && release.Archive is not null)
            .OrderByDescending(release => ReleaseVersion.Parse(release.Version))
            .FirstOrDefault() ?? stable;
    }

    private async Task<(GitHubRelease[] Releases, bool HasNext)> FetchPageAsync(int page, CancellationToken token)
    {
        using var response = await SendAsync($"{ApiRoot}?per_page={PageSize}&page={page}", token);
        var releases = await response.Content.ReadFromJsonAsync<GitHubRelease[]>(token)
            ?? throw new InvalidDataException("GitHub вернул пустой ответ каталога.");
        var hasNext = response.Headers.TryGetValues("Link", out var links) &&
            links.Any(link => link.Contains("rel=\"next\"", StringComparison.Ordinal));
        return (releases, hasNext);
    }

    public async Task<Release> GetLatestStableAsync(CancellationToken cancellationToken)
    {
        var release = await GetAsync($"{ApiRoot}/latest", cancellationToken);
        if (release.Prerelease)
        {
            throw new InvalidDataException("GitHub вернул предварительную версию для стабильного канала.");
        }
        return release;
    }

    public Task<Release> GetByTagAsync(string tag, CancellationToken cancellationToken)
    {
        if (tag.Length > 80 || ReleaseVersion.Parse(tag) is null)
        {
            throw new ArgumentException("Недопустимый тег релиза.");
        }
        return GetAsync($"{ApiRoot}/tags/{Uri.EscapeDataString(tag)}", cancellationToken);
    }

    private async Task<Release> GetAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(url, cancellationToken);
        var release = await response.Content.ReadFromJsonAsync<GitHubRelease>(cancellationToken);
        if (release is null || release.Draft || release.PublishedAt is null)
        {
            throw new InvalidDataException("GitHub не вернул опубликованный релиз Zapret.");
        }
        return ToRelease(release);
    }

    private async Task<HttpResponseMessage> SendAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("ZapretManager");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        var response = await _client.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            response.EnsureSuccessStatusCode();
            return response;
        }
    }

    internal static bool IsOfficialDownload(string url, string tag, string assetName)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IdnHost == "github.com" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            Uri.UnescapeDataString(uri.AbsolutePath).Equals(DownloadRoot + tag + "/" + assetName, StringComparison.Ordinal);
    }

    private static Release ToRelease(GitHubRelease release)
    {
        var version = release.Tag.TrimStart('v', 'V');
        var parsed = ReleaseVersion.Parse(release.Tag);
        var assetNames = new[] { $"{Distribution}-{version}.zip", $"{Distribution}-{release.Tag}.zip", $"{Distribution}.zip" };
        var archive = release.Assets.FirstOrDefault(asset =>
            assetNames.Contains(asset.Name, StringComparer.OrdinalIgnoreCase) &&
            IsOfficialDownload(asset.DownloadUrl, release.Tag, asset.Name));
        return new Release(release.Tag, version, release.PublishedAt!.Value, release.Prerelease,
            archive, parsed?.Core.Major is 1 or 2 ? parsed.Core.Major : null);
    }

    internal sealed record ReleasePage(Release[] Releases, Release LatestStable, string? NextCursor)
    {
        public string LatestStableTag => LatestStable.Tag;
    }
    internal sealed record Release(string Tag, string Version, DateTimeOffset PublishedAt, bool Prerelease, ReleaseAsset? Archive, int? Generation);
    internal sealed record ReleaseAsset(
        string Name,
        [property: JsonPropertyName("browser_download_url")] string DownloadUrl,
        string? Digest);

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string Tag,
        [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
        bool Draft,
        bool Prerelease,
        ReleaseAsset[] Assets);
}
