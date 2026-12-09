using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ZapretManager.Models;

namespace ZapretManager.Services;

public sealed class UpdateService
{
    private const string VersionUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/.service/version.txt";
    private const string ReleaseBaseUrl = "https://github.com/Flowseal/zapret-discord-youtube/releases/tag/";
    private const string ExpandedAssetsUrl = "https://github.com/Flowseal/zapret-discord-youtube/releases/expanded_assets/";
    private const string ManagerStorageFolderName = ".zapret-manager";
    private const string PreviousVersionFolderName = "previous";
    private const string SwapVersionFolderName = "swap-current";
    private const string TransactionFileName = "transaction.json";
    private const string CopyCompleteMarkerName = ".zapretmanager-copy-complete";
    private const string PreservedCapabilitiesRelativePath = @".zapret-manager\preserved-capabilities.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly HashSet<string> AllowedTopLevelDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "lists", "lua", "utils", ".zapret-manager", ".service"
    };

    private static readonly string[] PreservedRelativePaths =
    [
        @"lists\list-general-user.txt",
        @"lists\list-exclude-user.txt",
        @"lists\ipset-exclude-user.txt",
        @"lists\ipset-all.txt",
        @"lists\ipset-all.txt.backup",
        GameModeService.RelativePath,
        YouTubeWsService.RelativePath
    ];

    private readonly HttpClient _httpClient = new();
    private readonly string? _appDataRootOverride;

    public UpdateService(string? appDataRoot = null)
    {
        _appDataRootOverride = appDataRoot;
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("ZapretManager");
    }

    public bool HasStoredPreviousVersion(string currentRootPath)
        => TryGetStoredPreviousVersionPath(currentRootPath) is not null;

    public string? TryGetStoredPreviousVersionPath(string currentRootPath)
    {
        if (string.IsNullOrWhiteSpace(currentRootPath))
        {
            return null;
        }

        return ResolveStoredPreviousVersionPath(currentRootPath);
    }

    public async Task<string?> DeleteStoredPreviousVersionAsync(string currentRootPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(currentRootPath))
        {
            return null;
        }

        string? pendingDeletePath = null;
        foreach (var path in EnumerateStoredPreviousVersionPaths(currentRootPath))
        {
            var deletedPath = await DeleteDirectoryAsync(path, cancellationToken);
            if (pendingDeletePath is null && !string.IsNullOrWhiteSpace(deletedPath))
            {
                pendingDeletePath = deletedPath;
            }
        }

        TryDeleteLegacyManagerStorageIfEmpty(currentRootPath);
        return pendingDeletePath;
    }

    internal static void InspectInstallationOwnership(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return;
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        if (StorageCleanupService.IsReparsePoint(fullRoot))
        {
            throw new InvalidOperationException("Папка установки Zapret является символьной ссылкой или junction. Автоматическая замена отключена для безопасности.");
        }

        var foreignEntries = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(fullRoot, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(dir);
            if (StorageCleanupService.IsReparsePoint(dir))
            {
                foreignEntries.Add(name + " (ссылка)");
                continue;
            }

            if (!AllowedTopLevelDirectories.Contains(name))
            {
                foreignEntries.Add(name + @"\");
            }
        }

        foreach (var file in Directory.EnumerateFiles(fullRoot, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(file);
            if (StorageCleanupService.IsReparsePoint(file))
            {
                foreignEntries.Add(name + " (ссылка)");
                continue;
            }

            var allowed =
                name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("README", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(CopyCompleteMarkerName, StringComparison.OrdinalIgnoreCase);

            if (!allowed)
            {
                foreignEntries.Add(name);
            }
        }

        if (foreignEntries.Count > 0)
        {
            var sample = string.Join(", ", foreignEntries.Take(5));
            var more = foreignEntries.Count > 5 ? $" и ещё {foreignEntries.Count - 5}" : string.Empty;
            throw new InvalidOperationException(
                $"Папка Zapret содержит посторонние пользовательские файлы или каталоги ({sample}{more}). " +
                "Чтобы не потерять ваши данные, автоматическая замена папки заблокирована. Переместите посторонние файлы и повторите операцию.");
        }
    }

    internal bool RecoverIncompleteTransactionIfNeeded(string rootPath)
    {
        var result = RecoverIncompleteTransaction(rootPath);
        if (result.IsBlocked)
        {
            throw new InvalidOperationException(result.Message ?? "Обнаружена незавершённая операция Zapret, которую не удалось безопасно восстановить.");
        }

        return result.Recovered;
    }

    internal FlowsealRecoveryResult RecoverIncompleteTransaction(
        string rootPath,
        Func<ZapretInstallation, ZapretStateSnapshot, string?, CancellationToken, Task>? restoreRuntimeOverride = null)
        => RecoverIncompleteTransactionAsync(rootPath, restoreRuntimeOverride, CancellationToken.None).GetAwaiter().GetResult();

    internal async Task<FlowsealRecoveryResult> RecoverIncompleteTransactionAsync(
        string rootPath,
        Func<ZapretInstallation, ZapretStateSnapshot, string?, CancellationToken, Task>? restoreRuntimeOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return new FlowsealRecoveryResult(false, false, false, null);
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var storageDir = GetManagerStoragePath(fullRoot);
        var txPath = Path.Combine(storageDir, TransactionFileName);
        if (!File.Exists(txPath))
        {
            return new FlowsealRecoveryResult(false, false, false, null);
        }

        if (StorageCleanupService.IsReparsePoint(storageDir) ||
            StorageCleanupService.IsReparsePoint(txPath) ||
            (Directory.Exists(fullRoot) && StorageCleanupService.IsReparsePoint(fullRoot)))
        {
            return new FlowsealRecoveryResult(
                HadTransaction: true,
                Recovered: false,
                IsBlocked: true,
                Message: "Обнаружена небезопасная символьная ссылка в каталоге транзакции Zapret. Автоматическое восстановление заблокировано.",
                Details: $"Путь транзакции: {txPath}");
        }

        FlowsealTransactionJournal? journal;
        try
        {
            ReadOnlySpan<byte> bytes = File.ReadAllBytes(txPath);
            if (bytes.StartsWith("\uFEFF"u8))
            {
                bytes = bytes[3..];
            }

            journal = JsonSerializer.Deserialize<FlowsealTransactionJournal>(bytes, JsonOptions);
        }
        catch (Exception ex)
        {
            return new FlowsealRecoveryResult(
                HadTransaction: true,
                Recovered: false,
                IsBlocked: true,
                Message: "Журнал незавершённой операции Zapret повреждён. Копии сохранены, автоматические операции заблокированы до ручного восстановления.",
                Details: $"Файл журнала: {txPath}. Ошибка: {ex.Message}");
        }

        if (journal is null || string.IsNullOrWhiteSpace(journal.ActiveRootPath))
        {
            return new FlowsealRecoveryResult(
                HadTransaction: true,
                Recovered: false,
                IsBlocked: true,
                Message: "Журнал незавершённой операции Zapret содержит неполные данные. Копии сохранены, автоматические операции заблокированы.",
                Details: $"Файл журнала: {txPath}");
        }

        if (IsProcessAlive(journal.OwnerPid, journal.OwnerStartTicks))
        {
            return new FlowsealRecoveryResult(
                HadTransaction: true,
                Recovered: false,
                IsBlocked: true,
                Message: "Обновление или откат Zapret выполняется в другом экземпляре ZapretManager. Дождитесь его завершения.",
                Details: $"PID владельца: {journal.OwnerPid}, фаза: {journal.Phase}");
        }

        if (!ValidateJournalPaths(journal, fullRoot, storageDir, out var pathError))
        {
            return new FlowsealRecoveryResult(
                HadTransaction: true,
                Recovered: false,
                IsBlocked: true,
                Message: "Журнал транзакции Zapret ссылается на недопустимый каталог или символьную ссылку. Автоматическое восстановление заблокировано.",
                Details: $"{pathError} (журнал: {txPath})");
        }

        var discovery = new ZapretDiscoveryService();
        var restoreRuntime = restoreRuntimeOverride ??
            ((install, state, replacement, ct) => new ComponentStateService().RestoreZapretRuntimeAsync(install, state, replacement, ct));

        async Task<(bool Ok, string? Error)> RestoreRuntimeIfSafeAsync(ZapretInstallation install, string? replacementProfile)
        {
            var prior = journal.PriorState;
            if (prior is null)
            {
                return (true, null);
            }

            if (prior.Service.IsRegistered && prior.Service.BelongsToInstallation)
            {
                try
                {
                    await restoreRuntime(install, prior, replacementProfile, cancellationToken);
                    return (true, null);
                }
                catch (Exception ex)
                {
                    return (false, ex.Message);
                }
            }

            if (prior.RuntimeMode == ZapretRuntimeMode.Manual)
            {
                var targetToken = replacementProfile ?? prior.RunningProfileFileName;
                if (string.IsNullOrWhiteSpace(targetToken) ||
                    ComponentStateService.FindProfile(install, targetToken) is null)
                {
                    return (false, $"Не найден ранее работавший профиль «{targetToken ?? "неизвестно"}» в сборке {install.Version}.");
                }

                try
                {
                    await restoreRuntime(install, prior, replacementProfile, cancellationToken);
                    return (true, null);
                }
                catch (Exception ex)
                {
                    return (false, ex.Message);
                }
            }

            // Stopped without owned service: never auto-start and never create a service.
            return (true, null);
        }

        void SafeCleanOwnedStaging()
        {
            if (!string.IsNullOrWhiteSpace(journal.StagingPath) && Directory.Exists(journal.StagingPath))
            {
                SafeDeleteDirectory(journal.StagingPath);
            }
        }

        void RestoreRetainedPreviousIfNeeded()
        {
            if (!string.IsNullOrWhiteSpace(journal.RetainedPreviousPath) &&
                Directory.Exists(journal.RetainedPreviousPath) &&
                !string.IsNullOrWhiteSpace(journal.PreviousBackupPath) &&
                !Directory.Exists(journal.PreviousBackupPath))
            {
                MoveOrCopyVerifiedDirectory(journal.RetainedPreviousPath, journal.PreviousBackupPath);
            }
        }

        var originalCopyPath = string.Equals(journal.Operation, "rollback", StringComparison.OrdinalIgnoreCase)
            ? journal.SwapPath
            : (!string.IsNullOrWhiteSpace(journal.PreviousBackupPath) ? journal.PreviousBackupPath : journal.SwapPath);

        try
        {
            switch (journal.Phase)
            {
                case FlowsealTransactionPhase.Prepared:
                {
                    var current = discovery.TryLoad(fullRoot);
                    if (current is null)
                    {
                        return BlockedResult(txPath, journal, "Активная папка Zapret повреждена до начала замены.");
                    }

                    SafeCleanOwnedStaging();
                    TryDeleteFile(txPath);
                    return new FlowsealRecoveryResult(true, true, false,
                        $"Очищены временные файлы незавершённой подготовки Zapret ({current.Version}).",
                        RecoveredVersion: current.Version,
                        RestoredPhase: journal.Phase);
                }

                case FlowsealTransactionPhase.StoppingRuntime:
                case FlowsealTransactionPhase.RuntimeStopped:
                {
                    var original = discovery.TryLoad(fullRoot);
                    if (original is null)
                    {
                        return BlockedResult(txPath, journal, "Активная папка Zapret недоступна после остановки компонентов.");
                    }

                    var (ok, err) = await RestoreRuntimeIfSafeAsync(original, replacementProfile: null);
                    if (!ok)
                    {
                        return BlockedResult(txPath, journal, $"Не удалось восстановить исходное рабочее состояние Zapret: {err}");
                    }

                    SafeCleanOwnedStaging();
                    TryDeleteFile(txPath);
                    return new FlowsealRecoveryResult(true, true, false,
                        $"Восстановлено исходное состояние Zapret {original.Version} после прерванной операции.",
                        RecoveredVersion: original.Version,
                        RestoredPhase: journal.Phase);
                }

                case FlowsealTransactionPhase.PreviousRotated:
                {
                    var original = discovery.TryLoad(fullRoot);
                    if (original is null)
                    {
                        return BlockedResult(txPath, journal, "Активная папка Zapret повреждена на фазе сохранения резервной копии.");
                    }

                    RestoreRetainedPreviousIfNeeded();
                    var (ok, err) = await RestoreRuntimeIfSafeAsync(original, replacementProfile: null);
                    if (!ok)
                    {
                        return BlockedResult(txPath, journal, $"Не удалось восстановить исходное рабочее состояние Zapret: {err}");
                    }

                    SafeCleanOwnedStaging();
                    TryDeleteFile(txPath);
                    return new FlowsealRecoveryResult(true, true, false,
                        $"Восстановлена прежняя резервная копия и рабочее состояние Zapret {original.Version}.",
                        RecoveredVersion: original.Version,
                        RestoredPhase: journal.Phase);
                }

                case FlowsealTransactionPhase.ActiveMovedToBackup:
                {
                    if (!Directory.Exists(fullRoot))
                    {
                        if (string.IsNullOrWhiteSpace(originalCopyPath) || !Directory.Exists(originalCopyPath))
                        {
                            return BlockedResult(txPath, journal, "Отсутствуют и активная папка, и резервная копия исходной сборки.");
                        }

                        MoveOrCopyVerifiedDirectory(originalCopyPath, fullRoot);
                        if (journal.HadPriorPreviousBackup)
                        {
                            RestoreRetainedPreviousIfNeeded();
                        }
                    }

                    var original = discovery.TryLoad(fullRoot);
                    if (original is null)
                    {
                        return BlockedResult(txPath, journal, "Восстановленная исходная папка Zapret не прошла проверку целостности.");
                    }

                    var (ok, err) = await RestoreRuntimeIfSafeAsync(original, replacementProfile: null);
                    if (!ok)
                    {
                        return BlockedResult(txPath, journal, $"Исходные файлы Zapret восстановлены, но не удалось восстановить рабочее состояние: {err}");
                    }

                    SafeCleanOwnedStaging();
                    TryDeleteFile(txPath);
                    return new FlowsealRecoveryResult(true, true, false,
                        $"Восстановлена исходная сборка Zapret {original.Version} и её рабочее состояние после аварийного прерывания.",
                        RecoveredVersion: original.Version,
                        RestoredPhase: journal.Phase);
                }

                case FlowsealTransactionPhase.NewInstalled:
                case FlowsealTransactionPhase.RestoringRuntime:
                {
                    var candidate = discovery.TryLoad(fullRoot);
                    var candidateMatchesTarget = candidate is not null &&
                        (string.IsNullOrWhiteSpace(journal.TargetVersion) ||
                         string.Equals(candidate.Version, journal.TargetVersion, StringComparison.OrdinalIgnoreCase));

                    if (candidateMatchesTarget && candidate is not null)
                    {
                        if (string.Equals(journal.Operation, "rollback", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(journal.SwapPath) &&
                            Directory.Exists(journal.SwapPath) &&
                            !string.IsNullOrWhiteSpace(journal.PreviousBackupPath))
                        {
                            if (Directory.Exists(journal.PreviousBackupPath))
                            {
                                await DeleteDirectoryAsync(journal.PreviousBackupPath, cancellationToken);
                            }

                            MoveOrCopyVerifiedDirectory(journal.SwapPath, journal.PreviousBackupPath);
                            DisableInternalCheckUpdates(journal.PreviousBackupPath);
                        }

                        var (forwardOk, forwardErr) = await RestoreRuntimeIfSafeAsync(candidate, journal.EffectiveReplacementProfile);
                        if (forwardOk)
                        {
                            if (!string.IsNullOrWhiteSpace(journal.RetainedPreviousPath))
                            {
                                SafeDeleteDirectory(journal.RetainedPreviousPath);
                            }

                            SafeCleanOwnedStaging();
                            TryDeleteFile(txPath);
                            return new FlowsealRecoveryResult(true, true, false,
                                $"Незавершённая операция Zapret ({candidate.Version}) безопасно завершена, рабочее состояние восстановлено.",
                                RecoveredVersion: candidate.Version,
                                RestoredPhase: journal.Phase);
                        }

                        // Forward runtime restoration failed: roll back to original copy if intact!
                        if (!string.IsNullOrWhiteSpace(originalCopyPath) &&
                            Directory.Exists(originalCopyPath) &&
                            discovery.TryLoad(originalCopyPath) is not null)
                        {
                            if (Directory.Exists(fullRoot))
                            {
                                var pending = await DeleteDirectoryAsync(fullRoot, cancellationToken);
                                if (!string.IsNullOrWhiteSpace(pending))
                                {
                                    return BlockedResult(txPath, journal, $"Не удалось завершить запуск новой сборки ({forwardErr}) и освободить активную папку для отката.");
                                }
                            }

                            MoveOrCopyVerifiedDirectory(originalCopyPath, fullRoot);
                            if (journal.HadPriorPreviousBackup)
                            {
                                RestoreRetainedPreviousIfNeeded();
                            }

                            var rolledBack = discovery.TryLoad(fullRoot);
                            if (rolledBack is not null)
                            {
                                var (rbOk, rbErr) = await RestoreRuntimeIfSafeAsync(rolledBack, replacementProfile: null);
                                if (rbOk)
                                {
                                    SafeCleanOwnedStaging();
                                    TryDeleteFile(txPath);
                                    return new FlowsealRecoveryResult(true, true, false,
                                        $"Новая сборка не смогла восстановить работу ({forwardErr}). Выполнен откат на Zapret {rolledBack.Version}.",
                                        RecoveredVersion: rolledBack.Version,
                                        RestoredPhase: journal.Phase);
                                }

                                return BlockedResult(txPath, journal, $"Файлы откатились на {rolledBack.Version}, но рабочее состояние не восстановилось: {rbErr}");
                            }
                        }

                        return BlockedResult(txPath, journal, $"Не удалось восстановить рабочее состояние новой сборки Zapret: {forwardErr}");
                    }

                    // Candidate missing or corrupt: roll back from original copy if valid.
                    if (!string.IsNullOrWhiteSpace(originalCopyPath) &&
                        Directory.Exists(originalCopyPath) &&
                        discovery.TryLoad(originalCopyPath) is not null)
                    {
                        if (Directory.Exists(fullRoot))
                        {
                            var pending = await DeleteDirectoryAsync(fullRoot, cancellationToken);
                            if (!string.IsNullOrWhiteSpace(pending))
                            {
                                return BlockedResult(txPath, journal, "Новая папка Zapret повреждена и занята; откат не выполнен, резервная копия сохранена.");
                            }
                        }

                        MoveOrCopyVerifiedDirectory(originalCopyPath, fullRoot);
                        if (journal.HadPriorPreviousBackup)
                        {
                            RestoreRetainedPreviousIfNeeded();
                        }

                        var restored = discovery.TryLoad(fullRoot);
                        if (restored is not null)
                        {
                            var (rbOk, rbErr) = await RestoreRuntimeIfSafeAsync(restored, replacementProfile: null);
                            if (rbOk)
                            {
                                SafeCleanOwnedStaging();
                                TryDeleteFile(txPath);
                                return new FlowsealRecoveryResult(true, true, false,
                                    $"Повреждённая незавершённая сборка отменена, восстановлен Zapret {restored.Version}.",
                                    RecoveredVersion: restored.Version,
                                    RestoredPhase: journal.Phase);
                            }

                            return BlockedResult(txPath, journal, $"Исходная сборка {restored.Version} восстановлена на диск, но не удалось восстановить рабочее состояние: {rbErr}");
                        }
                    }

                    return BlockedResult(txPath, journal, "Не найдена исправная копия Zapret для автоматического восстановления.");
                }

                case FlowsealTransactionPhase.RuntimeRestored:
                {
                    var active = discovery.TryLoad(fullRoot);
                    if (active is null)
                    {
                        return BlockedResult(txPath, journal, "Активная сборка Zapret повреждена на этапе финальной очистки.");
                    }

                    if (!string.IsNullOrWhiteSpace(journal.RetainedPreviousPath))
                    {
                        SafeDeleteDirectory(journal.RetainedPreviousPath);
                    }

                    SafeCleanOwnedStaging();
                    TryDeleteFile(txPath);
                    return new FlowsealRecoveryResult(true, true, false,
                        $"Завершена отложенная очистка после операции Zapret {active.Version}.",
                        RecoveredVersion: active.Version,
                        RestoredPhase: journal.Phase);
                }

                default:
                {
                    // Legacy RC.1 journal compatibility (no explicit phase recorded).
                    var swapExists = !string.IsNullOrWhiteSpace(originalCopyPath) && Directory.Exists(originalCopyPath);
                    var rootExists = Directory.Exists(fullRoot);
                    if (!rootExists && swapExists)
                    {
                        MoveOrCopyVerifiedDirectory(originalCopyPath!, fullRoot);
                        RestoreRetainedPreviousIfNeeded();
                        var restored = discovery.TryLoad(fullRoot);
                        if (restored is not null)
                        {
                            var (ok, err) = await RestoreRuntimeIfSafeAsync(restored, replacementProfile: null);
                            if (!ok)
                            {
                                return BlockedResult(txPath, journal, $"Файлы восстановлены, но рабочее состояние не удалось вернуть: {err}");
                            }

                            SafeCleanOwnedStaging();
                            TryDeleteFile(txPath);
                            return new FlowsealRecoveryResult(true, true, false,
                                $"Восстановлена сборка Zapret {restored.Version} из резервной копии.",
                                RecoveredVersion: restored.Version,
                                RestoredPhase: "LegacyFallback");
                        }
                    }
                    else if (rootExists && discovery.TryLoad(fullRoot) is { } validRoot && !swapExists)
                    {
                        SafeCleanOwnedStaging();
                        TryDeleteFile(txPath);
                        return new FlowsealRecoveryResult(true, true, false,
                            $"Очищен устаревший маркер транзакции Zapret {validRoot.Version}.",
                            RecoveredVersion: validRoot.Version,
                            RestoredPhase: "LegacyFallback");
                    }

                    return BlockedResult(txPath, journal, $"Неизвестная фаза транзакции Zapret («{journal.Phase}»). Резервные копии сохранены.");
                }
            }
        }
        catch (Exception ex)
        {
            return BlockedResult(txPath, journal, $"Сбой аварийного восстановления Zapret: {ex.Message}");
        }
    }

    private static FlowsealRecoveryResult BlockedResult(string txPath, FlowsealTransactionJournal journal, string message)
    {
        var paths = new List<string> { $"Журнал: {txPath}", $"Фаза: {journal.Phase}" };
        if (!string.IsNullOrWhiteSpace(journal.ActiveRootPath)) paths.Add($"Активная папка: {journal.ActiveRootPath}");
        if (!string.IsNullOrWhiteSpace(journal.PreviousBackupPath) && Directory.Exists(journal.PreviousBackupPath))
            paths.Add($"Резервная копия: {journal.PreviousBackupPath}");
        if (!string.IsNullOrWhiteSpace(journal.SwapPath) && Directory.Exists(journal.SwapPath))
            paths.Add($"Swap-копия: {journal.SwapPath}");
        if (!string.IsNullOrWhiteSpace(journal.RetainedPreviousPath) && Directory.Exists(journal.RetainedPreviousPath))
            paths.Add($"Сохранённая предыдущая копия: {journal.RetainedPreviousPath}");

        return new FlowsealRecoveryResult(
            HadTransaction: true,
            Recovered: false,
            IsBlocked: true,
            Message: message,
            Details: string.Join(" | ", paths));
    }

    private static bool ValidateJournalPaths(
        FlowsealTransactionJournal journal,
        string fullRoot,
        string storageDir,
        out string? error)
    {
        var normalizedJournalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.ActiveRootPath));
        if (!string.Equals(normalizedJournalRoot, fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            error = $"ActiveRootPath ({normalizedJournalRoot}) не совпадает с текущей установкой ({fullRoot}).";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(journal.StorageDirectoryPath))
        {
            var normalizedJournalStorage = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.StorageDirectoryPath));
            var normalizedStorage = Path.TrimEndingDirectorySeparator(Path.GetFullPath(storageDir));
            if (!string.Equals(normalizedJournalStorage, normalizedStorage, StringComparison.OrdinalIgnoreCase))
            {
                error = $"StorageDirectoryPath ({normalizedJournalStorage}) выходит за границы хранилища установки.";
                return false;
            }
        }

        var parentDir = Directory.GetParent(fullRoot)?.FullName;
        bool IsAllowedOwnedPath(string? candidate, bool allowParentStaging)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return true;
            }

            var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            if ((Directory.Exists(fullCandidate) || File.Exists(fullCandidate)) &&
                StorageCleanupService.IsReparsePoint(fullCandidate))
            {
                return false;
            }

            if (StorageCleanupService.IsWithinDirectory(fullCandidate, storageDir))
            {
                return true;
            }

            if (allowParentStaging &&
                !string.IsNullOrWhiteSpace(parentDir) &&
                StorageCleanupService.IsWithinDirectory(fullCandidate, parentDir))
            {
                var name = Path.GetFileName(fullCandidate);
                var candidateParent = Directory.GetParent(fullCandidate)?.FullName;
                return string.Equals(candidateParent, parentDir, StringComparison.OrdinalIgnoreCase) &&
                       (name.StartsWith(".zapret-staging-", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith(".zapret-install-", StringComparison.OrdinalIgnoreCase));
            }

            return false;
        }

        if (!IsAllowedOwnedPath(journal.StagingPath, allowParentStaging: true))
        {
            error = $"Недопустимый StagingPath: {journal.StagingPath}";
            return false;
        }

        if (!IsAllowedOwnedPath(journal.SwapPath, allowParentStaging: false))
        {
            error = $"Недопустимый SwapPath: {journal.SwapPath}";
            return false;
        }

        if (!IsAllowedOwnedPath(journal.PreviousBackupPath, allowParentStaging: false))
        {
            error = $"Недопустимый PreviousBackupPath: {journal.PreviousBackupPath}";
            return false;
        }

        if (!IsAllowedOwnedPath(journal.RetainedPreviousPath, allowParentStaging: false))
        {
            error = $"Недопустимый RetainedPreviousPath: {journal.RetainedPreviousPath}";
            return false;
        }

        error = null;
        return true;
    }

    public Task<UpdateOperationResult> RestorePreviousVersionAsync(
        string currentRootPath,
        CancellationToken cancellationToken = default)
        => RestorePreviousVersionAsync(currentRootPath, priorState: null, replacementProfileFileName: null, cancellationToken);

    internal async Task<UpdateOperationResult> RestorePreviousVersionAsync(
        string currentRootPath,
        ZapretStateSnapshot? priorState,
        string? replacementProfileFileName,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(currentRootPath))
        {
            throw new DirectoryNotFoundException("Текущая папка zapret не найдена.");
        }

        var fullRootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentRootPath));
        EnsureManagerIsNotRunningInside(fullRootPath);
        InspectInstallationOwnership(fullRootPath);
        RecoverIncompleteTransactionIfNeeded(fullRootPath);

        var discoveryService = new ZapretDiscoveryService();
        var currentInstallation = discoveryService.TryLoad(fullRootPath)
            ?? throw new InvalidDataException("Текущая установка Zapret не прошла проверку.");

        if (TcpProbeIpSetScope.HasPending(currentInstallation))
        {
            throw new InvalidOperationException("Во время активной IPSet-транзакции откат Zapret запрещён. Сначала восстановите IPSet.");
        }

        var previousPath = ResolveStoredPreviousVersionPath(fullRootPath);
        if (string.IsNullOrWhiteSpace(previousPath))
        {
            throw new InvalidOperationException("Сохранённая предыдущая версия zapret не найдена.");
        }

        var previousInstallation = discoveryService.TryLoad(previousPath)
            ?? throw new InvalidOperationException("Сохранённая предыдущая версия zapret повреждена и не может быть восстановлена.");

        // Check active/service profile compatibility BEFORE stopping running Zapret!
        var activeProfileToCheck = ResolveRequiredActiveProfile(priorState, currentInstallation);
        var effectiveReplacement = ValidateActiveProfileCompatibility(
            activeProfileToCheck,
            previousInstallation,
            replacementProfileFileName);

        var storagePath = EnsureManagerStorageExists(fullRootPath);
        var swapPath = Path.Combine(storagePath, SwapVersionFolderName);
        if (Directory.Exists(swapPath))
        {
            throw new IOException($"Сохранились файлы незавершённого отката: {swapPath}. Сохраните их перед повторным откатом.");
        }

        // Also check legacy parent swap path if previous was stored there.
        var previousStorageParent = Directory.GetParent(previousPath)?.FullName;
        if (!string.IsNullOrWhiteSpace(previousStorageParent) &&
            !string.Equals(previousStorageParent, storagePath, StringComparison.OrdinalIgnoreCase))
        {
            var legacySwap = Path.Combine(previousStorageParent, SwapVersionFolderName);
            if (Directory.Exists(legacySwap))
            {
                throw new IOException($"Сохранились файлы незавершённого отката: {legacySwap}. Сохраните их перед повторным откатом.");
            }
        }

        var targetPreviousBackupPath = GetPrimaryPreviousVersionStoragePath(fullRootPath);
        var serviceManager = new WindowsServiceManager();
        var processService = new ZapretProcessService();
        var stateService = new ComponentStateService(serviceManager, processService);
        var fileLockInspector = new FileLockInspectorService();

        var serviceOwned = priorState?.Service is { IsRegistered: true, BelongsToInstallation: true };
        var serviceWasRunning = serviceOwned && priorState!.Service.IsRunning;
        var manualWasRunning = !serviceOwned && priorState?.RuntimeMode == ZapretRuntimeMode.Manual;

        var preservedUserData = BackupPreservedFiles(fullRootPath, includeActiveFakes: false);
        var preservedCapabilities = LoadPreservedCapabilities(fullRootPath);
        var customProfiles = UpstreamDefaultsService.DetectCustomProfiles(fullRootPath);
        var warnings = new List<string>();

        var txPath = Path.Combine(storagePath, TransactionFileName);
        string? stagingCopy = null;
        var currentMoved = false;
        var previousMoved = false;
        var serviceStopped = false;

        try
        {
            // Stage a prepared copy of previous (on same volume if possible) so current user lists & capabilities
            // are safely applied before stopping the running Zapret!
            stagingCopy = CreateStagingDirectory(fullRootPath, storagePath, "rollback");
            CopyDirectory(previousPath, stagingCopy);
            var stagedInstallation = discoveryService.TryLoad(stagingCopy)
                ?? throw new InvalidOperationException("Не удалось подготовить резервную копию Zapret для отката.");

            ApplyPreservedUserDataAndCapabilities(
                stagingCopy,
                preservedUserData,
                preservedCapabilities,
                currentInstallation,
                stagedInstallation,
                customProfiles,
                warnings,
                isRollback: true);

            DisableInternalCheckUpdates(stagingCopy);

            var journal = CreateTransactionJournal(
                operation: "rollback",
                phase: FlowsealTransactionPhase.Prepared,
                activeRoot: fullRootPath,
                storageDir: storagePath,
                sourceVersion: currentInstallation.Version,
                targetVersion: previousInstallation.Version,
                priorState: priorState,
                effectiveReplacementProfile: effectiveReplacement,
                stagingPath: stagingCopy,
                swapPath: swapPath,
                previousBackupPath: targetPreviousBackupPath,
                retainedPreviousPath: null,
                hadPriorPreviousBackup: true);
            PersistTransactionJournal(txPath, journal);

            // Stop only necessary processes after staging & compatibility checks succeeded.
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.StoppingRuntime);
            if (serviceWasRunning)
            {
                await serviceManager.StopAsync();
                serviceStopped = true;
            }

            await processService.StopCheckUpdatesShellsAsync(currentInstallation);
            await processService.StopAsync(currentInstallation);
            await processService.StopProcessesUsingInstallationAsync(currentInstallation);
            await TryReleaseSafeLockingProcessesAsync(fileLockInspector, fullRootPath);
            await WaitForInstallationReleaseAsync(processService, currentInstallation, TimeSpan.FromSeconds(20));
            await WaitForDriverReleaseAsync(fullRootPath, TimeSpan.FromSeconds(60));
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.RuntimeStopped);

            // Move current active installation into swap-current.
            MoveOrCopyVerifiedDirectory(fullRootPath, swapPath);
            currentMoved = true;
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.ActiveMovedToBackup);

            // Move prepared rollback staging into the permanent active rootPath!
            MoveOrCopyVerifiedDirectory(stagingCopy, fullRootPath);
            previousMoved = true;
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.NewInstalled);

            // Replace old previous backup with swap-current (so reverse rollback works and only 1 backup exists).
            if (!string.Equals(previousPath, targetPreviousBackupPath, StringComparison.OrdinalIgnoreCase))
            {
                await DeleteDirectoryAsync(previousPath, cancellationToken);
            }
            else if (Directory.Exists(targetPreviousBackupPath))
            {
                await DeleteDirectoryAsync(targetPreviousBackupPath, cancellationToken);
            }

            MoveOrCopyVerifiedDirectory(swapPath, targetPreviousBackupPath);
            DisableInternalCheckUpdates(targetPreviousBackupPath);
            DisableInternalCheckUpdates(fullRootPath);

            var restoredInstallation = discoveryService.TryLoad(fullRootPath)
                ?? throw new InvalidDataException("Восстановленная сборка Zapret не прошла проверку после замены.");

            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.RestoringRuntime);
            if (priorState is not null)
            {
                await stateService.RestoreZapretRuntimeAsync(restoredInstallation, priorState, effectiveReplacement, cancellationToken);
            }
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.RuntimeRestored);

            TryDeleteFile(txPath);
            new StorageCleanupService().CleanupFlowsealStagingArtifacts(fullRootPath, storagePath);

            return new UpdateOperationResult
            {
                ActiveRootPath = fullRootPath,
                InstalledVersion = restoredInstallation.Version,
                BackupRootPath = targetPreviousBackupPath,
                ServiceWasInstalled = serviceOwned,
                ServiceWasRunning = serviceWasRunning,
                Warnings = warnings
            };
        }
        catch
        {
            if (previousMoved && Directory.Exists(fullRootPath) && Directory.Exists(swapPath))
            {
                try
                {
                    await DeleteDirectoryAsync(fullRootPath, CancellationToken.None);
                }
                catch
                {
                }
            }

            if (currentMoved && Directory.Exists(swapPath) && !Directory.Exists(fullRootPath))
            {
                try
                {
                    MoveOrCopyVerifiedDirectory(swapPath, fullRootPath);
                }
                catch
                {
                }
            }

            if (priorState is not null && Directory.Exists(fullRootPath))
            {
                try
                {
                    var original = discoveryService.TryLoad(fullRootPath);
                    if (original is not null && (serviceStopped || manualWasRunning))
                    {
                        await stateService.RestoreZapretRuntimeAsync(original, priorState, replacementProfileFileName: null, CancellationToken.None);
                    }
                }
                catch
                {
                }
            }

            SafeDeleteDirectory(stagingCopy);
            if (Directory.Exists(fullRootPath) && !Directory.Exists(swapPath))
            {
                TryDeleteFile(txPath);
            }

            throw;
        }
        // Never remove swapPath in finally: a failed recovery may leave the only surviving copy there.
    }

    public async Task<UpdateInfo> GetUpdateInfoAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetUpdateInfoFromApiAsync(currentVersion, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            try
            {
                return await GetUpdateInfoFromLegacySourcesAsync(currentVersion, cancellationToken);
            }
            catch (Exception fallbackEx) when (NetworkErrorTranslator.IsNetworkException(fallbackEx))
            {
                throw NetworkErrorTranslator.CreateGitHubException(fallbackEx, "Не удалось проверить обновления");
            }
        }
        catch (Exception ex) when (NetworkErrorTranslator.IsNetworkException(ex))
        {
            try
            {
                return await GetUpdateInfoFromLegacySourcesAsync(currentVersion, cancellationToken);
            }
            catch (Exception fallbackEx) when (NetworkErrorTranslator.IsNetworkException(fallbackEx))
            {
                throw NetworkErrorTranslator.CreateGitHubException(fallbackEx, "Не удалось проверить обновления");
            }
        }
    }

    private async Task<UpdateInfo> GetUpdateInfoFromApiAsync(string currentVersion, CancellationToken cancellationToken)
    {
        var release = await new ZapretReleaseCatalog().GetLatestStableAsync(cancellationToken);
        return new UpdateInfo
        {
            CurrentVersion = currentVersion,
            LatestVersion = release.Version,
            DownloadUrl = release.Generation is not null ? release.Archive?.DownloadUrl : null,
            DownloadDigest = release.Archive?.Digest,
            ReleasePageUrl = ReleaseBaseUrl + Uri.EscapeDataString(release.Tag)
        };
    }

    private async Task<UpdateInfo> GetUpdateInfoFromLegacySourcesAsync(string currentVersion, CancellationToken cancellationToken)
    {
        var latestVersion = (await _httpClient.GetStringAsync(VersionUrl, cancellationToken)).Trim();
        var html = await _httpClient.GetStringAsync(ExpandedAssetsUrl + latestVersion, cancellationToken);
        var match = Regex.Match(
            html,
            "href=\"(?<href>/Flowseal/zapret-discord-youtube/releases/download/[^\"]+\\.zip)\"",
            RegexOptions.IgnoreCase);

        return new UpdateInfo
        {
            CurrentVersion = currentVersion,
            LatestVersion = NormalizeReleaseTag(latestVersion),
            DownloadUrl = match.Success ? "https://github.com" + match.Groups["href"].Value : null,
            ReleasePageUrl = ReleaseBaseUrl + NormalizeReleaseTag(latestVersion)
        };
    }

    private static string NormalizeReleaseTag(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        var normalized = value.Trim();
        return normalized.StartsWith("v", StringComparison.OrdinalIgnoreCase)
            ? normalized[1..]
            : normalized;
    }

    public async Task<UpdateOperationResult> InstallFreshAsync(string selectedPath, CancellationToken cancellationToken = default)
    {
        var update = await GetUpdateInfoAsync("unknown", cancellationToken);
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
        {
            throw new InvalidOperationException("Не удалось найти ссылку на скачивание актуальной сборки zapret.");
        }

        return await InstallFreshAsync(selectedPath, update.DownloadUrl, update.LatestVersion, cancellationToken, update.DownloadDigest);
    }

    internal async Task<UpdateOperationResult> InstallFreshAsync(
        string selectedPath,
        string downloadUrl,
        string version,
        CancellationToken cancellationToken,
        string? digest)
    {
        var package = await DownloadAndExtractAsync(downloadUrl, version, cancellationToken, digest);
        try
        {
            return InstallExtractedFresh(selectedPath, package);
        }
        finally
        {
            SafeDeleteDirectory(package.TempRoot);
        }
    }

    internal UpdateOperationResult InstallFromLocalArchiveFresh(
        string selectedPath,
        string zipPath,
        string version,
        string? digest = null)
    {
        var package = ExtractAndValidateArchive(zipPath, version, digest);
        try
        {
            return InstallExtractedFresh(selectedPath, package);
        }
        finally
        {
            SafeDeleteDirectory(package.TempRoot);
        }
    }

    private UpdateOperationResult InstallExtractedFresh(string selectedPath, DownloadedPackage package)
    {
        string? staging = null;
        try
        {
            var targetRoot = ResolveFreshInstallTarget(selectedPath);
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(targetRoot))
                ?? throw new InvalidOperationException("Выберите папку установки внутри диска.");
            Directory.CreateDirectory(parent);
            staging = Path.Combine(parent, ".zapret-install-" + Guid.NewGuid().ToString("N"));
            CopyDirectory(package.SourceRoot, staging);
            DisableInternalCheckUpdates(staging);
            var emptyTarget = Directory.Exists(targetRoot);
            if (emptyTarget)
            {
                Directory.Delete(targetRoot);
            }

            try
            {
                Directory.Move(staging, targetRoot);
            }
            catch
            {
                if (emptyTarget)
                {
                    Directory.CreateDirectory(targetRoot);
                }
                throw;
            }

            var installed = new ZapretDiscoveryService().TryLoad(targetRoot);
            if (installed is not null)
            {
                new PreservedUserDataService(_appDataRootOverride).RestoreToInstallation(installed);
            }

            return new UpdateOperationResult
            {
                ActiveRootPath = targetRoot,
                InstalledVersion = package.Version,
                BackupRootPath = null,
                ServiceWasInstalled = false,
                ServiceWasRunning = false
            };
        }
        finally
        {
            SafeDeleteDirectory(staging);
        }
    }

    public Task<UpdateOperationResult> ApplyUpdateAsync(
        string rootPath,
        string downloadUrl,
        string latestVersion,
        CancellationToken cancellationToken = default,
        string? downloadDigest = null)
        => ApplyUpdateAsync(rootPath, downloadUrl, latestVersion, priorState: null, replacementProfileFileName: null, cancellationToken, downloadDigest, operationKind: "update");

    internal async Task<UpdateOperationResult> ApplyUpdateAsync(
        string rootPath,
        string downloadUrl,
        string latestVersion,
        ZapretStateSnapshot? priorState,
        string? replacementProfileFileName,
        CancellationToken cancellationToken = default,
        string? downloadDigest = null,
        string operationKind = "update")
    {
        var package = await DownloadAndExtractAsync(downloadUrl, latestVersion, cancellationToken, downloadDigest);
        try
        {
            return await ApplyExtractedUpdateAsync(rootPath, package, priorState, replacementProfileFileName, cancellationToken, operationKind);
        }
        finally
        {
            SafeDeleteDirectory(package.TempRoot);
        }
    }

    internal async Task<UpdateOperationResult> ApplyLocalArchiveUpdateAsync(
        string rootPath,
        string zipPath,
        string latestVersion,
        ZapretStateSnapshot? priorState = null,
        string? replacementProfileFileName = null,
        CancellationToken cancellationToken = default,
        string? downloadDigest = null,
        string operationKind = "update")
    {
        var package = ExtractAndValidateArchive(zipPath, latestVersion, downloadDigest);
        try
        {
            return await ApplyExtractedUpdateAsync(rootPath, package, priorState, replacementProfileFileName, cancellationToken, operationKind);
        }
        finally
        {
            SafeDeleteDirectory(package.TempRoot);
        }
    }

    private async Task<UpdateOperationResult> ApplyExtractedUpdateAsync(
        string rootPath,
        DownloadedPackage package,
        ZapretStateSnapshot? priorState,
        string? replacementProfileFileName,
        CancellationToken cancellationToken,
        string operationKind = "update")
    {
        if (!Directory.Exists(rootPath))
        {
            throw new DirectoryNotFoundException("Текущая папка zapret не найдена.");
        }

        var fullRootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        EnsureManagerIsNotRunningInside(fullRootPath);
        InspectInstallationOwnership(fullRootPath);
        RecoverIncompleteTransactionIfNeeded(fullRootPath);

        var discovery = new ZapretDiscoveryService();
        var currentInstallation = discovery.TryLoad(fullRootPath)
            ?? throw new InvalidDataException("Текущая установка Zapret не прошла проверку.");

        if (TcpProbeIpSetScope.HasPending(currentInstallation))
        {
            throw new InvalidOperationException("Во время активной IPSet-транзакции обновление Zapret запрещёно. Сначала восстановите IPSet.");
        }

        var serviceManager = new WindowsServiceManager();
        var processService = new ZapretProcessService();
        var stateService = new ComponentStateService(serviceManager, processService);
        var fileLockInspector = new FileLockInspectorService();

        var effectiveState = priorState ?? stateService.CaptureZapretState(
            currentInstallation,
            selectedProfileFileName: null,
            activeManualProfileFileName: null,
            lastStartedConfigPath: null,
            requireUnambiguousRunningProfile: false);

        if (effectiveState.Service.IsRegistered && !effectiveState.Service.BelongsToInstallation)
        {
            throw new InvalidOperationException("Служба Zapret относится к другой установке.");
        }

        var storagePath = EnsureManagerStorageExists(fullRootPath);
        var swapPath = Path.Combine(storagePath, SwapVersionFolderName);
        if (Directory.Exists(swapPath))
        {
            throw new IOException($"Обнаружены файлы незавершённой операции: {swapPath}. Сохраните или восстановите их перед обновлением.");
        }

        string? stagingPath = null;
        string? previousVersionPath = GetPrimaryPreviousVersionStoragePath(fullRootPath);
        string? retainedPreviousPath = null;
        string? busyProcessSummary = null;
        var previousVersionWasBusy = false;
        var previousVersionMoved = false;
        var stagingInstalled = false;
        var serviceStopped = false;
        var warnings = new List<string>();
        var txPath = Path.Combine(storagePath, TransactionFileName);

        try
        {
            DisableInternalCheckUpdates(fullRootPath);
            await new UpstreamDefaultsService().EnsureAsync(fullRootPath, currentInstallation.Version, cancellationToken);

            var preservedFiles = BackupPreservedFiles(fullRootPath, includeActiveFakes: true);
            var preservedCapabilities = LoadPreservedCapabilities(fullRootPath);
            var customProfiles = UpstreamDefaultsService.DetectCustomProfiles(fullRootPath);

            // Stage clean new version BEFORE stopping Zapret!
            stagingPath = CreateStagingDirectory(fullRootPath, storagePath, "update");
            CopyDirectory(package.SourceRoot, stagingPath);
            var stagedInstallation = discovery.TryLoad(stagingPath)
                ?? throw new InvalidDataException("Новая установка zapret не прошла проверку.");

            ApplyPreservedUserDataAndCapabilities(
                stagingPath,
                preservedFiles,
                preservedCapabilities,
                currentInstallation,
                stagedInstallation,
                customProfiles,
                warnings,
                isRollback: false);

            // Re-load staged installation in case a compatible custom BAT was carried over.
            stagedInstallation = discovery.TryLoad(stagingPath)
                ?? throw new InvalidDataException("Новая установка zapret не прошла проверку после переноса данных.");

            // Check required active/service profile BEFORE stopping Zapret!
            var requiredProfile = ResolveRequiredActiveProfile(effectiveState, currentInstallation);
            var effectiveReplacement = ValidateActiveProfileCompatibility(
                requiredProfile,
                stagedInstallation,
                replacementProfileFileName);

            DisableInternalCheckUpdates(stagingPath);

            var existingPrevious = ResolveStoredPreviousVersionPath(fullRootPath);
            var hasExistingPrevious = !string.IsNullOrWhiteSpace(existingPrevious) && Directory.Exists(existingPrevious);
            if (hasExistingPrevious)
            {
                retainedPreviousPath = Path.Combine(storagePath, "previous.retained-" + Guid.NewGuid().ToString("N"));
            }

            var journal = CreateTransactionJournal(
                operation: operationKind,
                phase: FlowsealTransactionPhase.Prepared,
                activeRoot: fullRootPath,
                storageDir: storagePath,
                sourceVersion: currentInstallation.Version,
                targetVersion: stagedInstallation.Version,
                priorState: effectiveState,
                effectiveReplacementProfile: effectiveReplacement,
                stagingPath: stagingPath,
                swapPath: null,
                previousBackupPath: previousVersionPath,
                retainedPreviousPath: retainedPreviousPath,
                hadPriorPreviousBackup: hasExistingPrevious);
            PersistTransactionJournal(txPath, journal);

            // Stop ONLY what needs to be stopped right before swap.
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.StoppingRuntime);
            if (effectiveState.Service.IsRegistered && effectiveState.Service.BelongsToInstallation && effectiveState.Service.IsRunning)
            {
                await serviceManager.StopAsync();
                serviceStopped = true;
            }

            await processService.StopCheckUpdatesShellsAsync(currentInstallation);
            await processService.StopAsync(currentInstallation);
            await processService.StopProcessesUsingInstallationAsync(currentInstallation);
            await TryReleaseSafeLockingProcessesAsync(fileLockInspector, fullRootPath);
            await WaitForInstallationReleaseAsync(processService, currentInstallation, TimeSpan.FromSeconds(20));
            await WaitForDriverReleaseAsync(fullRootPath, TimeSpan.FromSeconds(60));
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.RuntimeStopped);

            // Retain any existing previous backup until the new active installation is confirmed.
            if (hasExistingPrevious && !string.IsNullOrWhiteSpace(retainedPreviousPath))
            {
                MoveOrCopyVerifiedDirectory(existingPrevious!, retainedPreviousPath);
                journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.PreviousRotated);
            }

            // Move current active installation into previous backup slot.
            if (ArePathsOnSameVolume(fullRootPath, previousVersionPath))
            {
                try
                {
                    Directory.Move(fullRootPath, previousVersionPath);
                    previousVersionMoved = true;
                    DisableInternalCheckUpdates(previousVersionPath);
                }
                catch (Exception ex) when (IsFolderBusyException(ex))
                {
                    await TryReleaseBlockingProcessesAsync(fileLockInspector, fullRootPath, cancellationToken);
                    if (TryMoveDirectory(fullRootPath, previousVersionPath))
                    {
                        previousVersionMoved = true;
                        DisableInternalCheckUpdates(previousVersionPath);
                    }
                    else
                    {
                        busyProcessSummary = BuildBusyProcessSummary(fileLockInspector, fullRootPath);
                        throw CreateBusyPreviousVersionException(busyProcessSummary, ex);
                    }
                }
            }
            else
            {
                CopyDirectoryVerified(fullRootPath, previousVersionPath);
                previousVersionMoved = true;
                DisableInternalCheckUpdates(previousVersionPath);
                var pendingDeletePath = await DeleteDirectoryAsync(fullRootPath, cancellationToken);
                if (!string.IsNullOrWhiteSpace(pendingDeletePath))
                {
                    previousVersionWasBusy = true;
                    busyProcessSummary = BuildBusyProcessSummary(fileLockInspector, fullRootPath);
                    throw CreateBusyPreviousVersionException(busyProcessSummary, new IOException("Старая папка занята."));
                }
            }
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.ActiveMovedToBackup);

            // Move prepared staging into the PERMANENT active rootPath!
            MoveOrCopyVerifiedDirectory(stagingPath, fullRootPath);
            stagingInstalled = true;
            DisableInternalCheckUpdates(fullRootPath);
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.NewInstalled);

            var activeInstallation = discovery.TryLoad(fullRootPath)
                ?? throw new InvalidDataException("Установленная сборка Zapret не прошла финальную проверку.");

            // Restore exact prior runtime state (running service, stopped service, manual profile, or stopped).
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.RestoringRuntime);
            await stateService.RestoreZapretRuntimeAsync(activeInstallation, effectiveState, effectiveReplacement, cancellationToken);
            journal = AdvanceTransactionPhase(txPath, journal, FlowsealTransactionPhase.RuntimeRestored);

            // Committed: clean up retained older backup and transaction journal.
            SafeDeleteDirectory(retainedPreviousPath);
            TryDeleteFile(txPath);
            TryDeleteLegacyManagerStorageIfEmpty(fullRootPath);
            new StorageCleanupService().CleanupFlowsealStagingArtifacts(fullRootPath, storagePath);

            return new UpdateOperationResult
            {
                ActiveRootPath = fullRootPath,
                InstalledVersion = activeInstallation.Version,
                BackupRootPath = previousVersionPath,
                PreviousVersionWasBusy = previousVersionWasBusy,
                PreviousVersionBusyProcessSummary = busyProcessSummary,
                ServiceWasInstalled = effectiveState.Service.IsRegistered && effectiveState.Service.BelongsToInstallation,
                ServiceWasRunning = effectiveState.Service.IsRegistered && effectiveState.Service.BelongsToInstallation && effectiveState.Service.IsRunning,
                Warnings = warnings
            };
        }
        catch (Exception ex)
        {
            if (stagingInstalled && Directory.Exists(fullRootPath))
            {
                try
                {
                    if (effectiveState.Service.IsRegistered && effectiveState.Service.BelongsToInstallation)
                    {
                        await serviceManager.StopAsync();
                    }

                    var failedInstall = discovery.TryLoad(fullRootPath);
                    if (failedInstall is not null)
                    {
                        await processService.StopAsync(failedInstall);
                    }

                    await DeleteDirectoryAsync(fullRootPath, CancellationToken.None);
                }
                catch (Exception stopError)
                {
                    throw new InvalidOperationException(
                        "Не удалось откатить новую сборку после ошибки. Резервная копия сохранена для ручного восстановления.",
                        new AggregateException(ex, stopError));
                }
            }

            if (previousVersionMoved &&
                Directory.Exists(previousVersionPath) &&
                !Directory.Exists(fullRootPath))
            {
                try
                {
                    MoveOrCopyVerifiedDirectory(previousVersionPath, fullRootPath);
                }
                catch
                {
                }
            }

            if (retainedPreviousPath is not null &&
                Directory.Exists(retainedPreviousPath) &&
                !Directory.Exists(previousVersionPath))
            {
                try
                {
                    MoveOrCopyVerifiedDirectory(retainedPreviousPath, previousVersionPath);
                }
                catch
                {
                }
            }

            if (Directory.Exists(fullRootPath))
            {
                try
                {
                    var original = discovery.TryLoad(fullRootPath);
                    if (original is not null &&
                        (serviceStopped || effectiveState.RuntimeMode == ZapretRuntimeMode.Manual))
                    {
                        await stateService.RestoreZapretRuntimeAsync(original, effectiveState, replacementProfileFileName: null, CancellationToken.None);
                    }
                }
                catch (Exception restoreError)
                {
                    throw new InvalidOperationException(
                        "Не удалось восстановить рабочее состояние исходной сборки.",
                        new AggregateException(ex, restoreError));
                }
            }

            SafeDeleteDirectory(stagingPath);
            if (Directory.Exists(fullRootPath))
            {
                TryDeleteFile(txPath);
            }

            throw CreateFriendlyUpdateException(ex);
        }
    }

    internal static ConfigProfile? ResolveServiceProfile(ZapretInstallation installation, ServiceStatusInfo status) =>
        installation.Profiles.FirstOrDefault(profile =>
            string.Equals(profile.FileName, status.ProfileToken, StringComparison.OrdinalIgnoreCase))
        ?? installation.Profiles.FirstOrDefault(profile =>
            string.Equals(profile.Name, status.ProfileName, StringComparison.OrdinalIgnoreCase));

    private static ConfigProfile? ResolveRequiredActiveProfile(ZapretStateSnapshot? state, ZapretInstallation installation)
    {
        if (state is null)
        {
            return null;
        }

        if (state.Service.IsRegistered && state.Service.BelongsToInstallation)
        {
            return ComponentStateService.ResolveServiceProfile(installation, state.Service)
                ?? throw new InvalidOperationException("Не удалось определить исходный профиль службы Zapret.");
        }

        if (state.RuntimeMode == ZapretRuntimeMode.Manual)
        {
            return ComponentStateService.FindProfile(installation, state.RunningProfileFileName)
                ?? throw new InvalidOperationException("Не удалось определить исходный активный профиль Zapret.");
        }

        return null;
    }

    private static string? ValidateActiveProfileCompatibility(
        ConfigProfile? requiredActiveProfile,
        ZapretInstallation targetInstallation,
        string? replacementProfileFileName)
    {
        if (requiredActiveProfile is null)
        {
            return null;
        }

        var directMatch = targetInstallation.Profiles.FirstOrDefault(profile =>
            string.Equals(profile.FileName, requiredActiveProfile.FileName, StringComparison.OrdinalIgnoreCase));
        if (directMatch is not null)
        {
            return directMatch.FileName;
        }

        if (!string.IsNullOrWhiteSpace(replacementProfileFileName))
        {
            var chosen = ComponentStateService.FindProfile(targetInstallation, replacementProfileFileName)
                ?? throw new ArgumentException($"Выбранный профиль замены «{replacementProfileFileName}» отсутствует в Zapret {targetInstallation.Version}.");
            return chosen.FileName;
        }

        throw new MissingActiveProfileException(
            requiredActiveProfile.FileName,
            requiredActiveProfile.Name,
            targetInstallation.Version,
            targetInstallation.Profiles.Select(profile => profile.FileName).ToArray());
    }

    private async Task<DownloadedPackage> DownloadAndExtractAsync(
        string downloadUrl,
        string latestVersion,
        CancellationToken cancellationToken,
        string? digest)
    {
        if (ReleaseVersion.Parse(latestVersion) is not { } expected ||
            !Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri))
        {
            throw new InvalidDataException("Ссылка или версия релиза Zapret недействительна.");
        }

        var assetName = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        if (!assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            !(ZapretReleaseCatalog.IsOfficialDownload(downloadUrl, latestVersion, assetName) ||
              ZapretReleaseCatalog.IsOfficialDownload(downloadUrl, $"v{latestVersion}", assetName)))
        {
            throw new InvalidDataException("Архив не относится к официальному релизу Flowseal.");
        }

        var tempRoot = Path.Combine(AppDataPaths.GetTempWorkDirectory(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var zipPath = Path.Combine(tempRoot, "zapret-update.zip");
        try
        {
            await using (var stream = await _httpClient.GetStreamAsync(uri, cancellationToken))
            await using (var output = File.Create(zipPath))
            {
                await stream.CopyToAsync(output, cancellationToken);
            }

            await PortableExecutableValidator.VerifySha256DigestAsync(zipPath, digest, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var extractPath = Path.Combine(tempRoot, "extract");
            ZipFile.ExtractToDirectory(zipPath, extractPath, overwriteFiles: false);
            var sourceRoot = FindExtractedRoot(extractPath);
            ValidateExtractedPackage(sourceRoot, expected);
            UpstreamDefaultsService.Capture(sourceRoot);
            return new DownloadedPackage(tempRoot, sourceRoot, latestVersion);
        }
        catch (Exception ex) when (NetworkErrorTranslator.IsNetworkException(ex) && !cancellationToken.IsCancellationRequested)
        {
            SafeDeleteDirectory(tempRoot);
            throw NetworkErrorTranslator.CreateGitHubException(ex, "Не удалось скачать сборку Zapret");
        }
        catch
        {
            SafeDeleteDirectory(tempRoot);
            throw;
        }
    }

    private static DownloadedPackage ExtractAndValidateArchive(string zipPath, string expectedVersion, string? digest)
    {
        if (ReleaseVersion.Parse(expectedVersion) is not { } expected)
        {
            throw new InvalidDataException("Недопустимая версия архива Zapret.");
        }

        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException("Архив Zapret не найден.", zipPath);
        }

        PortableExecutableValidator.VerifySha256DigestAsync(zipPath, digest).GetAwaiter().GetResult();

        var tempRoot = Path.Combine(AppDataPaths.GetTempWorkDirectory(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var extractPath = Path.Combine(tempRoot, "extract");
        try
        {
            ZipFile.ExtractToDirectory(zipPath, extractPath, overwriteFiles: false);
            var sourceRoot = FindExtractedRoot(extractPath);
            ValidateExtractedPackage(sourceRoot, expected);
            UpstreamDefaultsService.Capture(sourceRoot);
            return new DownloadedPackage(tempRoot, sourceRoot, expectedVersion);
        }
        catch
        {
            SafeDeleteDirectory(tempRoot);
            throw;
        }
    }

    private static void ValidateExtractedPackage(string sourceRoot, ReleaseVersion expected)
    {
        var report = new ZapretDiscoveryService().ValidateInstallation(sourceRoot);
        if (!report.IsCompatible || report.Installation is null)
        {
            throw new InvalidDataException($"Распакованная сборка Zapret не прошла проверку целостности: {report.PrimaryMessage}");
        }

        var installation = report.Installation;
        if (installation.Profiles.Count == 0 ||
            installation.Engine.Generation != expected.Core.Major ||
            ReleaseVersion.Parse(installation.Version) is not { } actualVersion ||
            expected.CompareTo(actualVersion) != 0)
        {
            throw new InvalidDataException("Версия или структура распакованной сборки не соответствует релизу.");
        }
    }

    private static string FindExtractedRoot(string extractPath)
    {
        if (ZapretDiscoveryService.ResolveExecutable(extractPath, out _) is not null)
        {
            return extractPath;
        }

        var candidate = Directory
            .EnumerateDirectories(extractPath, "*", SearchOption.AllDirectories)
            .FirstOrDefault(path => ZapretDiscoveryService.ResolveExecutable(path, out _) is not null);

        if (candidate is null)
        {
            throw new InvalidOperationException("Не удалось найти распакованную сборку zapret.");
        }

        return candidate;
    }

    internal static Dictionary<string, byte[]> BackupPreservedFiles(string rootPath, bool includeActiveFakes = true)
    {
        var backup = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        var upstreamCandidates = UpstreamDefaultsService.RelativePaths
            .Where(relative =>
                (includeActiveFakes || !relative.StartsWith(@"bin\", StringComparison.OrdinalIgnoreCase)) &&
                UpstreamDefaultsService.ShouldPreserve(rootPath, relative));

        foreach (var relativePath in PreservedRelativePaths.Concat(upstreamCandidates))
        {
            var fullPath = Path.Combine(rootPath, relativePath);
            if (File.Exists(fullPath))
            {
                backup[relativePath] = ReadAllBytesWithRetries(fullPath, TimeSpan.FromSeconds(10));
            }
        }

        return backup;
    }

    internal static void RestorePreservedFiles(
        string rootPath,
        IReadOnlyDictionary<string, byte[]> backup,
        ZapretInstallation? stagedInstallation = null)
    {
        var capabilities = LoadPreservedCapabilities(rootPath);
        RestorePreservedFilesCore(rootPath, backup, stagedInstallation, capabilities, out var updatedCapabilities);
        if (updatedCapabilities is not null)
        {
            SavePreservedCapabilities(rootPath, updatedCapabilities);
        }
    }

    private static void ApplyPreservedUserDataAndCapabilities(
        string stagedRoot,
        IReadOnlyDictionary<string, byte[]> preservedFiles,
        PreservedCapabilities? priorCapabilities,
        ZapretInstallation sourceInstallation,
        ZapretInstallation targetInstallation,
        IReadOnlyList<(string FileName, string FullPath, bool IsUserCreated)> customProfiles,
        List<string> warnings,
        bool isRollback)
    {
        RestorePreservedFilesCore(stagedRoot, preservedFiles, targetInstallation, priorCapabilities, out var nextCapabilities);
        if (nextCapabilities is not null)
        {
            SavePreservedCapabilities(stagedRoot, nextCapabilities);
        }

        if (isRollback)
        {
            // Also carry over Active Fakes ONLY if the source fake matches a candidate .bin present in targetInstallation.
            var fakes = new ActiveFakesService();
            var targetCandidates = fakes.GetCandidates(stagedRoot).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var discordCandidate = fakes.Detect(sourceInstallation.RootPath, ActiveFakesService.Discord);
            var gameCandidate = fakes.Detect(sourceInstallation.RootPath, ActiveFakesService.Game);
            var applyDiscord = discordCandidate is not null && targetCandidates.Contains(discordCandidate) &&
                UpstreamDefaultsService.ShouldPreserve(sourceInstallation.RootPath, @"bin\" + ActiveFakesService.Discord)
                ? discordCandidate : null;
            var applyGame = gameCandidate is not null && targetCandidates.Contains(gameCandidate) &&
                UpstreamDefaultsService.ShouldPreserve(sourceInstallation.RootPath, @"bin\" + ActiveFakesService.Game)
                ? gameCandidate : null;
            if (applyDiscord is not null || applyGame is not null)
            {
                fakes.ApplySelection(stagedRoot, applyDiscord, applyGame);
            }
        }

        if (customProfiles.Count > 0)
        {
            var backupDir = Path.Combine(stagedRoot, ManagerStorageFolderName, "preserved-custom-profiles",
                SanitizePathSegment(sourceInstallation.Version));
            Directory.CreateDirectory(backupDir);
            var sameGeneration = sourceInstallation.Engine.Generation == targetInstallation.Engine.Generation;

            foreach (var (fileName, fullPath, isUserCreated) in customProfiles)
            {
                var backupCopy = Path.Combine(backupDir, fileName);
                File.Copy(fullPath, backupCopy, overwrite: true);

                var destinationInRoot = Path.Combine(stagedRoot, fileName);
                if (isUserCreated && sameGeneration && !File.Exists(destinationInRoot))
                {
                    var text = File.ReadAllText(fullPath);
                    if (text.Contains(targetInstallation.Engine.ExecutableName, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Copy(fullPath, destinationInRoot, overwrite: false);
                        continue;
                    }
                }

                warnings.Add($"Пользовательский профиль «{fileName}» сохранён в резервной копии (.zapret-manager\\preserved-custom-profiles).");
            }
        }
    }

    private static void RestorePreservedFilesCore(
        string rootPath,
        IReadOnlyDictionary<string, byte[]> backup,
        ZapretInstallation? stagedInstallation,
        PreservedCapabilities? priorCapabilities,
        out PreservedCapabilities? updatedCapabilities)
    {
        var tcpDeferred = priorCapabilities?.CustomTcpPorts;
        var udpDeferred = priorCapabilities?.CustomUdpPorts;
        var youtubeDeferred = priorCapabilities?.YouTubeWsMode;

        foreach (var (relativePath, bytes) in backup)
        {
            if (stagedInstallation is not null && relativePath.Equals(GameModeService.RelativePath, StringComparison.OrdinalIgnoreCase))
            {
                var game = GameModeService.Parse(Encoding.ASCII.GetString(bytes).Split('\n'), advanced: true);
                if (!stagedInstallation.Engine.SupportsAdvancedGameFilter)
                {
                    if (game.Tcp != GameModeService.DefaultPorts) tcpDeferred = game.Tcp;
                    if (game.Udp != GameModeService.DefaultPorts) udpDeferred = game.Udp;
                    game = new GameModeService.Settings(game.Mode, GameModeService.DefaultPorts, GameModeService.DefaultPorts);
                }
                else
                {
                    var tcp = game.Tcp == GameModeService.DefaultPorts && !string.IsNullOrWhiteSpace(tcpDeferred)
                        ? tcpDeferred : game.Tcp;
                    var udp = game.Udp == GameModeService.DefaultPorts && !string.IsNullOrWhiteSpace(udpDeferred)
                        ? udpDeferred : game.Udp;
                    game = new GameModeService.Settings(game.Mode, tcp, udp);
                    tcpDeferred = null;
                    udpDeferred = null;
                }

                new GameModeService().Save(stagedInstallation, game);
                continue;
            }

            if (stagedInstallation is not null && relativePath.Equals(YouTubeWsService.RelativePath, StringComparison.OrdinalIgnoreCase))
            {
                var mode = YouTubeWsService.Parse(Encoding.ASCII.GetString(bytes).Split('\n'));
                if (stagedInstallation.Engine.SupportsYouTubeWs)
                {
                    new YouTubeWsService().SetMode(stagedInstallation, mode);
                    youtubeDeferred = null;
                }
                else
                {
                    youtubeDeferred = mode;
                }

                continue;
            }

            var fullPath = Path.Combine(rootPath, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllBytes(fullPath, bytes);
        }

        // If target supports YouTube WS and source didn't have youtube_ws.enabled, restore deferred YouTube WS mode!
        if (stagedInstallation is not null &&
            stagedInstallation.Engine.SupportsYouTubeWs &&
            !backup.ContainsKey(YouTubeWsService.RelativePath) &&
            !string.IsNullOrWhiteSpace(youtubeDeferred) &&
            YouTubeWsService.IsValid(youtubeDeferred))
        {
            new YouTubeWsService().SetMode(stagedInstallation, youtubeDeferred);
            youtubeDeferred = null;
        }

        // Same for deferred custom GameFilter ports when returning from a legacy version where game_filter.enabled was deleted (disabled).
        if (stagedInstallation is not null &&
            stagedInstallation.Engine.SupportsAdvancedGameFilter &&
            !backup.ContainsKey(GameModeService.RelativePath) &&
            (!string.IsNullOrWhiteSpace(tcpDeferred) || !string.IsNullOrWhiteSpace(udpDeferred)))
        {
            var current = new GameModeService().Read(stagedInstallation);
            new GameModeService().Save(stagedInstallation, new GameModeService.Settings(
                current.Mode,
                tcpDeferred ?? current.Tcp,
                udpDeferred ?? current.Udp));
            tcpDeferred = null;
            udpDeferred = null;
        }

        updatedCapabilities = (!string.IsNullOrWhiteSpace(tcpDeferred) ||
                               !string.IsNullOrWhiteSpace(udpDeferred) ||
                               !string.IsNullOrWhiteSpace(youtubeDeferred))
            ? new PreservedCapabilities(tcpDeferred, udpDeferred, youtubeDeferred)
            : null;
    }

    private static PreservedCapabilities? LoadPreservedCapabilities(string rootPath)
    {
        try
        {
            var path = Path.Combine(rootPath, PreservedCapabilitiesRelativePath);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<PreservedCapabilities>(File.ReadAllBytes(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void SavePreservedCapabilities(string rootPath, PreservedCapabilities capabilities)
    {
        var path = Path.Combine(rootPath, PreservedCapabilitiesRelativePath);
        AtomicFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(capabilities, JsonOptions));
    }

    private static string CreateStagingDirectory(string activeRootPath, string storagePath, string label)
    {
        var parentDir = Directory.GetParent(activeRootPath)?.FullName;
        var suffix = $".zapret-staging-{label}-{Guid.NewGuid():N}";
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            var sameVolumeStaging = Path.Combine(parentDir, suffix);
            try
            {
                Directory.CreateDirectory(sameVolumeStaging);
                return sameVolumeStaging;
            }
            catch
            {
            }
        }

        var fallback = Path.Combine(storagePath, $"staging-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static void MoveOrCopyVerifiedDirectory(string sourcePath, string destinationPath)
    {
        var destinationParent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationPath)));
        if (!string.IsNullOrWhiteSpace(destinationParent))
        {
            Directory.CreateDirectory(destinationParent);
        }

        if (ArePathsOnSameVolume(sourcePath, destinationPath))
        {
            Directory.Move(sourcePath, destinationPath);
            return;
        }

        CopyDirectoryVerified(sourcePath, destinationPath);
        DeleteDirectoryTree(sourcePath);
    }

    private static void CopyDirectoryVerified(string sourcePath, string destinationPath)
    {
        CopyDirectory(sourcePath, destinationPath);
        var marker = Path.Combine(destinationPath, CopyCompleteMarkerName);
        File.WriteAllText(marker, DateTimeOffset.UtcNow.ToString("O"));
    }

    private static void CopyDirectory(string sourcePath, string destinationPath)
    {
        foreach (var directory in Directory.EnumerateDirectories(sourcePath, "*", SearchOption.AllDirectories))
        {
            if (StorageCleanupService.IsReparsePoint(directory)) continue;
            var relative = Path.GetRelativePath(sourcePath, directory);
            Directory.CreateDirectory(Path.Combine(destinationPath, relative));
        }

        foreach (var file in Directory.EnumerateFiles(sourcePath, "*", SearchOption.AllDirectories))
        {
            if (StorageCleanupService.IsReparsePoint(file)) continue;
            var relative = Path.GetRelativePath(sourcePath, file);
            var destination = Path.Combine(destinationPath, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static string ResolveFreshInstallTarget(string selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            throw new InvalidOperationException("Не выбрана папка для установки zapret.");
        }

        var fullSelectedPath = Path.GetFullPath(selectedPath);
        if (!Directory.Exists(fullSelectedPath))
        {
            Directory.CreateDirectory(fullSelectedPath);
        }

        if (!Directory.EnumerateFileSystemEntries(fullSelectedPath).Any())
        {
            return fullSelectedPath;
        }

        return GetUniquePath(Path.Combine(fullSelectedPath, "Zapret"));
    }

    private static string SanitizePathSegment(string value)
    {
        var cleaned = string.Concat(value.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch))).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "unknown" : cleaned;
    }

    private string GetManagerStoragePath(string rootPath)
    {
        var previousVersionsRoot = AppDataPaths.GetPreviousVersionsDirectory(_appDataRootOverride);
        var storageKey = BuildRootStorageKey(rootPath);
        return Path.Combine(previousVersionsRoot, storageKey);
    }

    private string GetLegacyParentManagerStoragePath(string rootPath)
    {
        var previousVersionsRoot = AppDataPaths.GetPreviousVersionsDirectory(_appDataRootOverride);
        var storageKey = BuildLegacyParentStorageKey(rootPath);
        return Path.Combine(previousVersionsRoot, storageKey);
    }

    private string GetPrimaryPreviousVersionStoragePath(string rootPath)
        => Path.Combine(GetManagerStoragePath(rootPath), PreviousVersionFolderName);

    private string EnsureManagerStorageExists(string rootPath)
    {
        var storagePath = GetManagerStoragePath(rootPath);
        Directory.CreateDirectory(storagePath);
        return storagePath;
    }

    private static string GetLegacyManagerStoragePath(string rootPath)
    {
        var rootDirectory = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)))?.FullName;
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new InvalidOperationException("Не удалось определить папку хранения служебных данных zapret.");
        }

        return Path.Combine(rootDirectory, ManagerStorageFolderName);
    }

    private static string GetLegacyPreviousVersionStoragePath(string rootPath)
        => Path.Combine(GetLegacyManagerStoragePath(rootPath), PreviousVersionFolderName);

    private static bool IsValidStoredPreviousVersion(string path)
        => ZapretDiscoveryService.ResolveExecutable(path, out _) is not null;

    private IEnumerable<string> EnumerateStoredPreviousVersionPaths(string rootPath)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in new[]
        {
            GetPrimaryPreviousVersionStoragePath(rootPath),
            Path.Combine(GetLegacyParentManagerStoragePath(rootPath), PreviousVersionFolderName),
            GetLegacyPreviousVersionStoragePath(rootPath)
        })
        {
            if (seen.Add(candidate) && Directory.Exists(candidate))
            {
                yield return candidate;
            }
        }
    }

    private string? ResolveStoredPreviousVersionPath(string rootPath)
    {
        var primaryPath = GetPrimaryPreviousVersionStoragePath(rootPath);
        if (IsValidStoredPreviousVersion(primaryPath))
        {
            return primaryPath;
        }

        var legacyParentPath = Path.Combine(GetLegacyParentManagerStoragePath(rootPath), PreviousVersionFolderName);
        if (IsValidStoredPreviousVersion(legacyParentPath))
        {
            return legacyParentPath;
        }

        var legacySiblingPath = GetLegacyPreviousVersionStoragePath(rootPath);
        if (!IsValidStoredPreviousVersion(legacySiblingPath))
        {
            TryDeleteLegacyManagerStorageIfEmpty(rootPath);
            return null;
        }

        try
        {
            EnsureManagerStorageExists(rootPath);
            if (!Directory.Exists(primaryPath))
            {
                MoveOrCopyVerifiedDirectory(legacySiblingPath, primaryPath);
                TryDeleteLegacyManagerStorageIfEmpty(rootPath);
                return primaryPath;
            }
        }
        catch
        {
        }

        return legacySiblingPath;
    }

    private static void TryDeleteLegacyManagerStorageIfEmpty(string rootPath)
    {
        try
        {
            var legacyRoot = GetLegacyManagerStoragePath(rootPath);
            if (!Directory.Exists(legacyRoot) || Directory.EnumerateFileSystemEntries(legacyRoot).Any())
            {
                return;
            }

            Directory.Delete(legacyRoot, recursive: false);
        }
        catch
        {
        }
    }

    private static string BuildRootStorageKey(string rootPath)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)).Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "root-" + Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }

    private static string BuildLegacyParentStorageKey(string rootPath)
    {
        var parentDirectory = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)))?.FullName
            ?? Path.GetFullPath(rootPath);
        var normalized = parentDirectory.Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }

    internal string GetTransactionFilePath(string rootPath)
        => Path.Combine(GetManagerStoragePath(rootPath), TransactionFileName);

    internal string GetStorageDirectoryForRoot(string rootPath)
        => GetManagerStoragePath(rootPath);

    private static FlowsealTransactionJournal CreateTransactionJournal(
        string operation,
        string phase,
        string activeRoot,
        string storageDir,
        string sourceVersion,
        string targetVersion,
        ZapretStateSnapshot? priorState,
        string? effectiveReplacementProfile,
        string? stagingPath,
        string? swapPath,
        string? previousBackupPath,
        string? retainedPreviousPath,
        bool hadPriorPreviousBackup)
    {
        using var proc = Process.GetCurrentProcess();
        var now = DateTimeOffset.UtcNow;
        return new FlowsealTransactionJournal(
            TransactionId: Guid.NewGuid().ToString("N"),
            InstallationId: Path.TrimEndingDirectorySeparator(Path.GetFullPath(activeRoot)) + "|" + sourceVersion,
            Operation: operation,
            Phase: phase,
            ActiveRootPath: Path.TrimEndingDirectorySeparator(Path.GetFullPath(activeRoot)),
            StorageDirectoryPath: Path.TrimEndingDirectorySeparator(Path.GetFullPath(storageDir)),
            SourceVersion: sourceVersion,
            TargetVersion: targetVersion,
            PriorState: priorState,
            EffectiveReplacementProfile: effectiveReplacementProfile,
            StagingPath: stagingPath,
            SwapPath: swapPath,
            PreviousBackupPath: previousBackupPath,
            RetainedPreviousPath: retainedPreviousPath,
            HadPriorPreviousBackup: hadPriorPreviousBackup,
            OwnerPid: proc.Id,
            OwnerStartTicks: proc.StartTime.ToUniversalTime().Ticks,
            CreatedAtUtc: now,
            UpdatedAtUtc: now);
    }

    private static void PersistTransactionJournal(string txPath, FlowsealTransactionJournal journal)
        => AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(journal, JsonOptions));

    private static FlowsealTransactionJournal AdvanceTransactionPhase(
        string txPath,
        FlowsealTransactionJournal journal,
        string nextPhase)
    {
        var updated = journal with { Phase = nextPhase, UpdatedAtUtc = DateTimeOffset.UtcNow };
        PersistTransactionJournal(txPath, updated);
        return updated;
    }

    private static bool IsProcessAlive(int pid, long startTicks)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited && proc.StartTime.ToUniversalTime().Ticks == startTicks;
        }
        catch
        {
            return false;
        }
    }

    private static string GetUniquePath(string preferredPath)
    {
        if (!Directory.Exists(preferredPath) && !File.Exists(preferredPath))
        {
            return preferredPath;
        }

        var parent = Path.GetDirectoryName(preferredPath) ?? Directory.GetCurrentDirectory();
        var baseName = Path.GetFileName(preferredPath);
        var counter = 2;

        while (true)
        {
            var candidate = Path.Combine(parent, $"{baseName} ({counter})");
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
            {
                return candidate;
            }

            counter++;
        }
    }

    private static void SafeDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path) || StorageCleanupService.IsReparsePoint(path))
        {
            return;
        }

        try
        {
            DeleteDirectoryTree(path);
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    internal static void DisableInternalCheckUpdates(string rootPath)
    {
        var flagPath = Path.Combine(rootPath, "utils", "check_updates.enabled");
        if (!File.Exists(flagPath))
        {
            return;
        }

        var started = DateTime.UtcNow;
        while (true)
        {
            try
            {
                File.Delete(flagPath);
                return;
            }
            catch (IOException) when (DateTime.UtcNow - started < TimeSpan.FromSeconds(8))
            {
                Thread.Sleep(250);
            }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow - started < TimeSpan.FromSeconds(8))
            {
                Thread.Sleep(250);
            }
            catch
            {
                return;
            }
        }
    }

    private static void EnsureManagerIsNotRunningInside(string rootPath)
    {
        var currentExePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExePath))
        {
            return;
        }

        var fullRootPath = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullExePath = Path.GetFullPath(currentExePath);

        if (fullExePath.StartsWith(fullRootPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Менеджер запущен из папки текущей сборки zapret. Переместите Zapret Manager в другую папку и повторите обновление.");
        }
    }

    private static byte[] ReadAllBytesWithRetries(string path, TimeSpan timeout)
    {
        var started = DateTime.UtcNow;
        while (true)
        {
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (IOException) when (DateTime.UtcNow - started < timeout)
            {
                Thread.Sleep(350);
            }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow - started < timeout)
            {
                Thread.Sleep(350);
            }
        }
    }

    private static async Task<bool> TryDeleteDirectoryWithRetriesAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                DeleteDirectoryTree(path);
                return true;
            }
            catch (IOException) when (DateTime.UtcNow - started < timeout)
            {
                await Task.Delay(350, cancellationToken);
            }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow - started < timeout)
            {
                await Task.Delay(350, cancellationToken);
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }

            if (DateTime.UtcNow - started >= timeout)
            {
                return false;
            }
        }
    }

    private static async Task<string?> DeleteDirectoryAsync(string rootPath, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(rootPath))
        {
            return null;
        }

        var deleted = await TryDeleteDirectoryWithRetriesAsync(rootPath, TimeSpan.FromSeconds(12), cancellationToken);
        if (deleted)
        {
            return null;
        }

        var pendingDeletePath = $"{rootPath}.delete-{DateTime.Now:yyyyMMdd-HHmmss}";
        if (Directory.Exists(pendingDeletePath))
        {
            pendingDeletePath = $"{pendingDeletePath}-{Guid.NewGuid():N}";
        }

        try
        {
            Directory.Move(rootPath, pendingDeletePath);
        }
        catch
        {
            StartBackgroundDelete(rootPath);
            return rootPath;
        }

        deleted = await TryDeleteDirectoryWithRetriesAsync(pendingDeletePath, TimeSpan.FromSeconds(8), cancellationToken);
        if (deleted)
        {
            return null;
        }

        StartBackgroundDelete(pendingDeletePath);
        return pendingDeletePath;
    }

    private static async Task WaitForInstallationReleaseAsync(ZapretProcessService processService, ZapretInstallation installation, TimeSpan timeout)
    {
        var startedAt = DateTime.UtcNow;
        while (DateTime.UtcNow - startedAt < timeout)
        {
            if (processService.GetRunningProcessCount(installation) == 0 &&
                processService.GetProcessCountUsingInstallation(installation) == 0)
            {
                return;
            }

            await Task.Delay(500);
        }
    }

    private static bool IsFolderBusyException(Exception exception)
    {
        if (exception is UnauthorizedAccessException)
        {
            return true;
        }

        if (exception is not IOException)
        {
            return false;
        }

        return exception.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("используется другим процессом", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("не удается получить доступ к файлу", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("процесс не может получить доступ", StringComparison.OrdinalIgnoreCase);
    }

    private static Exception CreateFriendlyUpdateException(Exception exception)
    {
        return IsFolderBusyException(exception)
            ? new InvalidOperationException(
                "Не удалось обновить сборку zapret, потому что старая папка занята другим процессом. Закройте окна cmd или PowerShell, Проводник и другие программы, открытые из этой папки, затем повторите обновление.",
                exception)
            : exception;
    }

    private static async Task TryReleaseSafeLockingProcessesAsync(FileLockInspectorService fileLockInspector, string rootPath)
    {
        var lockingProcesses = fileLockInspector.FindLockingProcesses(rootPath);
        if (lockingProcesses.Count == 0)
        {
            return;
        }

        await fileLockInspector.CloseSafeProcessesAsync(lockingProcesses, rootPath);
        await Task.Delay(700);
    }

    private static async Task TryReleaseBlockingProcessesAsync(
        FileLockInspectorService fileLockInspector,
        string rootPath,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await TryReleaseSafeLockingProcessesAsync(fileLockInspector, rootPath);

            if (fileLockInspector.FindLockingProcesses(rootPath).Count == 0)
            {
                return;
            }

            await Task.Delay(700, cancellationToken);
        }
    }

    private static bool TryMoveDirectory(string sourcePath, string destinationPath)
    {
        try
        {
            Directory.Move(sourcePath, destinationPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ArePathsOnSameVolume(string sourcePath, string destinationPath)
    {
        try
        {
            var sourceRoot = Path.GetPathRoot(Path.GetFullPath(sourcePath));
            var destinationRoot = Path.GetPathRoot(Path.GetFullPath(destinationPath));
            return string.Equals(sourceRoot, destinationRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? BuildBusyProcessSummary(FileLockInspectorService fileLockInspector, string rootPath)
    {
        var lockingProcesses = fileLockInspector.FindLockingProcesses(rootPath);
        return lockingProcesses.Count == 0 ? null : fileLockInspector.BuildDisplaySummary(lockingProcesses);
    }

    private static Exception CreateBusyPreviousVersionException(string? busyProcessSummary, Exception innerException)
    {
        var message = string.IsNullOrWhiteSpace(busyProcessSummary)
            ? "Не удалось сохранить предыдущую версию zapret для отката, потому что старая папка всё ещё занята. Закройте окна cmd или PowerShell, Проводник и другие программы, открытые из этой папки, затем повторите обновление."
            : $"Не удалось сохранить предыдущую версию zapret для отката. Папку удерживают процессы: {busyProcessSummary}. Закройте их и повторите обновление.";

        return new InvalidOperationException(message, innerException);
    }

    private static async Task WaitForDriverReleaseAsync(string rootPath, TimeSpan timeout)
    {
        var driverPaths = new[]
        {
            Path.Combine(rootPath, "WinDivert64.sys"),
            Path.Combine(rootPath, "WinDivert32.sys"),
            Path.Combine(rootPath, "bin", "WinDivert64.sys"),
            Path.Combine(rootPath, "bin", "WinDivert32.sys")
        }.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        if (driverPaths.Length == 0)
        {
            return;
        }

        var startedAt = DateTime.UtcNow;
        while (DateTime.UtcNow - startedAt < timeout)
        {
            var allReleased = true;
            foreach (var driverPath in driverPaths)
            {
                try
                {
                    using var stream = new FileStream(driverPath, FileMode.Open, FileAccess.Read, FileShare.None);
                }
                catch (IOException)
                {
                    allReleased = false;
                    break;
                }
                catch (UnauthorizedAccessException)
                {
                    allReleased = false;
                    break;
                }
            }

            if (allReleased)
            {
                return;
            }

            await Task.Delay(700);
        }
    }

    private static void DeleteDirectoryTree(string rootPath)
    {
        if (!Directory.Exists(rootPath) || StorageCleanupService.IsReparsePoint(rootPath))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories))
        {
            if (StorageCleanupService.IsReparsePoint(file)) continue;
            File.SetAttributes(file, FileAttributes.Normal);
        }

        foreach (var directory in Directory.EnumerateDirectories(rootPath, "*", SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length))
        {
            if (StorageCleanupService.IsReparsePoint(directory)) continue;
            File.SetAttributes(directory, FileAttributes.Normal);
        }

        Directory.Delete(rootPath, recursive: true);
    }

    private static void StartBackgroundDelete(string path)
    {
        try
        {
            var escapedPath = path.Replace("'", "''");
            var script = $"for ($i=0; $i -lt 40; $i++) {{ try {{ Remove-Item -LiteralPath '{escapedPath}' -Recurse -Force -ErrorAction Stop; break }} catch {{ Start-Sleep -Seconds 3 }} }}";
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -WindowStyle Hidden -Command \"{script}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch
        {
        }
    }

    private sealed record DownloadedPackage(string TempRoot, string SourceRoot, string Version);
    private sealed record PreservedCapabilities(string? CustomTcpPorts, string? CustomUdpPorts, string? YouTubeWsMode);
}
