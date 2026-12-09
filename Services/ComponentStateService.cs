using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;
using ZapretManager.Models;

namespace ZapretManager.Services;

internal static class PortableExecutableValidator
{
    public static void ValidateWindowsExecutable(string path, bool requireMatchingOsArchitecture = true)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("Исполняемый файл не найден.", path);
        }

        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 64 || reader.ReadUInt16() != 0x5A4D)
        {
            throw new InvalidDataException("Выбранный файл не является Windows EXE.");
        }

        stream.Position = 0x3C;
        var peOffset = reader.ReadInt32();
        if (peOffset < 64 || peOffset > stream.Length - 6)
        {
            throw new InvalidDataException("Заголовок EXE повреждён.");
        }

        stream.Position = peOffset;
        if (reader.ReadUInt32() != 0x00004550)
        {
            throw new InvalidDataException("Заголовок EXE повреждён.");
        }

        var machine = reader.ReadUInt16();
        if (!requireMatchingOsArchitecture)
        {
            if (machine is not (0x8664 or 0x014C or 0xAA64))
            {
                throw new InvalidDataException("Неподдерживаемая архитектура Windows EXE.");
            }
            return;
        }

        var expectedMachine = RuntimeInformation.OSArchitecture == Architecture.Arm64
            ? (ushort)0xAA64
            : (ushort)0x8664;
        if (machine != expectedMachine)
        {
            throw new InvalidDataException("Архитектура EXE не соответствует архитектуре Windows.");
        }
    }

    public static async Task VerifySha256DigestAsync(string path, string? expectedDigest, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(expectedDigest))
        {
            return;
        }

        var normalized = expectedDigest.Trim();
        if (normalized.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["sha256:".Length..];
        }

        await using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        if (!string.Equals(actual, normalized, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Контрольная сумма SHA-256 файла не совпадает с релизом GitHub.");
        }
    }

    public static string? ReadProductOrFileVersion(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return null;
        }

        var info = FileVersionInfo.GetVersionInfo(executablePath);
        if (!string.IsNullOrWhiteSpace(info.ProductVersion))
        {
            var cleaned = info.ProductVersion.Trim();
            var plus = cleaned.IndexOf('+');
            return plus > 0 ? cleaned[..plus] : cleaned;
        }

        return string.IsNullOrWhiteSpace(info.FileVersion) ? null : info.FileVersion.Trim();
    }
}

internal sealed class ComponentStateService
{
    private const string TgRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly string[] TgAutoStartValueNames = ["TgWsProxy", "TG WS Proxy", "ZapretManager.TgWsProxy"];

    private readonly WindowsServiceManager _serviceManager;
    private readonly ZapretProcessService _processService;

    public ComponentStateService(WindowsServiceManager? serviceManager = null, ZapretProcessService? processService = null)
    {
        _serviceManager = serviceManager ?? new WindowsServiceManager();
        _processService = processService ?? new ZapretProcessService();
    }

    public ZapretStateSnapshot CaptureZapretState(
        ZapretInstallation? installation,
        string? selectedProfileFileName,
        string? activeManualProfileFileName,
        string? lastStartedConfigPath,
        bool requireUnambiguousRunningProfile = false)
    {
        var service = _serviceManager.CaptureRegistrationSnapshot(installation);
        if (installation is null)
        {
            return new ZapretStateSnapshot(
                IsInstalled: false,
                RootPath: null,
                Version: null,
                Generation: null,
                ExecutablePath: null,
                SelectedProfileFileName: null,
                SelectedProfileName: null,
                RuntimeMode: ZapretRuntimeMode.Stopped,
                RunningProfileFileName: null,
                RunningProfileName: null,
                RunningProcessCount: 0,
                Service: service);
        }

        if (service.IsRegistered && !service.IsRunning && !service.IsStopped)
        {
            throw new InvalidOperationException("Служба Zapret находится в переходном состоянии. Дождитесь завершения запуска или остановки.");
        }

        var selectedProfile = FindProfile(installation, selectedProfileFileName);
        var runningCount = _processService.GetRunningProcessCount(installation);

        ZapretRuntimeMode mode;
        ConfigProfile? runningProfile = null;
        if (service.IsRegistered && service.BelongsToInstallation && service.IsRunning)
        {
            mode = ZapretRuntimeMode.Service;
            runningProfile = ResolveServiceProfile(installation, service);
            if (requireUnambiguousRunningProfile && runningProfile is null)
            {
                throw new InvalidOperationException("Не удалось достоверно определить активный профиль службы Zapret.");
            }
        }
        else if (runningCount > 0)
        {
            mode = ZapretRuntimeMode.Manual;
            runningProfile = FindProfile(installation, activeManualProfileFileName)
                ?? FindProfileByPath(installation, lastStartedConfigPath);

            if (requireUnambiguousRunningProfile && runningProfile is null)
            {
                throw new InvalidOperationException(
                    "Обнаружен запущенный вручную процесс Zapret, но активный профиль не удалось достоверно определить. Остановите процесс вручную и повторите операцию.");
            }
        }
        else
        {
            mode = ZapretRuntimeMode.Stopped;
        }

        return new ZapretStateSnapshot(
            IsInstalled: true,
            RootPath: installation.RootPath,
            Version: installation.Version,
            Generation: installation.Engine.Generation,
            ExecutablePath: installation.Engine.ExecutablePath,
            SelectedProfileFileName: selectedProfile?.FileName,
            SelectedProfileName: selectedProfile?.Name,
            RuntimeMode: mode,
            RunningProfileFileName: runningProfile?.FileName,
            RunningProfileName: runningProfile?.Name,
            RunningProcessCount: runningCount,
            Service: service);
    }

