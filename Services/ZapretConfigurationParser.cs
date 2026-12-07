using System.Text;
using System.Text.RegularExpressions;
using ZapretManager.Models;

namespace ZapretManager.Services;

public sealed class ZapretConfigurationParser
{
    private const string DummyUserValue = "domain.example.abc";
    private const string DummyIpValue = "203.0.113.113/32";
    private const string RelativeListsPrefix = @"..\lists\";

    public string BuildArguments(ZapretInstallation installation, ConfigProfile profile, bool useCompactPaths = false)
    {
        if (installation.Engine.Generation != 1)
            throw new NotSupportedException("Для Zapret 2 запускайте оригинальный BAT-профиль.");
        EnsureUserFiles(installation);

        var combined = new StringBuilder();
        var capture = false;

        foreach (var rawLine in File.ReadLines(profile.FilePath))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (!capture)
            {
                var match = Regex.Match(line, "winws\\.exe\"\\s*(.*)$", RegexOptions.IgnoreCase);
                if (!match.Success)
                {
                    match = Regex.Match(line, "winws\\.exe\\s+(.*)$", RegexOptions.IgnoreCase);
                }

                if (!match.Success)
                {
                    continue;
                }

                capture = true;
                AppendNormalized(combined, match.Groups[1].Value);
            }
            else
            {
                AppendNormalized(combined, line);
            }

            if (!line.EndsWith("^", StringComparison.Ordinal))
            {
                break;
            }
        }

        if (combined.Length == 0)
        {
            throw new InvalidOperationException($"Не удалось распарсить конфиг: {profile.FileName}");
        }

        var (gameFilter, gameFilterTcp, gameFilterUdp) = GetGameFilterValues(installation);
        var binPrefix = useCompactPaths ? string.Empty : installation.BinPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var listsPrefix = useCompactPaths ? RelativeListsPrefix : installation.ListsPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var normalized = combined.ToString()
            .Replace("^", " ", StringComparison.Ordinal)
            .Replace("%BIN%", binPrefix, StringComparison.OrdinalIgnoreCase)
            .Replace("%LISTS%", listsPrefix, StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilterTCP%", gameFilterTcp, StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilterUDP%", gameFilterUdp, StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilter%", gameFilter, StringComparison.OrdinalIgnoreCase);

        return Regex.Replace(normalized, "\\s+", " ").Trim();
    }

    public void EnsureUserFiles(ZapretInstallation installation)
    {
        Directory.CreateDirectory(installation.ListsPath);
        Directory.CreateDirectory(installation.UtilsPath);

        EnsureFile(Path.Combine(installation.ListsPath, "ipset-exclude-user.txt"), DummyIpValue);
        EnsureFile(Path.Combine(installation.ListsPath, "list-general-user.txt"), DummyUserValue);
        EnsureFile(Path.Combine(installation.ListsPath, "list-exclude-user.txt"), DummyUserValue);
    }

    private static void AppendNormalized(StringBuilder builder, string value)
    {
        var chunk = value.TrimEnd('^').Trim();
        if (chunk.Length == 0)
        {
            return;
        }

        if (builder.Length > 0)
        {
            builder.Append(' ');
        }

        builder.Append(chunk);
    }

    private static void EnsureFile(string path, string content)
    {
        if (!File.Exists(path))
        {
            File.WriteAllText(path, content + Environment.NewLine, Encoding.UTF8);
        }
    }

    private static (string GameFilter, string GameFilterTcp, string GameFilterUdp) GetGameFilterValues(ZapretInstallation installation)
    {
        var settings = new GameModeService().Read(installation);
        return settings.Mode switch
        {
            "all" => (settings.Tcp, settings.Tcp, settings.Udp),
            "tcp" => (settings.Tcp, settings.Tcp, "12"),
            "udp" => (settings.Udp, "12", settings.Udp),
            _ => ("12", "12", "12")
        };
    }
}
