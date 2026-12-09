using System.Text.Json;
using Microsoft.Win32;

namespace ZapretManager.Services;

internal readonly record struct WindowsBootSession(int? BootId, long TickCount64);

internal sealed record CachedZapretRelease(
    string Tag,
    string Version,
    DateTimeOffset PublishedAt,
    bool Prerelease,
    string? ArchiveName,
    string? DownloadUrl,
    string? DownloadDigest,
    int? Generation)
{
    public ZapretReleaseCatalog.Release ToCatalogRelease() => new(
        Tag,
        Version,
        PublishedAt,
        Prerelease,
        string.IsNullOrWhiteSpace(ArchiveName) || string.IsNullOrWhiteSpace(DownloadUrl)
            ? null
            : new ZapretReleaseCatalog.ReleaseAsset(ArchiveName, DownloadUrl, DownloadDigest),
        Generation);

    public static CachedZapretRelease FromCatalogRelease(ZapretReleaseCatalog.Release release) => new(
        release.Tag,
        release.Version,
        release.PublishedAt,
        release.Prerelease,
        release.Archive?.Name,
        release.Archive?.DownloadUrl,
        release.Archive?.Digest,
        release.Generation);
}

internal sealed record ComponentUpdateCacheEntry(
    string? AvailableVersion = null,
    bool CandidateCompatible = false,
    string? IncompatibilityReason = null,
    string? Channel = null,
    DateTimeOffset? LastAttemptUtc = null,
    DateTimeOffset? LastSuccessUtc = null,
    string? LastError = null,
    CachedZapretRelease? ZapretRelease = null,
    string? DownloadUrl = null,
    string? DownloadDigest = null,
    string? AssetFileName = null)
{
    public bool IsStale(DateTimeOffset nowUtc, TimeSpan maxAge) =>
        !string.IsNullOrWhiteSpace(LastError) ||
        (LastSuccessUtc is { } ok && nowUtc - ok > maxAge);
}

internal sealed record UpdateStateCacheData(
    int? LastAutoCheckBootId = null,
    long? LastAutoCheckTickCount64 = null,
    DateTimeOffset? LastAutoCheckAttemptUtc = null,
    DateTimeOffset? LastAutoCheckSuccessUtc = null,
    int ConsecutiveAutoFailures = 0,
    DateTimeOffset? NextRetryAfterUtc = null,
    ComponentUpdateCacheEntry? ZapretStable = null,
    ComponentUpdateCacheEntry? ZapretPreview = null,
    ComponentUpdateCacheEntry? Telegram = null,
    ComponentUpdateCacheEntry? Manager = null);

internal sealed class UpdateStateCacheService
{
    private const string CacheFileName = "update-state.json";
    private const string BootIdKeyPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";
    internal static readonly TimeSpan StaleThreshold = TimeSpan.FromHours(24);
    internal const int MaxAutoRetriesPerCycle = 3;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _cachePath;

    public UpdateStateCacheService(string settingsDirectory)
    {
        _cachePath = Path.Combine(settingsDirectory, CacheFileName);
    }

    public string CachePath => _cachePath;

    public UpdateStateCacheData Load()
    {
        try
        {
            if (!File.Exists(_cachePath) || StorageCleanupService.IsReparsePoint(_cachePath))
            {
                return new UpdateStateCacheData();
            }

            ReadOnlySpan<byte> bytes = File.ReadAllBytes(_cachePath);
            if (bytes.StartsWith("\uFEFF"u8))
            {
                bytes = bytes[3..];
            }

            return JsonSerializer.Deserialize<UpdateStateCacheData>(bytes, JsonOptions) ?? new UpdateStateCacheData();
        }
        catch
        {
            return new UpdateStateCacheData();
        }
    }

