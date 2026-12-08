using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZapretManager.Services;

public sealed class UpstreamDefaultsService
{
    public static readonly string[] RelativePaths =
    [@"utils\targets.txt", @"bin\ACTIVE_DISCORD_UDP.bin", @"bin\ACTIVE_GAME_UDP.bin"];
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };

    public static string GetDefaultPath(string root, string relativePath)
    {
        if (!RelativePaths.Contains(relativePath, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Неизвестный стандартный файл.", nameof(relativePath));
        return Path.Combine(root, ".zapret-manager", "upstream-defaults", relativePath);
    }

    public static string GetProfilesBaselinePath(string root)
        => Path.Combine(root, ".zapret-manager", "upstream-defaults", "profiles.json");

    // Only call on a pristine extracted release, before restoring any user data.
    public static void Capture(string pristineRoot)
    {
        foreach (var relative in RelativePaths)
        {
            var source = Path.Combine(pristineRoot, relative);
            if (File.Exists(source)) AtomicFile.Write(GetDefaultPath(pristineRoot, relative), File.ReadAllBytes(source));
        }

        var profileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(pristineRoot))
        {
            foreach (var batFile in Directory.EnumerateFiles(pristineRoot, "*.bat", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(batFile);
                if (fileName.StartsWith("service", StringComparison.OrdinalIgnoreCase)) continue;
                profileHashes[fileName] = ComputeFileSha256(batFile);
            }
        }

        if (profileHashes.Count > 0)
        {
            AtomicFile.Write(GetProfilesBaselinePath(pristineRoot), JsonSerializer.SerializeToUtf8Bytes(profileHashes));
        }
    }

    public static IReadOnlyList<(string FileName, string FullPath, bool IsUserCreated)> DetectCustomProfiles(string root)
    {
        var result = new List<(string FileName, string FullPath, bool IsUserCreated)>();
        var baselinePath = GetProfilesBaselinePath(root);
        if (!File.Exists(baselinePath) || !Directory.Exists(root))
        {
            return result;
        }

        Dictionary<string, string>? baseline;
        try
        {
            baseline = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(baselinePath));
        }
        catch
        {
            return result;
        }

        if (baseline is null) return result;
        var map = new Dictionary<string, string>(baseline, StringComparer.OrdinalIgnoreCase);

        foreach (var batFile in Directory.EnumerateFiles(root, "*.bat", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(batFile);
            if (fileName.StartsWith("service", StringComparison.OrdinalIgnoreCase)) continue;
            if (!map.TryGetValue(fileName, out var expectedHash))
            {
                result.Add((fileName, batFile, IsUserCreated: true));
            }
            else if (!string.Equals(ComputeFileSha256(batFile), expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                result.Add((fileName, batFile, IsUserCreated: false));
            }
        }

        return result;
    }

    public static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public async Task EnsureAsync(string root, string version, CancellationToken cancellationToken = default)
    {
        // Existing 1.0.9 installations have no snapshot. Fetch only three small
        // files from their immutable release tag, never from upstream main.
        if (!Regex.IsMatch(version, @"^v?\d+\.\d+\.\d+[A-Za-z0-9]*(?:[.-][A-Za-z0-9]+)*$")) return;
        foreach (var relative in RelativePaths)
        {
            var target = GetDefaultPath(root, relative);
            if (File.Exists(target)) continue;
            try
            {
                var url = $"https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/{version}/{relative.Replace('\\', '/')}";
                using var response = await Client.GetAsync(url, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound) continue;
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                if (bytes.Length > 0) AtomicFile.Write(target, bytes);
            }
            catch (HttpRequestException) { /* Unknown default: preserve user file. */ }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }
    }

    public static bool ShouldPreserve(string root, string relative)
    {
        var current = Path.Combine(root, relative);
        if (!File.Exists(current)) return false;
        var baseline = GetDefaultPath(root, relative);
        if (!File.Exists(baseline)) return true;
        if (relative.Equals(@"utils\targets.txt", StringComparison.OrdinalIgnoreCase))
        {
            // Release ZIPs use CRLF while GitHub raw files use LF.
            // Only line endings/BOM are ignored; edited targets and comments count.
            var currentHash = SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(current).Replace("\r\n", "\n")));
            var defaultHash = SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(baseline).Replace("\r\n", "\n")));
            return !currentHash.AsSpan().SequenceEqual(defaultHash);
        }
        return !HashesEqual(current, baseline);
    }

    public static bool HashesEqual(string left, string right)
    {
        using var first = File.OpenRead(left);
        using var second = File.OpenRead(right);
        return SHA256.HashData(first).AsSpan().SequenceEqual(SHA256.HashData(second));
    }
}
