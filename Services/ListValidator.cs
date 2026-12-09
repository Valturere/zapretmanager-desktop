using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace ZapretManager.Services;

internal sealed record ListValidationResult(
    bool IsValid,
    string? ErrorMessage = null,
    int? ErrorLine = null,
    string? NormalizedTextToWrite = null);

internal static partial class ListValidator
{
    public const string DummyDomainSentinel = "domain.example.abc";
    public const string DummySubnetSentinel = "203.0.113.113/32";

    [GeneratedRegex(@"^(?<name>[\p{L}\p{N}_.\-]+)\s*=\s*""(?<value>[^""]+)""$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetLineRegex();

    [GeneratedRegex(@"^(?=.{1,253}$)(?!-)(?:[A-Za-z0-9\p{L}](?:[A-Za-z0-9\p{L}\-]{0,61}[A-Za-z0-9\p{L}])?\.)*[A-Za-z0-9\p{L}](?:[A-Za-z0-9\p{L}\-]{0,61}[A-Za-z0-9\p{L}])?$", RegexOptions.CultureInvariant)]
    private static partial Regex HostLabelRegex();

    public static ListValidationResult Validate(string listId, string content, string lineEnding = "\r\n")
    {
        if (content is null || content.Contains('\0'))
        {
            return new ListValidationResult(false, "Файл содержит недопустимые нулевые байты.");
        }

        return listId switch
        {
            "targets" => ValidateTargets(content),
            "include" or "exclude" => ValidateDomainList(content, lineEnding),
            "ipset" => ValidateIpSet(content, requireSentinelWhenEmpty: false, lineEnding),
            "subnets" => ValidateIpSet(content, requireSentinelWhenEmpty: true, lineEnding),
            "hosts" => ValidateHosts(content),
            _ => new ListValidationResult(false, "Неизвестный тип списка.")
        };
    }

    public static bool IsStrictIpAddress(string text, out IPAddress? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        // Reject bare integers like "12345" which IPAddress.TryParse treats as IPv4!
        if (!trimmed.Contains('.') && !trimmed.Contains(':'))
        {
            return false;
        }

        if (trimmed.Contains('.'))
        {
            var octets = trimmed.Split('.');
            if (octets.Length != 4) return false;
            foreach (var octet in octets)
            {
                if (octet.Length is 0 or > 3) return false;
                if (!byte.TryParse(octet, out _)) return false;
            }
        }

        return IPAddress.TryParse(trimmed, out address);
    }

    private static ListValidationResult ValidateTargets(string content)
    {
        var seenKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var entryCount = 0;
        var lineNumber = 0;

        foreach (var rawLine in EnumerateLines(content))
        {
            lineNumber++;
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var match = TargetLineRegex().Match(line);
            if (!match.Success)
            {
                return new ListValidationResult(
                    false,
                    $"Строка {lineNumber}: некорректный формат цели. Используйте KeyName = \"https://example.com\" или KeyName = \"PING:1.1.1.1\".",
                    lineNumber);
            }

            var key = match.Groups["name"].Value;
            if (seenKeys.TryGetValue(key, out var firstLine))
            {
                return new ListValidationResult(
                    false,
                    $"Строка {lineNumber}: дублирующийся ключ «{key}» (уже объявлен в строке {firstLine}).",
                    lineNumber);
            }

            seenKeys[key] = lineNumber;
            var value = match.Groups["value"].Value.Trim();

            if (value.StartsWith("PING:", StringComparison.OrdinalIgnoreCase))
            {
                var pingHost = value["PING:".Length..].Trim();
                if (!IsStrictIpAddress(pingHost, out _) && !IsValidHostName(pingHost))
                {
                    return new ListValidationResult(
                        false,
                        $"Строка {lineNumber}: некорректный PING-адрес «{pingHost}».",
                        lineNumber);
                }

                entryCount++;
                continue;
            }

            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
                Uri.CheckHostName(uri.Host) is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            {
                return new ListValidationResult(
                    false,
                    $"Строка {lineNumber}: некорректный URL «{value}». Ожидается http:// или https://.",
                    lineNumber);
            }

            entryCount++;
        }

        if (entryCount == 0)
        {
            return new ListValidationResult(false, "Список целей targets.txt должен содержать хотя бы одну активную запись.");
        }

        return new ListValidationResult(true, NormalizedTextToWrite: content);
    }

    private static ListValidationResult ValidateDomainList(string content, string lineEnding)
    {
        var activeCount = 0;
        var lineNumber = 0;

        foreach (var rawLine in EnumerateLines(content))
        {
            lineNumber++;
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (!IsValidDomainEntry(line))
            {
                return new ListValidationResult(
                    false,
                    $"Строка {lineNumber}: некорректный домен «{line}» (укажите домен без http://, портов, пробелов и путей).",
                    lineNumber);
            }

            activeCount++;
        }

        // Flowseal winws/winws2 fails if --hostlist / --hostlist-exclude points to an empty file; preserve comments & append sentinel if empty.
        if (activeCount == 0)
        {
            var normalized = string.IsNullOrWhiteSpace(content)
                ? DummyDomainSentinel + lineEnding
                : content.TrimEnd('\r', '\n') + lineEnding + DummyDomainSentinel + lineEnding;
            return new ListValidationResult(true, NormalizedTextToWrite: normalized);
        }

        return new ListValidationResult(true, NormalizedTextToWrite: content);
    }

    private static ListValidationResult ValidateIpSet(string content, bool requireSentinelWhenEmpty, string lineEnding)
    {
        var activeCount = 0;
        var lineNumber = 0;

        foreach (var rawLine in EnumerateLines(content))
        {
            lineNumber++;
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (!IsValidIpOrCidrOrRange(line))
            {
                return new ListValidationResult(
                    false,
                    $"Строка {lineNumber}: некорректный IP-адрес или подсеть CIDR «{line}».",
                    lineNumber);
            }

            activeCount++;
        }

        if (requireSentinelWhenEmpty && activeCount == 0)
        {
            var normalized = string.IsNullOrWhiteSpace(content)
                ? DummySubnetSentinel + lineEnding
                : content.TrimEnd('\r', '\n') + lineEnding + DummySubnetSentinel + lineEnding;
            return new ListValidationResult(true, NormalizedTextToWrite: normalized);
        }

        return new ListValidationResult(true, NormalizedTextToWrite: content);
    }

    private static ListValidationResult ValidateHosts(string content)
    {
        var lineNumber = 0;

        foreach (var rawLine in EnumerateLines(content))
        {
            lineNumber++;
            var hashIndex = rawLine.IndexOf('#');
            var effective = (hashIndex >= 0 ? rawLine[..hashIndex] : rawLine).Trim();
            if (effective.Length == 0)
            {
                continue;
            }

            var tokens = effective.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2)
            {
                return new ListValidationResult(
                    false,
                    $"Строка {lineNumber}: запись hosts должна содержать IP-адрес и хотя бы одно имя хоста.",
                    lineNumber);
            }

            if (!IsStrictIpAddress(tokens[0], out _))
            {
                return new ListValidationResult(
                    false,
                    $"Строка {lineNumber}: некорректный IP-адрес «{tokens[0]}» в файле hosts.",
                    lineNumber);
            }

            for (var i = 1; i < tokens.Length; i++)
            {
                if (!IsValidHostName(tokens[i]))
                {
                    return new ListValidationResult(
                        false,
                        $"Строка {lineNumber}: некорректное имя хоста «{tokens[i]}» в файле hosts.",
                        lineNumber);
                }
            }
        }

        return new ListValidationResult(true, NormalizedTextToWrite: content);
    }

    private static bool IsValidDomainEntry(string value)
    {
        if (value.Contains("://", StringComparison.Ordinal) ||
            value.Contains('/') ||
            value.Contains('\\') ||
            value.Contains(':') ||
            value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var host = value;
        if (host.StartsWith("*.", StringComparison.Ordinal))
        {
            host = host[2..];
        }
        else if (host.StartsWith('.'))
        {
            host = host[1..];
        }

        if (host.EndsWith('.'))
        {
            host = host[..^1];
        }

        if (host.Length == 0 || host.Length > 253 || host.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return HostLabelRegex().IsMatch(host);
    }

    private static bool IsValidHostName(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253 || host.Any(char.IsWhiteSpace) || host.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return HostLabelRegex().IsMatch(host);
    }

    private static bool IsValidIpOrCidrOrRange(string value)
    {
        if (value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        // Optional IPv4 range "A.B.C.D-E.F.G.H"
        var dashIndex = value.IndexOf('-');
        if (dashIndex > 0)
        {
            var left = value[..dashIndex];
            var right = value[(dashIndex + 1)..];
            return IsStrictIpAddress(left, out var startIp) &&
                   IsStrictIpAddress(right, out var endIp) &&
                   startIp!.AddressFamily == endIp!.AddressFamily;
        }

        var slashIndex = value.IndexOf('/');
        if (slashIndex < 0)
        {
            return IsStrictIpAddress(value, out _);
        }

        if (value.IndexOf('/', slashIndex + 1) >= 0)
        {
            return false;
        }

        var ipPart = value[..slashIndex];
        var prefixPart = value[(slashIndex + 1)..];
        if (!IsStrictIpAddress(ipPart, out var address) ||
            !int.TryParse(prefixPart, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var prefix))
        {
            return false;
        }

        return address!.AddressFamily switch
        {
            AddressFamily.InterNetwork => prefix is >= 0 and <= 32,
            AddressFamily.InterNetworkV6 => prefix is >= 0 and <= 128,
            _ => false
        };
    }

    private static IEnumerable<string> EnumerateLines(string text)
    {
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }
}
