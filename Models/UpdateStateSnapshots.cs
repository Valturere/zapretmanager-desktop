using ZapretManager.Services;

namespace ZapretManager.Models;

public enum ZapretRuntimeMode
{
    Stopped,
    Manual,
    Service
}

public sealed record ServiceRegistrationSnapshot(
    bool IsRegistered,
    bool IsRunning,
    bool IsStopped,
    bool BelongsToInstallation,
    bool UsesManagerServiceHost,
    bool IsForeignService,
    string? ImagePath,
    string? ExecutablePath,
    string? InstallationRootPath,
    string? ProfileToken,
    string? ProfileName,
    int? StartType,
    bool DelayedAutoStart,
    byte[]? FailureActions,
    int? FailureActionsOnNonCrashFailures,
    string? Description)
{
    public static ServiceRegistrationSnapshot NotInstalled { get; } = new(
        IsRegistered: false,
        IsRunning: false,
        IsStopped: true,
        BelongsToInstallation: false,
        UsesManagerServiceHost: false,
        IsForeignService: false,
        ImagePath: null,
        ExecutablePath: null,
        InstallationRootPath: null,
        ProfileToken: null,
        ProfileName: null,
        StartType: null,
        DelayedAutoStart: false,
        FailureActions: null,
        FailureActionsOnNonCrashFailures: null,
        Description: null);
}

public sealed record ZapretStateSnapshot(
    bool IsInstalled,
    string? RootPath,
    string? Version,
    int? Generation,
    string? ExecutablePath,
    string? SelectedProfileFileName,
    string? SelectedProfileName,
    ZapretRuntimeMode RuntimeMode,
    string? RunningProfileFileName,
    string? RunningProfileName,
    int RunningProcessCount,
    ServiceRegistrationSnapshot Service);

public sealed record TgWsProxyStateSnapshot(
    string? ExecutablePath,
    string? InstalledVersion,
    bool IsManaged,
    bool IsPortableMode,
    string ConfigDirectoryPath,
    string ConfigPath,
    byte[]? ConfigBytesBackup,
    bool HasBackupExecutable,
    bool WasRunning,
    bool AutoStartEnabled,
    string? AutoStartRawCommand);

public sealed record ManagerStateSnapshot(
    string ExecutablePath,
    string Version,
    bool WindowVisible,
    bool StartedHidden,
    bool InTray,
    bool AutoStartEnabled,
    string SettingsDirectory,
    ServiceRegistrationSnapshot Service);

public sealed record UpdateAckContext(
    string TransactionId,
    string AckFilePath,
    bool StartedHidden);

public sealed record ManagerUpdateTransaction(
    string TransactionId,
    string ExpectedVersion,
    string SourceExecutablePath,
    string TargetExecutablePath,
    string BackupExecutablePath,
    string SettingsDirectory,
    string? SettingsBackupPath,
    string AckFilePath,
    string LogPath,
    bool RestoreHiddenInTray,
    bool ServiceInstalled,
    bool ServiceBelongsToTargetExecutable,
    bool ServiceWasRunning,
    string ServiceName,
    DateTimeOffset CreatedAtUtc);

public sealed class MissingActiveProfileException(
    string missingProfileFileName,
    string missingProfileName,
    string targetVersion,
    IReadOnlyList<string> availableProfiles)
    : InvalidOperationException(
        $"Активный профиль «{missingProfileName}» ({missingProfileFileName}) отсутствует в Zapret {targetVersion}. Выберите профиль новой сборки для продолжения или отмените операцию.")
{
    public string MissingProfileFileName { get; } = missingProfileFileName;
    public string MissingProfileName { get; } = missingProfileName;
    public string TargetVersion { get; } = targetVersion;
    public IReadOnlyList<string> AvailableProfiles { get; } = availableProfiles;
}

public enum InstallationValidationKind
{
    Compatible,
    NotFound,
    Incomplete,
    MixedGeneration,
    CorruptedProfile,
    UnsupportedHistorical
}

public sealed record InstallationValidationReport(
    InstallationValidationKind Kind,
    ZapretInstallation? Installation,
    IReadOnlyList<string> Issues)
{
    public bool IsCompatible => Kind == InstallationValidationKind.Compatible && Installation is not null;
    public string PrimaryMessage => Issues.Count > 0 ? Issues[0] : "Сборка Zapret прошла проверку.";
}
