using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace ZapretManager.Models;

internal sealed partial record ReleaseVersion(Version Core, string[] Prerelease) : IComparable<ReleaseVersion>
{
    [GeneratedRegex(@"^[vV]?(?<core>(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*))?)(?:-(?<suffix>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^(?<channel>rc|dev|alpha|beta)(?<number>[0-9]*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CompactPrereleasePattern();

    public static ReleaseVersion? Parse(string? value)
    {
        var match = TagPattern().Match(value?.Trim() ?? string.Empty);
        if (!match.Success || !Version.TryParse(match.Groups["core"].Value, out var parsedCore))
        {
            return null;
        }

        // Normalize 3-part and 4-part numeric cores so 1.12.0 == 1.12.0.0 and 1.11.4.0 < 1.12.0.
        var core = new Version(
            parsedCore.Major,
            parsedCore.Minor,
            Math.Max(0, parsedCore.Build),
            Math.Max(0, parsedCore.Revision));

        var suffix = match.Groups["suffix"].Value;
        var compact = CompactPrereleasePattern().Match(suffix);
        var prerelease = compact.Success
            ? new[] { compact.Groups["channel"].Value.ToLowerInvariant(), compact.Groups["number"].Value is "" ? "0" : compact.Groups["number"].Value }
            : suffix.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return new ReleaseVersion(core, prerelease);
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        var coreOrder = Core.CompareTo(other.Core);
        if (coreOrder != 0) return coreOrder;
        if (Prerelease.Length == 0) return other.Prerelease.Length == 0 ? 0 : 1;
        if (other.Prerelease.Length == 0) return -1;

        for (var index = 0; index < Math.Min(Prerelease.Length, other.Prerelease.Length); index++)
        {
            var left = Prerelease[index];
            var right = other.Prerelease[index];
            var leftNumeric = BigInteger.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var leftNumber);
            var rightNumeric = BigInteger.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var rightNumber);
            var order = leftNumeric && rightNumeric
                ? leftNumber.CompareTo(rightNumber)
                : leftNumeric != rightNumeric
                    ? leftNumeric ? -1 : 1
                    : string.CompareOrdinal(left, right);
            if (order != 0) return order;
        }
        return Prerelease.Length.CompareTo(other.Prerelease.Length);
    }

    public static bool IsNewer(string? candidate, string? installed)
        => Parse(candidate) is { } release && Parse(installed) is { } current && release.CompareTo(current) > 0;
}
