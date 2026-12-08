using System.Security.Cryptography;
using System.Text.Json;
using ZapretManager.Models;

namespace ZapretManager.Services;

internal sealed class ProbeHistoryService
{
    private const int MaxStoredRuns = 20;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _historyPath;

    public ProbeHistoryService(string settingsDirectory)
    {
        _historyPath = Path.Combine(settingsDirectory, "probe-history.json");
    }

    public List<PersistedProbeRun> Load()
    {
        if (!File.Exists(_historyPath))
        {
            return [];
        }

        try
        {
            ReadOnlySpan<byte> bytes = File.ReadAllBytes(_historyPath);
            if (bytes.StartsWith("\uFEFF"u8))
            {
                bytes = bytes[3..];
            }

            return JsonSerializer.Deserialize<List<PersistedProbeRun>>(bytes, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void Record(PersistedProbeRun run)
    {
        var list = Load();
        list.RemoveAll(item => string.Equals(item.RunId, run.RunId, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, run);
        if (list.Count > MaxStoredRuns)
        {
            list.RemoveRange(MaxStoredRuns, list.Count - MaxStoredRuns);
        }

        AtomicFile.Write(_historyPath, JsonSerializer.SerializeToUtf8Bytes(list, JsonOptions));
    }

    public static string ComputeProfileFingerprint(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            var hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash[..8]).ToLowerInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }

    public static bool MatchesCurrentInstallation(PersistedProbeRun run, ZapretInstallation? installation)
    {
        if (installation is null)
        {
            return false;
        }

        if (!string.Equals(
                Path.TrimEndingDirectorySeparator(run.InstallationPath ?? string.Empty),
                Path.TrimEndingDirectorySeparator(installation.RootPath),
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(run.Version, installation.Version, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var currentMap = installation.Profiles.ToDictionary(profile => profile.FileName, StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in run.ScheduledProfiles)
        {
            if (!run.Results.ContainsKey(snapshot.Id))
            {
                continue;
            }

            if (!currentMap.TryGetValue(snapshot.Id, out var liveProfile))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(snapshot.Fingerprint) &&
                !string.Equals(ComputeProfileFingerprint(liveProfile.FilePath), snapshot.Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal sealed record ProfileSnapshot(string Id, string Name, string File, string Fingerprint);

    internal sealed record PersistedProbeRun(
        string RunId,
        string Mode,
        string InstallationPath,
        string Version,
        string TargetGroup,
        string[] Ids,
        ProfileSnapshot[] ScheduledProfiles,
        string[] Targets,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        Dictionary<string, JsonElement> Results,
        int Done,
        string Status,
        string? RecommendedId,
        bool Auto);
}
