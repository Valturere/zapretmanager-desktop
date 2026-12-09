using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using ZapretManager.Models;
using ZapretManager.Services;

namespace ZapretManager.Desktop;

internal sealed partial class DesktopSession
{
    private async Task ChangeComponentAsync(ComponentChange request, CancellationToken token)
    {
        EnsureLiveOperation();
        _ = settingsService.LoadForMigration();
        if (request.Path is not null)
        {
            throw new ArgumentException("Прямая передача пути компонента запрещена.");
        }

        if (request.Id == "manager")
        {
            await HandleManagerComponentActionAsync(request.Action, token);
            return;
        }

        if (request.Id != "telegram")
        {
            throw new ArgumentException("Недопустимый компонент.");
        }

        var proxy = CreateTgWsProxyService();
        var executable = proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);

        if (request.Action == "attach")
        {
            var picker = new OpenFileDialog
            {
                Title = "Выберите установленный TgWsProxy.exe",
                Filter = "TG WS Proxy|TgWsProxy.exe;TgWsProxy_windows.exe;TgWsProxy_windows_arm64.exe",
                CheckFileExists = true
            };
            if (picker.ShowDialog() != true) return;
            var name = Path.GetFileName(picker.FileName);
            if (!new[] { "TgWsProxy.exe", "TgWsProxy_windows.exe", "TgWsProxy_windows_arm64.exe" }.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Выберите исполняемый файл TG WS Proxy.");
            executable = picker.FileName;
            PortableExecutableValidator.ValidateWindowsExecutable(executable);
            _settings.LastTgWsProxyExecutablePath = executable;
            settingsService.SaveMigrated(_settings);
            Log("Компонент TG WS Proxy подключён.");
            return;
        }

        if (request.Action == "discover")
        {
            var found = proxy.ResolveExecutablePath(null)
                ?? throw new InvalidOperationException("TG WS Proxy не найден автоматически. Выберите EXE вручную или установите его.");
            PortableExecutableValidator.ValidateWindowsExecutable(found);
            _settings.LastTgWsProxyExecutablePath = found;
            settingsService.SaveMigrated(_settings);
            Log($"Найден TG WS Proxy: {found}.");
            PushNotice("TG WS Proxy найден и подключён.", "ok");
            return;
        }

        if (request.Action == "remove")
        {
            await DeleteTgWsProxyAsync(proxy, executable, token);
            return;
        }

        var priorState = _stateService.CaptureTgWsProxyState(proxy, executable);
        string staged;
        if (request.Action == "rollback")
        {
            if (executable is null || !File.Exists(executable + ".old"))
                throw new InvalidOperationException("Резервная копия TG WS Proxy отсутствует.");
            var tempDir = Path.Combine(AppDataPaths.GetTempWorkDirectory(), $"tg-rollback-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            staged = Path.Combine(tempDir, "TgWsProxy.rollback.exe");
            File.Copy(executable + ".old", staged, overwrite: true);
        }
        else if (request.Action is "install" or "update" or "reinstall")
        {
            var installedVersion = proxy.GetInstalledVersion(executable);
            var release = await proxy.GetReleaseInfoAsync(installedVersion, token);
            if (string.IsNullOrWhiteSpace(release.DownloadUrl))
                throw new InvalidOperationException("Подходящий релиз TG WS Proxy для Windows не найден.");
            if (request.Action == "update" && (executable is null || !release.IsUpdateAvailable) ||
                request.Action == "reinstall" && release.LatestVersion != installedVersion)
                throw new InvalidOperationException("Выбранное действие не соответствует доступной версии TG WS Proxy.");
            staged = await proxy.DownloadReleaseAsync(release.DownloadUrl, release.LatestVersion, token, release.DownloadDigest);
            var nowUtc = GetUtcNow();
            _updateState = _updateState with
            {
                Telegram = new ComponentUpdateCacheEntry(
                    AvailableVersion: release.LatestVersion,
                    CandidateCompatible: !string.IsNullOrWhiteSpace(release.DownloadUrl),
                    LastAttemptUtc: nowUtc,
                    LastSuccessUtc: nowUtc,
                    LastError: null,
                    DownloadUrl: release.DownloadUrl,
                    DownloadDigest: release.DownloadDigest)
            };
            _updateCache.Save(_updateState);
        }
        else
        {
            throw new ArgumentException("Недопустимое действие TG WS Proxy.");
        }

        var target = proxy.GetInstallTargetPath(executable);
        var stagingFolder = Path.GetDirectoryName(staged);
        try
        {
            await proxy.TransactionalReplaceOrRollbackAsync(staged, target, priorState, validatePe: true, token);
            executable = target;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(stagingFolder) &&
                StorageCleanupService.IsWithinDirectory(stagingFolder, AppDataPaths.GetTempWorkDirectory()))
            {
                StorageCleanupService.TryDeleteDirectoryWithin(stagingFolder, AppDataPaths.GetTempWorkDirectory());
            }
            else if (File.Exists(staged))
            {
                File.Delete(staged);
            }
        }

        UpdateSettings(s => s.LastTgWsProxyExecutablePath = executable);
        InvalidateTelegramCache();
        var verb = request.Action switch
        {
            "rollback" => "откачен к резервной версии",
            "update" => "обновлён",
            "reinstall" => "переустановлен",
            _ => "установлен"
        };
        Log($"TG WS Proxy {verb}.");
        PushNotice($"TG WS Proxy {verb}.", "ok");
    }

