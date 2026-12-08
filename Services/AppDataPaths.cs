namespace ZapretManager.Services;

internal static class AppDataPaths
{
    internal const string AppDataOverrideEnvironmentVariable = "ZAPRETMANAGER_APPDATA_ROOT";

    public static string GetRoot()
    {
        var overridden = Environment.GetEnvironmentVariable(AppDataOverrideEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            var trimmed = overridden.Trim();
            if (Path.IsPathFullyQualified(trimmed))
            {
                return Path.GetFullPath(trimmed);
            }
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZapretManager");
    }

    public static string GetManagerUpdateDirectory(string? appDataRoot = null)
        => Path.Combine(appDataRoot ?? GetRoot(), "ManagerUpdate");

    public static string GetPreviousVersionsDirectory(string? appDataRoot = null)
        => Path.Combine(appDataRoot ?? GetRoot(), "PreviousVersions");

    public static string GetManagedComponentsDirectory(string? appDataRoot = null)
        => Path.Combine(appDataRoot ?? GetRoot(), "Components");

    public static string GetManagedZapretDirectory(string? appDataRoot = null)
        => Path.Combine(GetManagedComponentsDirectory(appDataRoot), "Zapret");

    public static string GetManagedTgWsProxyDirectory(string? appDataRoot = null)
        => Path.Combine(GetManagedComponentsDirectory(appDataRoot), "TgWsProxy");

    public static string GetPreservedUserDataDirectory(string? appDataRoot = null)
        => Path.Combine(appDataRoot ?? GetRoot(), "preserved-user-data");

    public static string GetTempWorkDirectory()
        => Path.Combine(Path.GetTempPath(), "ZapretManager");
}
