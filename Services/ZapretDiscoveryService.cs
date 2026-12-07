using System.Text.RegularExpressions;
using ZapretManager.Models;

namespace ZapretManager.Services;

public sealed class ZapretDiscoveryService
{
    public ZapretInstallation? Discover(string startDirectory)
    {
        foreach (var candidate in EnumerateSearchRoots(startDirectory))
        {
            var installation = TryLoad(candidate);
            if (installation is not null)
            {
                return installation;
            }
        }

        return null;
    }

    public ZapretInstallation? DiscoverQuick(string startDirectory)
    {
        foreach (var candidate in EnumerateQuickSearchRoots(startDirectory))
        {
            var installation = TryLoad(candidate);
            if (installation is not null)
            {
                return installation;
            }
        }

        return null;
    }

    public ZapretInstallation? TryLoad(string rootPath)
        => TryLoad(rootPath, out _);

    public ZapretInstallation? TryLoad(string rootPath, out string? error)
    {
        var executable = ResolveExecutable(rootPath, out error);
        if (executable is null)
        {
            return null;
        }

        rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var binPath = Path.Combine(rootPath, "bin");
        var listsPath = Path.Combine(rootPath, "lists");
        var utilsPath = Path.Combine(rootPath, "utils");
        var serviceBatPath = Path.Combine(rootPath, "service.bat");
        var serviceLines = File.ReadAllLines(serviceBatPath);
        var luaPath = Path.GetFileName(executable) == ZapretEngine.SecondGenerationExecutable
            ? Path.Combine(rootPath, "lua")
            : null;

        var profiles = Directory
            .GetFiles(rootPath, "*.bat", SearchOption.TopDirectoryOnly)
            .Where(path => !Path.GetFileName(path).StartsWith("service", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => BuildNaturalSortKey(Path.GetFileName(path)))
            .Select(path => new ConfigProfile(Path.GetFileNameWithoutExtension(path), path))
            .ToArray();

        return new ZapretInstallation
        {
            RootPath = rootPath,
            BinPath = binPath,
            ListsPath = listsPath,
            UtilsPath = utilsPath,
            ServiceBatPath = serviceBatPath,
            Version = ReadLocalVersion(serviceLines),
            Engine = new ZapretEngine(
                executable, luaPath,
                serviceLines.Any(line => line.Trim().Equals(":validate_game_filter_range", StringComparison.OrdinalIgnoreCase)),
                serviceLines.Any(line => line.Trim().Equals(":youtube_ws_status", StringComparison.OrdinalIgnoreCase))),
            Profiles = profiles
        };
    }

    internal static string? ResolveExecutable(string rootPath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath) ||
            !File.Exists(Path.Combine(rootPath, "service.bat")))
        {
            error = "Не найдена папка Zapret с файлом service.bat.";
            return null;
        }

        var first = Path.Combine(Path.GetFullPath(rootPath), "bin", ZapretEngine.FirstGenerationExecutable);
        var second = Path.Combine(Path.GetFullPath(rootPath), "bin", ZapretEngine.SecondGenerationExecutable);
        var hasFirst = File.Exists(first);
        var hasSecond = File.Exists(second);
        if (hasFirst && hasSecond)
        {
            error = "В папке bin найдены winws.exe и winws2.exe. Укажите установку с одним ядром.";
            return null;
        }

        if (hasSecond)
        {
            if (Directory.Exists(Path.Combine(rootPath, "lua")))
            {
                return second;
            }
            error = "В установке с winws2.exe отсутствует папка lua.";
            return null;
        }

        if (hasFirst)
        {
            return first;
        }
        error = "В папке bin отсутствуют winws.exe и winws2.exe.";
        return null;
    }

    private static IEnumerable<string> EnumerateSearchRoots(string startDirectory)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return;
            }

            var fullPath = Path.GetFullPath(path);
            if (seen.Add(fullPath))
            {
                result.Add(fullPath);
            }
        }

        AddPath(startDirectory);
        AddPath(AppContext.BaseDirectory);
        AddPath(Path.GetDirectoryName(AppContext.BaseDirectory));
        AddPath(Directory.GetCurrentDirectory());
        AddPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        AddPath(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddPath(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AddPath(userProfile);
        AddPath(Path.Combine(userProfile, "Downloads"));

        foreach (var root in result.ToArray())
        {
            foreach (var child in SafeEnumerateDirectories(root))
            {
                AddPath(child);

                if (LooksPromising(child))
                {
                    foreach (var grandChild in SafeEnumerateDirectories(child))
                    {
                        AddPath(grandChild);
                    }
                }
            }
        }

        return result;
    }

    private static IEnumerable<string> EnumerateQuickSearchRoots(string startDirectory)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return;
            }

            var fullPath = Path.GetFullPath(path);
            if (seen.Add(fullPath))
            {
                result.Add(fullPath);
            }
        }

        foreach (var path in EnumerateSearchRoots(startDirectory))
        {
            AddPath(path);
        }

        foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.IsReady && drive.DriveType == DriveType.Fixed))
        {
            AddPath(drive.RootDirectory.FullName);
        }

        foreach (var root in result.ToArray())
        {
            foreach (var child in SafeEnumerateDirectories(root))
            {
                AddPath(child);

                var deepScan = LooksPromising(child)
                               || string.Equals(root, Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase)
                               || root.Contains("Desktop", StringComparison.OrdinalIgnoreCase)
                               || root.Contains("Downloads", StringComparison.OrdinalIgnoreCase)
                               || root.Contains("Documents", StringComparison.OrdinalIgnoreCase);

                if (!deepScan)
                {
                    continue;
                }

                foreach (var grandChild in SafeEnumerateDirectories(child))
                {
                    AddPath(grandChild);

                    if (!LooksPromising(grandChild))
                    {
                        continue;
                    }

                    foreach (var greatGrandChild in SafeEnumerateDirectories(grandChild))
                    {
                        AddPath(greatGrandChild);
                    }
                }
            }
        }

        return result;
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root);
        }
        catch
        {
            return [];
        }
    }

    private static bool LooksPromising(string path)
    {
        var name = Path.GetFileName(path);
        return name.Contains("zapret", StringComparison.OrdinalIgnoreCase)
               || name.Contains("discord", StringComparison.OrdinalIgnoreCase)
               || name.Contains("youtube", StringComparison.OrdinalIgnoreCase)
               || name.Contains("dpi", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadLocalVersion(IEnumerable<string> serviceLines)
    {
        foreach (var line in serviceLines)
        {
            var assignment = Regex.Match(line, """^\s*@?set\s+"?LOCAL_VERSION\s*=\s*(?<version>[^"\s]+)"?\s*$""",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (assignment.Success)
            {
                return assignment.Groups["version"].Value;
            }
        }

        return "unknown";
    }

    private static string BuildNaturalSortKey(string fileName)
    {
        return Regex.Replace(fileName, "(\\d+)", match => match.Value.PadLeft(8, '0'));
    }
}