    private async Task HandleManagerComponentActionAsync(string action, CancellationToken token)
    {
        var currentExecutable = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(currentExecutable) || !File.Exists(currentExecutable))
        {
            throw new InvalidOperationException("Не удалось определить текущий файл ZapretManager.exe.");
        }

        if (action == "update")
        {
            var currentVersion = GetManagerDisplayVersion();
            var cachedManager = _updateState.Manager;
            ManagerUpdateInfo info;
            if (cachedManager is { CandidateCompatible: true, AvailableVersion: not null, DownloadUrl: not null } &&
                ReleaseVersion.IsNewer(cachedManager.AvailableVersion, currentVersion))
            {
                info = new ManagerUpdateInfo
                {
                    CurrentVersion = currentVersion,
                    LatestVersion = cachedManager.AvailableVersion,
                    IsUpdateAvailable = true,
                    DownloadUrl = cachedManager.DownloadUrl,
                    DownloadDigest = cachedManager.DownloadDigest,
                    AssetFileName = cachedManager.AssetFileName ?? "ZapretManager.exe"
                };
            }
            else
            {
                info = ManagerUpdateFetcher is not null
                    ? await ManagerUpdateFetcher(currentVersion, token)
                    : await _managerUpdates.GetUpdateInfoAsync(currentVersion, token);
                var nowUtc = GetUtcNow();
                _updateState = _updateState with
                {
                    Manager = new ComponentUpdateCacheEntry(
                        AvailableVersion: info.LatestVersion,
                        CandidateCompatible: !string.IsNullOrWhiteSpace(info.DownloadUrl),
                        LastAttemptUtc: nowUtc,
                        LastSuccessUtc: nowUtc,
                        LastError: null,
                        DownloadUrl: info.DownloadUrl,
                        DownloadDigest: info.DownloadDigest,
                        AssetFileName: info.AssetFileName)
                };
                _updateCache.Save(_updateState);
            }

            if (!info.IsUpdateAvailable || string.IsNullOrWhiteSpace(info.DownloadUrl))
            {
                throw new InvalidOperationException("Более новая версия ZapretManager сейчас недоступна.");
            }

            var stagedPath = await _managerUpdates.DownloadAndVerifyUpdateAsync(
                info.DownloadUrl,
                info.AssetFileName,
                info.LatestVersion,
                info.DownloadDigest,
                verifyVersionMatch: true,
                cancellationToken: token);

            try
            {
                if (PrepareForShutdownAsync is not null)
                {
                    var readyToExit = await PrepareForShutdownAsync("selfUpdate", token);
                    if (!readyToExit)
                    {
                        throw new OperationCanceledException("Обновление отменено: не удалось завершить сохранение настроек или выход не подтверждён.");
                    }
                }

                var visible = IsWindowVisibleProvider?.Invoke() ?? true;
                var managerState = _stateService.CaptureManagerState(
                    currentExecutable,
                    currentVersion,
                    windowVisible: visible,
                    startedHidden: !visible,
                    settingsDirectory: settingsService.SettingsDirectory);

                await _managerUpdates.LaunchTransactionalUpdateAsync(
                    stagedPath,
                    currentExecutable,
                    Environment.ProcessId,
                    info.LatestVersion,
                    settingsService.SettingsDirectory,
                    restoreHiddenInTray: !visible,
                    serviceSnapshot: managerState.Service,
                    isolatedSettingsDirectory: isolated ? settingsService.SettingsDirectory : null,
                    cancellationToken: token);
            }
            catch
            {
                TryCleanupStagedManagerUpdate(stagedPath);
                throw;
            }

            Log($"Запущено обновление ZapretManager до {info.LatestVersion}.");
            ShutdownRequested?.Invoke();
            return;
        }