    public async Task RestoreZapretRuntimeAsync(
        ZapretInstallation installation,
        ZapretStateSnapshot priorState,
        string? replacementProfileFileName = null,
        CancellationToken cancellationToken = default)
    {
        if (priorState.Service.IsRegistered && priorState.Service.BelongsToInstallation)
        {
            var serviceProfileToken = replacementProfileFileName
                ?? priorState.RunningProfileFileName
                ?? priorState.Service.ProfileToken
                ?? priorState.Service.ProfileName;

            var targetProfile = FindProfile(installation, serviceProfileToken)
                ?? throw new InvalidOperationException("Не удалось найти профиль службы в целевой сборке Zapret.");

            var currentService = _serviceManager.CaptureRegistrationSnapshot(installation);
            var sameRoot = string.Equals(currentService.InstallationRootPath, installation.RootPath, StringComparison.OrdinalIgnoreCase);
            var sameProfile = string.Equals(currentService.ProfileToken, targetProfile.FileName, StringComparison.OrdinalIgnoreCase);

            if (currentService.IsRegistered && currentService.UsesManagerServiceHost && sameRoot && sameProfile)
            {
                if (ServiceMetadataDiffers(currentService, priorState.Service, targetProfile))
                {
                    await _serviceManager.ApplyRegistrationMetadataAsync(targetProfile, priorState.Service);
                }

                if (priorState.Service.IsRunning)
                {
                    if (!currentService.IsRunning || _processService.GetRunningProcessCount(installation) == 0)
                    {
                        await _serviceManager.StartAsync();
                        await _processService.WaitForStateAsync(installation, shouldBeRunning: true, cancellationToken);
                    }
                }
                else if (!currentService.IsStopped)
                {
                    await _serviceManager.StopAsync();
                }
            }
            else
            {
                var hostExecutable = !string.IsNullOrWhiteSpace(priorState.Service.ExecutablePath) &&
                                     File.Exists(priorState.Service.ExecutablePath)
                    ? priorState.Service.ExecutablePath
                    : null;
                await _serviceManager.InstallAsync(
                    installation,
                    targetProfile,
                    serviceHostExecutablePath: hostExecutable,
                    startImmediately: priorState.Service.IsRunning,
                    preservedRegistration: priorState.Service,
                    configureTcpTimestamps: false);
                if (priorState.Service.IsRunning)
                {
                    await _processService.WaitForStateAsync(installation, shouldBeRunning: true, cancellationToken);
                }
            }

            return;
        }

        if (priorState.RuntimeMode == ZapretRuntimeMode.Manual)
        {
            var manualProfileToken = replacementProfileFileName ?? priorState.RunningProfileFileName;
            var targetProfile = FindProfile(installation, manualProfileToken)
                ?? throw new InvalidOperationException("Не удалось найти ранее запущенный профиль в целевой сборке Zapret.");

            // Idempotent: if a process belonging to this installation is already running, do not spawn a duplicate.
            if (_processService.GetRunningProcessCount(installation) == 0)
            {
                await _processService.StartAsync(installation, targetProfile, silentMode: true, cancellationToken);
                await _processService.WaitForStateAsync(installation, shouldBeRunning: true, cancellationToken);
            }
            return;
        }

        // Prior state was Stopped without owned service: never auto-start or auto-install service.
    }