    public void Save(UpdateStateCacheData data)
    {
        try
        {
            AtomicFile.Write(_cachePath, JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions));
        }
        catch
        {
            // Cache persistence is best-effort and must never crash startup or UI actions.
        }
    }

    public static WindowsBootSession GetCurrentBootSession()
    {
        int? bootId = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(BootIdKeyPath, writable: false);
            if (key?.GetValue("BootId") is int intVal && intVal > 0)
            {
                bootId = intVal;
            }
            else if (key?.GetValue("BootId") is long longVal && longVal > 0 && longVal <= int.MaxValue)
            {
                bootId = (int)longVal;
            }
        }
        catch
        {
        }

        return new WindowsBootSession(bootId, Environment.TickCount64);
    }

    public static TimeSpan ParseInterval(string? intervalValue) => intervalValue switch
    {
        "1h" => TimeSpan.FromHours(1),
        "6h" => TimeSpan.FromHours(6),
        "12h" => TimeSpan.FromHours(12),
        "24h" => TimeSpan.FromHours(24),
        _ => TimeSpan.FromHours(2)
    };

    public static TimeSpan? GetRetryDelay(int consecutiveFailures) => consecutiveFailures switch
    {
        1 => TimeSpan.FromSeconds(20),
        2 => TimeSpan.FromSeconds(60),
        3 => TimeSpan.FromSeconds(180),
        _ => null
    };

    public static bool IsNewWindowsBoot(UpdateStateCacheData cache, WindowsBootSession boot, DateTimeOffset nowUtc)
    {
        if (boot.BootId.HasValue)
        {
            return cache.LastAutoCheckBootId != boot.BootId.Value;
        }

        if (cache.LastAutoCheckAttemptUtc is null)
        {
            return true;
        }

        if (cache.LastAutoCheckTickCount64.HasValue && boot.TickCount64 < cache.LastAutoCheckTickCount64.Value)
        {
            return true;
        }

        return (nowUtc - cache.LastAutoCheckAttemptUtc.Value) > TimeSpan.FromMilliseconds(boot.TickCount64 + 60_000);
    }

    public static bool ShouldRunAutomaticCheck(
        UpdateStateCacheData cache,
        bool autoCheckEnabled,
        string? intervalValue,
        WindowsBootSession boot,
        DateTimeOffset nowUtc)
    {
        if (!autoCheckEnabled)
        {
            return false;
        }

        if (IsNewWindowsBoot(cache, boot, nowUtc))
        {
            return true;
        }

        if (cache.ConsecutiveAutoFailures is > 0 and <= MaxAutoRetriesPerCycle &&
            cache.NextRetryAfterUtc is { } retryAt)
        {
            return nowUtc >= retryAt;
        }

        var reference = cache.LastAutoCheckAttemptUtc ?? cache.LastAutoCheckSuccessUtc;
        if (reference is null)
        {
            return true;
        }

        return nowUtc - reference.Value >= ParseInterval(intervalValue);
    }

    public static UpdateStateCacheData RecordAutoCheckOutcome(
        UpdateStateCacheData cache,
        WindowsBootSession boot,
        DateTimeOffset nowUtc,
        bool hadAnyError,
        bool hadAnySuccess)
    {
        if (!hadAnyError)
        {
            return cache with
            {
                LastAutoCheckBootId = boot.BootId,
                LastAutoCheckTickCount64 = boot.TickCount64,
                LastAutoCheckAttemptUtc = nowUtc,
                LastAutoCheckSuccessUtc = hadAnySuccess ? nowUtc : cache.LastAutoCheckSuccessUtc,
                ConsecutiveAutoFailures = 0,
                NextRetryAfterUtc = null
            };
        }

        var nextFailures = cache.ConsecutiveAutoFailures + 1;
        var delay = GetRetryDelay(nextFailures);
        return cache with
        {
            LastAutoCheckBootId = boot.BootId,
            LastAutoCheckTickCount64 = boot.TickCount64,
            LastAutoCheckAttemptUtc = nowUtc,
            LastAutoCheckSuccessUtc = hadAnySuccess ? nowUtc : cache.LastAutoCheckSuccessUtc,
            ConsecutiveAutoFailures = nextFailures,
            NextRetryAfterUtc = delay.HasValue ? nowUtc + delay.Value : null
        };
    }

    public static UpdateStateCacheData RecordManualFullCheckSuccess(
        UpdateStateCacheData cache,
        WindowsBootSession boot,
        DateTimeOffset nowUtc)
    {
        return cache with
        {
            LastAutoCheckBootId = boot.BootId,
            LastAutoCheckTickCount64 = boot.TickCount64,
            LastAutoCheckAttemptUtc = nowUtc,
            LastAutoCheckSuccessUtc = nowUtc,
            ConsecutiveAutoFailures = 0,
            NextRetryAfterUtc = null
        };
    }
}