        if (action == "remove")
        {
            await UninstallZapretManagerAsync(currentExecutable, token);
            return;
        }

        throw new ArgumentException("Недопустимая операция для ZapretManager.");
    }

    private void TryCleanupStagedManagerUpdate(string stagedPath)
    {
        try
        {
            var stagingDir = Path.GetDirectoryName(stagedPath);
            var updateDir = AppDataPaths.GetManagerUpdateDirectory(isolated ? settingsService.SettingsDirectory : null);
            if (!string.IsNullOrWhiteSpace(stagingDir) &&
                StorageCleanupService.IsWithinDirectory(stagingDir, updateDir))
            {
                StorageCleanupService.TryDeleteDirectoryWithin(stagingDir, updateDir);
            }
            else if (File.Exists(stagedPath))
            {
                File.Delete(stagedPath);
            }
        }
        catch
        {
        }
    }

    private async Task UninstallZapretManagerAsync(string currentExecutable, CancellationToken token)
    {
        if (PrepareForShutdownAsync is not null)
        {
            var readyToExit = await PrepareForShutdownAsync("uninstall", token);
            if (!readyToExit)
            {
                throw new OperationCanceledException("Удаление отменено: не удалось завершить сохранение настроек или выход не подтверждён.");
            }
        }

        try
        {
            new StartupRegistrationService().SetEnabled(false);
        }
        catch
        {
        }

        var extraPaths = new List<string>();
        if (_installation is not null)
        {
            if (OwnsService(_installation, _services.GetStatus()))
            {
                await _services.RemoveAsync();
            }

            await _processes.StopCheckUpdatesShellsAsync(_installation);
            await _processes.StopAsync(_installation);
            if (Directory.Exists(_installation.RootPath))
            {
                try
                {
                    UpdateService.InspectInstallationOwnership(_installation.RootPath);
                    extraPaths.Add(_installation.RootPath);
                }
                catch
                {
                    // Do not schedule deletion of a Zapret folder containing foreign user files.
                }
            }
        }

        var proxy = CreateTgWsProxyService();
        var tgExe = proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
        if (!string.IsNullOrWhiteSpace(tgExe))
        {
            if (proxy.IsRunning(tgExe))
            {
                proxy.Stop(tgExe, TimeSpan.FromSeconds(6));
            }

            try { proxy.SetAutoStartEnabled(tgExe, false); } catch { }
            if (proxy.IsManagedExecutable(tgExe) && Directory.Exists(proxy.ManagedComponentDirectoryPath))
            {
                extraPaths.Add(proxy.ManagedComponentDirectoryPath);
            }
        }

        try { await _maintenance.RemoveManagedHostsBlockAsync(token); } catch { }

        await new ProgramRemovalService().LaunchPreparedRemovalAsync(
            currentExecutable,
            Environment.ProcessId,
            WindowsServiceManager.ServiceName,
            extraPaths,
            token);

        ShutdownRequested?.Invoke();
    }

    private async Task DeleteTgWsProxyAsync(TgWsProxyService proxy, string? executable, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(executable))
        {
            proxy.SelectedExecutablePath = executable;
            if (proxy.IsRunning(executable))
            {
                proxy.Stop(executable, TimeSpan.FromSeconds(6));
                await Task.Delay(350, token);
            }

            try { proxy.SetAutoStartEnabled(executable, enabled: false); } catch { }

            if (File.Exists(executable)) File.Delete(executable);
            if (File.Exists(executable + ".old")) File.Delete(executable + ".old");

            if (proxy.IsManagedExecutable(executable) && Directory.Exists(proxy.ManagedComponentDirectoryPath))
            {
                StorageCleanupService.TryDeleteDirectoryWithin(
                    proxy.ManagedComponentDirectoryPath,
                    AppDataPaths.GetManagedComponentsDirectory(isolated ? settingsService.SettingsDirectory : null));
            }
        }

        if (Directory.Exists(proxy.ConfigDirectoryPath) &&
            !StorageCleanupService.IsReparsePoint(proxy.ConfigDirectoryPath))
        {
            var configParent = Directory.GetParent(proxy.ConfigDirectoryPath)?.FullName;
            if (!string.IsNullOrWhiteSpace(configParent))
            {
                StorageCleanupService.TryDeleteDirectoryWithin(proxy.ConfigDirectoryPath, configParent);
            }
        }

        UpdateSettings(s => s.LastTgWsProxyExecutablePath = null);
        InvalidateTelegramCache();
        _updateState = _updateState with { Telegram = null };
        _updateCache.Save(_updateState);
        Log("TG WS Proxy удалён.");
        PushNotice("TG WS Proxy удалён. Автозапуск и конфиг очищены.", "ok");
    }

    private object SaveTelegram(TelegramSettings update)
    {
        EnsureLiveOperation();
        var proxy = CreateTgWsProxyService();
        var executable = proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
        if (executable is null)
        {
            // Even when TG WS Proxy is not installed yet, persist the auto-check preference cleanly.
            UpdateSettings(s => s.TgWsProxyAutoCheckUpdatesEnabled = update.CheckUpdates);
            return new { restartRequired = false };
        }

        proxy.SelectedExecutablePath = executable;
        var runtimeConfigChanged = ApplyTelegramSettings(proxy, executable, update, preserveExistingValidSecret: false);
        InvalidateTelegramCache();
        var restartRequired = runtimeConfigChanged && proxy.IsRunning(executable);
        if (restartRequired) _telegramRestartRequired = true;
        Log(restartRequired
            ? "Настройки TG WS Proxy сохранены. Для применения перезапустите прокси."
            : "Настройки TG WS Proxy сохранены.");
        return new { restartRequired };
    }

    private bool ApplyTelegramSettings(
        TgWsProxyService proxy,
        string executable,
        TelegramSettings update,
        bool preserveExistingValidSecret)
    {
        var existing = proxy.ReadConfig(migrate: false);
        var beforeFingerprint = BuildTelegramRuntimeFingerprint(existing);
        var secret = update.Secret?.Trim() ?? string.Empty;
        if (preserveExistingValidSecret &&
            existing.Secret.Length == 32 &&
            existing.Secret.All(Uri.IsHexDigit))
        {
            secret = existing.Secret;
        }
        else if (preserveExistingValidSecret && (secret.Length != 32 || !secret.All(Uri.IsHexDigit)))
        {
            secret = proxy.GenerateSecret();
        }

        if (string.IsNullOrWhiteSpace(update.Host) || Uri.CheckHostName(update.Host) == UriHostNameType.Unknown ||
            secret.Length != 32 || !secret.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("Укажите допустимый хост и 32 шестнадцатеричных символа Secret.");
        }

        existing.Host = update.Host.Trim();
        existing.Port = ParseInteger(update.Port, 1, 65535);
        existing.Secret = secret;
        existing.DcIpRules = (update.Datacenters ?? string.Empty)
            .Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (existing.DcIpRules.Count > 64 || existing.DcIpRules.Any(value => !IsDcRule(value)))
            throw new ArgumentException("Правила датацентров должны иметь формат DC:IP.");

        existing.EnableCfProxy = update.Cloudflare;
        existing.UserCfProxyDomains = ParseDomainList(update.Domains);
        existing.WorkerDomains = ParseDomainList(update.Worker);
        existing.UserCfProxyDomainEnabled = update.DomainsEnabled ?? existing.UserCfProxyDomainEnabled;
        existing.WorkerEnabled = update.WorkerEnabled ?? existing.WorkerEnabled;
        existing.Http2Enabled = update.Http2;
        existing.DisableTls = update.NoSecure;
        existing.ForceTestDc = update.ForceTestDc;
        existing.VerboseLogging = update.Verbose;
        existing.BufferKilobytes = ParseInteger(update.Buffer, 1, 65536);
        existing.PoolSize = ParseInteger(update.Pool, 0, 100);
        existing.LogMaxMegabytes = ParseInteger(update.LogSize, 1, 1000);
        existing.AutoStart = update.Autostart;

        var afterFingerprint = BuildTelegramRuntimeFingerprint(existing);
        proxy.SaveConfig(existing);
        if (proxy.IsAutoStartEnabled(executable) != update.Autostart)
        {
            proxy.SetAutoStartEnabled(executable, update.Autostart);
        }

        UpdateSettings(s => s.TgWsProxyAutoCheckUpdatesEnabled = update.CheckUpdates);
        return !string.Equals(beforeFingerprint, afterFingerprint, StringComparison.Ordinal);
    }

    private static string BuildTelegramRuntimeFingerprint(TgWsProxyConfig config) => string.Join("|",
        config.Host,
        config.Port.ToString(CultureInfo.InvariantCulture),
        config.Secret,
        string.Join(",", config.DcIpRules),
        config.EnableCfProxy,
        string.Join(",", config.UserCfProxyDomains),
        config.UserCfProxyDomainEnabled,
        string.Join(",", config.WorkerDomains),
        config.WorkerEnabled,
        config.Http2Enabled,
        config.DisableTls,
        config.ForceTestDc,
        config.VerboseLogging,
        config.BufferKilobytes,
        config.PoolSize,
        config.LogMaxMegabytes);

    private async Task RunAutomaticTelegramAsync(TelegramSettings draft, CancellationToken token)
    {
        EnsureLiveOperation();
        var proxy = CreateTgWsProxyService();
        var executable = proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
        var installedVersion = proxy.GetInstalledVersion(executable);

        var needsInstallOrUpdate = executable is null;
        TgWsProxyReleaseInfo? release = null;
        try
        {
            release = await proxy.GetReleaseInfoAsync(installedVersion, token);
            var nowUtc = GetUtcNow();
            _updateState = _updateState with
            {
                Telegram = new ComponentUpdateCacheEntry(
                    AvailableVersion: release.LatestVersion,
                    CandidateCompatible: !string.IsNullOrWhiteSpace(release.DownloadUrl),
                    LastAttemptUtc: nowUtc,
                    LastSuccessUtc: nowUtc,
                    LastError: null,
                    DownloadUrl: release.DownloadUrl,
                    DownloadDigest: release.DownloadDigest)
            };
            _updateCache.Save(_updateState);
            if (release.IsUpdateAvailable && !string.IsNullOrWhiteSpace(release.DownloadUrl))
            {
                needsInstallOrUpdate = true;
            }
        }
        catch when (executable is not null)
        {
            // Offline or rate-limited with existing EXE: continue configuring existing binary.
        }

        if (needsInstallOrUpdate)
        {
            if (release is null || string.IsNullOrWhiteSpace(release.DownloadUrl))
            {
                throw new InvalidOperationException("Не удалось получить Windows EXE TG WS Proxy с GitHub.");
            }

            var priorState = _stateService.CaptureTgWsProxyState(proxy, executable);
            var staged = await proxy.DownloadReleaseAsync(release.DownloadUrl, release.LatestVersion, token, release.DownloadDigest);
            var target = proxy.GetInstallTargetPath(executable);
            var stagingDir = Path.GetDirectoryName(staged);
            try
            {
                // Keep stopped during config preparation; we start right after saving config.
                await proxy.TransactionalReplaceOrRollbackAsync(
                    staged,
                    target,
                    priorState with { WasRunning = false },
                    validatePe: true,
                    cancellationToken: token);
                executable = target;
                _settings.LastTgWsProxyExecutablePath = executable;
                settingsService.SaveMigrated(_settings);
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(stagingDir) &&
                    StorageCleanupService.IsWithinDirectory(stagingDir, AppDataPaths.GetTempWorkDirectory()))
                {
                    StorageCleanupService.TryDeleteDirectoryWithin(stagingDir, AppDataPaths.GetTempWorkDirectory());
                }
            }
        }

        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException("Не удалось подготовить TG WS Proxy.");
        }

        proxy.SelectedExecutablePath = executable;
        // Preserve existing valid Secret and user settings without clobbering!
        ApplyTelegramSettings(proxy, executable, draft, preserveExistingValidSecret: true);

        if (proxy.IsRunning(executable))
        {
            proxy.Stop(executable, TimeSpan.FromSeconds(6));
            await Task.Delay(350, token);
        }

        proxy.Start(executable);
        var started = false;
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(250, token);
            if (proxy.IsRunning(executable))
            {
                started = true;
                break;
            }
        }

        if (!started)
        {
            throw new InvalidOperationException("TG WS Proxy не подтвердил запуск в автоматическом режиме.");
        }

        _telegramRestartRequired = false;

        var finalConfig = proxy.ReadConfig(migrate: false);
        var url = proxy.BuildTelegramProxyUrl(finalConfig);
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch
        {
        }

        Log("Автоматическая настройка TG WS Proxy завершена.");
        PushNotice("TG WS Proxy настроен, запущен и передан в Telegram.", "ok");
    }

    private async Task<object> TestCloudflareAsync(CloudflareTestRequest request, CancellationToken token)
    {
        EnsureLiveOperation();
        var (proxy, _) = FindTelegram();
        var userDomain = request.Domains?.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))?.Trim();
        var result = await proxy.TestCfProxyAsync(userDomain, token);
        var okCount = result.Results.Count(item => item.IsSuccess);
        var total = result.Results.Count;

        var lines = new List<string>
        {
            okCount > 0
                ? $"CF-прокси доступен: {okCount} из {total} серверов."
                : "CF-прокси недоступен."
        };
        if (!string.IsNullOrWhiteSpace(result.Domain))
        {
            lines.Add(result.UsedCustomDomain ? $"Домен: {result.Domain}" : $"Подобран домен: {result.Domain}");
        }
        lines.Add(string.Empty);
        foreach (var dc in result.Results)
        {
            lines.Add($"DC {dc.DcId}: {(dc.IsSuccess ? "OK" : "FAIL")} — {dc.Message}");
        }

        var reportText = string.Join("\n", lines);
        Log($"Тест Cloudflare Proxy: {okCount} из {total} DC доступны.");
        PushNotice(okCount > 0 ? $"Cloudflare Proxy доступен ({okCount} из {total} DC)." : "Cloudflare Proxy недоступен.", okCount > 0 ? "ok" : "warn");
        return new
        {
            ok = okCount > 0,
            domain = result.Domain,
            usedCustomDomain = result.UsedCustomDomain,
            passed = okCount,
            total,
            reportText
        };
    }

    private string ReadTelegramLog()
    {
        var proxy = CreateTgWsProxyService();
        var exe = isolated ? null : proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
        if (exe is not null)
        {
            proxy.SelectedExecutablePath = exe;
        }

        var logPath = proxy.LogPath;
        if (!File.Exists(logPath))
        {
            return "Журнал TG WS Proxy (proxy.log) пока не создан.";
        }

        if (StorageCleanupService.IsReparsePoint(logPath))
        {
            throw new InvalidOperationException("Файл журнала TG WS Proxy является символьной ссылкой.");
        }

        const int maxBytes = 64 * 1024;
        using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length > maxBytes)
        {
            stream.Seek(-maxBytes, SeekOrigin.End);
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var secret = proxy.ReadConfig(migrate: false).Secret;
        if (!string.IsNullOrWhiteSpace(secret) && secret.Length >= 16)
        {
            text = Regex.Replace(text, Regex.Escape(secret), "[REDACTED]", RegexOptions.IgnoreCase);
        }

        return string.IsNullOrWhiteSpace(text) ? "Журнал TG WS Proxy пуст." : text;
    }

    private void OpenTelegramProxyLink()
    {
        var (proxy, _) = FindTelegram();
        var config = proxy.ReadConfig(migrate: false);
        if (config.Secret.Length != 32 || !config.Secret.All(Uri.IsHexDigit))
        {
            throw new InvalidOperationException("Сначала сохраните корректный Secret TG WS Proxy.");
        }

        var url = proxy.BuildTelegramProxyUrl(config);
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        Log("Открыта ссылка подключения TG WS Proxy в Telegram.");
    }

    private async Task ToggleTelegramAsync(TelegramAction request, CancellationToken token)
    {
        if (request.Action is not ("start" or "stop" or "restart"))
            throw new ArgumentException("Недопустимое действие TG WS Proxy.");
        var (proxy, executable) = FindTelegram();
        if (request.Action is "stop" or "restart")
        {
            if (proxy.IsRunning(executable) && !proxy.Stop(executable))
                throw new InvalidOperationException("TG WS Proxy не остановился.");
        }
        if (request.Action is "start" or "restart")
        {
            if (!proxy.IsRunning(executable)) proxy.Start(executable);
            var running = false;
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
                if (proxy.IsRunning(executable))
                {
                    running = true;
                    break;
                }
            }
            if (!running) throw new InvalidOperationException("TG WS Proxy не подтвердил запуск.");
        }
        _telegramRestartRequired = false;
        Log(request.Action == "stop" ? "TG WS Proxy остановлен." : "TG WS Proxy запущен.");
    }

    private (TgWsProxyService Proxy, string Executable) FindTelegram()
    {
        EnsureLiveOperation();
        var proxy = CreateTgWsProxyService();
        var path = proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath)
            ?? throw new InvalidOperationException("TG WS Proxy не установлен.");
        proxy.SelectedExecutablePath = path;
        return (proxy, path);
    }

    private static List<string> ParseDomainList(string? text)
    {
        var domains = TgWsProxyService.ParseDomains(text);
        if (domains.Count > 64 || domains.Any(domain => Uri.CheckHostName(domain) != UriHostNameType.Dns))
            throw new ArgumentException("Укажите имена доменов без URL и портов.");
        return domains;
    }

    private static int ParseInteger(string? text, int min, int max)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new ArgumentException($"Значение должно быть в диапазоне от {min} до {max}.");
        return value;
    }

    private static bool IsDcRule(string value)
    {
        var colon = value.IndexOf(':');
        return colon > 0 && int.TryParse(value[..colon], out _) && IPAddress.TryParse(value[(colon + 1)..], out _);
    }

    private sealed record TelegramAction([property: JsonRequired] string Action);
    private sealed record CloudflareTestRequest(string[]? Domains);
    private sealed record ComponentChange([property: JsonRequired] string Id, [property: JsonRequired] string Action, string? Path);
    private sealed record TelegramSettings(
        [property: JsonRequired] string Host, [property: JsonRequired] string Port, [property: JsonRequired] string Secret,
        [property: JsonRequired] string Datacenters, [property: JsonRequired] bool Autostart,
        [property: JsonRequired] bool Cloudflare, [property: JsonRequired] string Domains, [property: JsonRequired] string Worker,
        [property: JsonRequired] bool Http2, [property: JsonRequired] bool NoSecure, [property: JsonRequired] bool Verbose,
        [property: JsonRequired] string Buffer, [property: JsonRequired] string Pool, [property: JsonRequired] string LogSize,
        [property: JsonRequired] bool ForceTestDc, [property: JsonRequired] bool CheckUpdates,
        bool? DomainsEnabled, bool? WorkerEnabled);
}
