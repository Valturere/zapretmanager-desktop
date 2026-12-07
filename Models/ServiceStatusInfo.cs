namespace ZapretManager.Models;

public sealed class ServiceStatusInfo
{
    public bool IsInstalled { get; init; }
    public bool IsRunning { get; init; }
    public bool IsStopped { get; init; } = true;
    public string? ProfileName { get; init; }
    public string? ExecutablePath { get; init; }
    public string? InstallationRootPath { get; init; }
    public string? ProfileToken { get; init; }

    public bool BelongsTo(ZapretInstallation? installation) =>
        installation is not null && IsInstalled &&
        (string.Equals(InstallationRootPath, installation.RootPath, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(ExecutablePath, installation.Engine.ExecutablePath, StringComparison.OrdinalIgnoreCase));
}
