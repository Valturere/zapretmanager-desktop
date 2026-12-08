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

    public InstallationValidationReport ValidateInstallation(string rootPath)
    {
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return new InstallationValidationReport(InstallationValidationKind.NotFound, null, ["Папка Zapret не найдена."]);
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var serviceBatPath = Path.Combine(fullRoot, "service.bat");
        if (!File.Exists(serviceBatPath))
        {
            return new InstallationValidationReport(InstallationValidationKind.NotFound, null, ["Не найдена папка Zapret с файлом service.bat."]);
        }

        var binPath = Path.Combine(fullRoot, "bin");
        var first = Path.Combine(binPath, ZapretEngine.FirstGenerationExecutable);
        var second = Path.Combine(binPath, ZapretEngine.SecondGenerationExecutable);
        var hasFirst = File.Exists(first);
        var hasSecond = File.Exists(second);

        if (hasFirst && hasSecond)
        {
            return new InstallationValidationReport(
                InstallationValidationKind.MixedGeneration,
                null,
                ["В папке bin найдены одновременно winws.exe и winws2.exe. Смешанная установка не поддерживается."]);
        }

        if (!hasFirst && !hasSecond)
        {
            return new InstallationValidationReport(
                InstallationValidationKind.Incomplete,
                null,
                ["В папке bin отсутствуют winws.exe и winws2.exe."]);
        }

        var enginePath = hasSecond ? second : first;
        if (!HasPeMagic(enginePath))
        {
            issues.Add($"Исполняемый файл ядра {Path.GetFileName(enginePath)} повреждён или пуст.");
        }

        var luaDir = Path.Combine(fullRoot, "lua");
        if (hasFirst && File.Exists(Path.Combine(luaDir, "zapret-antidpi.lua")))
        {
            return new InstallationValidationReport(
                InstallationValidationKind.MixedGeneration,
                null,
                ["В установке первого поколения (winws.exe) обнаружены Lua-библиотеки Zapret 2."]);
        }

        if (hasSecond)
        {
            if (!Directory.Exists(luaDir))
            {
                issues.Add("В установке с winws2.exe отсутствует папка lua.");
            }
            else
            {
                foreach (var requiredLua in new[] { "zapret-lib.lua", "zapret-antidpi.lua" })
                {
                    var luaFile = Path.Combine(luaDir, requiredLua);
                    if (!File.Exists(luaFile) || new FileInfo(luaFile).Length == 0)
                    {
                        issues.Add($"В папке lua отсутствует обязательный файл {requiredLua}.");
                    }
                }
            }
        }

        var winDivertDll = Path.Combine(binPath, "WinDivert.dll");
        var hasWinDivertSys = File.Exists(Path.Combine(binPath, "WinDivert64.sys")) ||
                              File.Exists(Path.Combine(binPath, "WinDivert32.sys"));
        var cygwinDll = Path.Combine(binPath, "cygwin1.dll");
        if (!File.Exists(winDivertDll)) issues.Add("В папке bin отсутствует WinDivert.dll.");
        if (!hasWinDivertSys) issues.Add("В папке bin отсутствует драйвер WinDivert64.sys / WinDivert32.sys.");
        if (!File.Exists(cygwinDll)) issues.Add("В папке bin отсутствует cygwin1.dll.");

        if (!Directory.Exists(Path.Combine(fullRoot, "lists"))) issues.Add("Отсутствует папка lists.");
        if (!Directory.Exists(Path.Combine(fullRoot, "utils"))) issues.Add("Отсутствует папка utils.");

        var serviceBytes = File.ReadAllBytes(serviceBatPath);
        if (serviceBytes.Length == 0 || serviceBytes.Contains((byte)0))
        {
            return new InstallationValidationReport(
                InstallationValidationKind.CorruptedProfile,
                null,
                ["Файл service.bat пуст или повреждён."]);
        }

        var installation = TryLoad(fullRoot, out var loadError);
        if (installation is null)
        {
            return new InstallationValidationReport(
                InstallationValidationKind.Incomplete,
                null,
                [loadError ?? "Не удалось загрузить установку Zapret."]);
        }

        var parsedVersion = ReleaseVersion.Parse(installation.Version);
        if (parsedVersion is null || parsedVersion.Core.Major is not (1 or 2))
        {
            return new InstallationValidationReport(
                InstallationValidationKind.UnsupportedHistorical,
                installation,
                [$"Версия сборки ({installation.Version}) не относится к поддерживаемым релизам Flowseal 1.x/2.x."]);
        }

        if (installation.Profiles.Count == 0)
        {
            issues.Add("В папке сборки не найдено ни одного BAT-профиля стратегий.");
        }

        if (issues.Count > 0)
        {
            return new InstallationValidationReport(InstallationValidationKind.Incomplete, installation, issues);
        }

        var corruptedProfiles = new List<string>();
        var expectedExe = installation.Engine.ExecutableName;
        var forbiddenExe = installation.Engine.Generation == 2
            ? ZapretEngine.FirstGenerationExecutable
            : ZapretEngine.SecondGenerationExecutable;

        foreach (var profile in installation.Profiles)
        {
            try
            {
                var raw = File.ReadAllBytes(profile.FilePath);
                if (raw.Length == 0 || raw.Contains((byte)0))
                {
                    corruptedProfiles.Add($"Профиль {profile.FileName} пуст или повреждён.");
                    continue;
                }

                var text = File.ReadAllText(profile.FilePath);
                var referencesExpected = text.Contains(expectedExe, StringComparison.OrdinalIgnoreCase);
                var referencesForbidden = text.Contains(forbiddenExe, StringComparison.OrdinalIgnoreCase);
                if (referencesForbidden && !referencesExpected)
                {
                    corruptedProfiles.Add($"Профиль {profile.FileName} обращается к {forbiddenExe} вместо {expectedExe}.");
                }
            }
            catch (IOException)
            {
                corruptedProfiles.Add($"Не удалось прочитать профиль {profile.FileName}.");
            }
        }

        if (corruptedProfiles.Count > 0)
        {
            return new InstallationValidationReport(InstallationValidationKind.CorruptedProfile, installation, corruptedProfiles);
        }

        return new InstallationValidationReport(InstallationValidationKind.Compatible, installation, []);
    }

    private static bool HasPeMagic(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            if (stream.Length < 64) return false;
            return stream.ReadByte() == 'M' && stream.ReadByte() == 'Z';
        }
        catch
        {
            return false;
        }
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
            var luaDir = Path.Combine(rootPath, "lua");
            if (Directory.Exists(luaDir) && Directory.EnumerateFiles(luaDir, "*.lua", SearchOption.TopDirectoryOnly).Any())
            {
                return second;
            }
            error = "В установке с winws2.exe отсутствует папка lua или обязательные Lua-файлы.";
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