    private static bool ServiceMetadataDiffers(
        ServiceRegistrationSnapshot current,
        ServiceRegistrationSnapshot prior,
        ConfigProfile targetProfile)
    {
        if (prior.StartType is not null && current.StartType != prior.StartType) return true;
        if (current.DelayedAutoStart != prior.DelayedAutoStart) return true;
        if (prior.FailureActionsOnNonCrashFailures is not null &&
            current.FailureActionsOnNonCrashFailures != prior.FailureActionsOnNonCrashFailures) return true;
        if (prior.FailureActions is not null &&
            (current.FailureActions is null || !current.FailureActions.AsSpan().SequenceEqual(prior.FailureActions))) return true;
        if (!string.Equals(current.ProfileName, targetProfile.Name, StringComparison.Ordinal)) return true;
        return false;
    }

    public TgWsProxyStateSnapshot CaptureTgWsProxyState(TgWsProxyService proxyService, string? executablePath)
    {
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            proxyService.SelectedExecutablePath = Path.GetFullPath(executablePath);
        }

        var configPath = proxyService.ConfigPath;
        byte[]? configBackup = File.Exists(configPath) ? File.ReadAllBytes(configPath) : null;
        var autoStartRaw = ReadTgAutoStartCommand(executablePath);
        var isPortable = !string.IsNullOrWhiteSpace(executablePath) &&
            Directory.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executablePath))!, "TgWsProxy_data"));

        return new TgWsProxyStateSnapshot(
            ExecutablePath: string.IsNullOrWhiteSpace(executablePath) ? null : Path.GetFullPath(executablePath),
            InstalledVersion: proxyService.GetInstalledVersion(executablePath),
            IsManaged: proxyService.IsManagedExecutable(executablePath),
            IsPortableMode: isPortable,
            ConfigDirectoryPath: proxyService.ConfigDirectoryPath,
            ConfigPath: configPath,
            ConfigBytesBackup: configBackup,
            HasBackupExecutable: !string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath + ".old"),
            WasRunning: !string.IsNullOrWhiteSpace(executablePath) && proxyService.IsRunning(executablePath),
            AutoStartEnabled: !string.IsNullOrWhiteSpace(executablePath) && proxyService.IsAutoStartEnabled(executablePath),
            AutoStartRawCommand: autoStartRaw);
    }

    public ManagerStateSnapshot CaptureManagerState(
        string executablePath,
        string version,
        bool windowVisible,
        bool startedHidden,
        string settingsDirectory)
    {
        var fullExePath = Path.GetFullPath(executablePath);
        var service = _serviceManager.CaptureRegistrationSnapshot(installation: null, managerExecutablePath: fullExePath);
        var autoStartEnabled = false;
        try
        {
            autoStartEnabled = new StartupRegistrationService().IsEnabled();
        }
        catch
        {
        }

        return new ManagerStateSnapshot(
            ExecutablePath: fullExePath,
            Version: version,
            WindowVisible: windowVisible,
            StartedHidden: startedHidden,
            InTray: !windowVisible,
            AutoStartEnabled: autoStartEnabled,
            SettingsDirectory: Path.GetFullPath(settingsDirectory),
            Service: service);
    }

    internal static ConfigProfile? ResolveServiceProfile(ZapretInstallation installation, ServiceRegistrationSnapshot service)
    {
        return FindProfile(installation, service.ProfileToken)
            ?? FindProfile(installation, service.ProfileName);
    }

    internal static ConfigProfile? FindProfile(ZapretInstallation installation, string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        return installation.Profiles.FirstOrDefault(profile =>
            string.Equals(profile.FileName, token, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(profile.Name, token, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(profile.FilePath, token, StringComparison.OrdinalIgnoreCase));
    }

    private static ConfigProfile? FindProfileByPath(ZapretInstallation installation, string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        return installation.Profiles.FirstOrDefault(profile =>
            string.Equals(profile.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ReadTgAutoStartCommand(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(TgRunKeyPath, writable: false);
            if (key is null)
            {
                return null;
            }

            foreach (var name in TgAutoStartValueNames)
            {
                var value = key.GetValue(name) as string;
                if (TgWsProxyService.IsAutoStartCommand(value, executablePath))
                {
                    return value?.Trim();
                }
            }
        }
        catch
        {
        }

        return null;
    }
}
