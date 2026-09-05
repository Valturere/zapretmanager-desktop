using Microsoft.Win32;

namespace ZapretManager.Services;

public static class InstallationPathDiagnostics
{
    public static bool ContainsCyrillic(string path) => path.Any(c => c is >= 'А' and <= 'я' or 'Ё' or 'ё');

    public static bool IsInsideOneDrive(string path, IEnumerable<string> roots)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return roots.Where(root => !string.IsNullOrWhiteSpace(root)).Any(root =>
        {
            var candidate = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(candidate + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        });
    }

    public static IEnumerable<string> GetOneDriveRoots()
    {
        var roots = new List<string>();
        foreach (var name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) roots.Add(value);
        }
        try
        {
            using var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
            if (accounts is not null)
                foreach (var name in accounts.GetSubKeyNames())
                {
                    using var account = accounts.OpenSubKey(name);
                    if (account?.GetValue("UserFolder") is string folder && !string.IsNullOrWhiteSpace(folder)) roots.Add(folder);
                }
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
        return roots;
    }
}
