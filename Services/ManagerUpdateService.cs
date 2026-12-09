using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using ZapretManager.Models;

namespace ZapretManager.Services;

public sealed class ManagerUpdateService
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/Valturere/zapretmanager-desktop/releases/latest";
    private const string LatestReleaseUrl = "https://github.com/Valturere/zapretmanager-desktop/releases/latest";
    private const string ReleaseBaseUrl = "https://github.com/Valturere/zapretmanager-desktop/releases/tag/";
    private const string ExpandedAssetsUrl = "https://github.com/Valturere/zapretmanager-desktop/releases/expanded_assets/";
    private const string ExpectedAssetName = "ZapretManager.exe";
    private const string OfficialDownloadPrefix = "/Valturere/zapretmanager-desktop/releases/download/";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HttpClient DefaultHttpClient = CreateHttpClient();

    private readonly HttpClient _httpClient;
    private readonly string? _appDataRootOverride;

    public ManagerUpdateService(HttpClient? httpClient = null, string? appDataRoot = null)
    {
        _httpClient = httpClient ?? DefaultHttpClient;
        _appDataRootOverride = appDataRoot;
    }

    public async Task<ManagerUpdateInfo> GetUpdateInfoAsync(
        string currentVersion,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetUpdateInfoFromApiAsync(currentVersion, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            try
            {
                return await GetUpdateInfoFromHtmlAsync(currentVersion, cancellationToken);
            }
            catch (Exception fallbackEx) when (NetworkErrorTranslator.IsNetworkException(fallbackEx))
            {
                throw NetworkErrorTranslator.CreateGitHubException(fallbackEx, "Проверка обновления программы");
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex) when (NetworkErrorTranslator.IsNetworkException(ex))
        {
            try
            {
                return await GetUpdateInfoFromHtmlAsync(currentVersion, cancellationToken);
            }
            catch (Exception fallbackEx) when (NetworkErrorTranslator.IsNetworkException(fallbackEx))
            {
                throw NetworkErrorTranslator.CreateGitHubException(fallbackEx, "Проверка обновления программы");
            }
        }
    }

    private async Task<ManagerUpdateInfo> GetUpdateInfoFromApiAsync(string currentVersion, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var root = await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken) as JsonObject
            ?? throw new InvalidOperationException("GitHub вернул пустой ответ по релизу программы.");

        var tagName = root["tag_name"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(tagName))
        {
            throw new InvalidOperationException("GitHub вернул релиз без тега версии.");
        }

        var latestVersion = NormalizeVersion(tagName);
        var releaseUrl = root["html_url"]?.GetValue<string>()?.Trim() ?? (ReleaseBaseUrl + tagName);
        var isUpdateAvailable = IsNewerManagerVersion(latestVersion, currentVersion);

        string? downloadUrl = null;
        string? assetFileName = null;
        string? downloadDigest = null;

        if (root["assets"] is JsonArray assets)
        {
            var matched = SelectWindowsManagerAsset(assets, tagName);
            if (matched is not null)
            {
                downloadUrl = matched.DownloadUrl;
                assetFileName = matched.Name;
                downloadDigest = matched.Digest;
            }
        }

        if (isUpdateAvailable && string.IsNullOrWhiteSpace(downloadUrl))
        {
            throw new InvalidOperationException("На GitHub найдена новая версия программы, но в релизе нет официального ZapretManager.exe.");
        }

        return new ManagerUpdateInfo
        {
            CurrentVersion = currentVersion,
            LatestVersion = latestVersion,
            DownloadUrl = downloadUrl,
            AssetFileName = assetFileName,
            DownloadDigest = downloadDigest,
            ReleasePageUrl = releaseUrl,
            IsUpdateAvailable = isUpdateAvailable
        };
    }

    private async Task<ManagerUpdateInfo> GetUpdateInfoFromHtmlAsync(string currentVersion, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(LatestReleaseUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        var tagName = ExtractTagName(response);
        if (string.IsNullOrWhiteSpace(tagName))
        {
            throw new InvalidOperationException("GitHub вернул релиз без тега версии.");
        }

        var latestVersion = NormalizeVersion(tagName);
        var releaseUrl = ReleaseBaseUrl + tagName;
        var isUpdateAvailable = IsNewerManagerVersion(latestVersion, currentVersion);

        string? downloadUrl = null;
        string? assetFileName = null;

        if (isUpdateAvailable)
        {
            var html = await _httpClient.GetStringAsync(ExpandedAssetsUrl + tagName, cancellationToken);
            var matches = Regex.Matches(
                html,
                "href=\"(?<href>/Valturere/zapretmanager-desktop/releases/download/[^\"]+\\.exe)\"",
                RegexOptions.IgnoreCase);

            foreach (Match match in matches)
            {
                var href = match.Groups["href"].Value;
                var candidateName = Path.GetFileName(Uri.UnescapeDataString(href));
                var candidateUrl = "https://github.com" + href;
                if (IsOfficialDownloadUrl(candidateUrl, tagName, candidateName) &&
                    string.Equals(candidateName, ExpectedAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = candidateUrl;
                    assetFileName = candidateName;
                    break;
                }
            }
        }

        if (isUpdateAvailable && string.IsNullOrWhiteSpace(downloadUrl))
        {
            throw new InvalidOperationException("На GitHub найдена новая версия программы, но в релизе нет официального ZapretManager.exe.");
        }

        return new ManagerUpdateInfo
        {
            CurrentVersion = currentVersion,
            LatestVersion = latestVersion,
            DownloadUrl = downloadUrl,
            AssetFileName = assetFileName,
            DownloadDigest = null,
            ReleasePageUrl = releaseUrl,
            IsUpdateAvailable = isUpdateAvailable
        };
    }

    public Task<string> DownloadUpdateAsync(
        string downloadUrl,
        string? assetFileName,
        string latestVersion,
        CancellationToken cancellationToken = default)
        => DownloadAndVerifyUpdateAsync(downloadUrl, assetFileName, latestVersion, expectedDigest: null, verifyVersionMatch: false, cancellationToken);

    public async Task<string> DownloadAndVerifyUpdateAsync(
        string downloadUrl,
        string? assetFileName,
        string latestVersion,
        string? expectedDigest = null,
        bool verifyVersionMatch = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(downloadUrl) || !Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("Не указана корректная ссылка для скачивания новой версии программы.");
        }

        var safeFileName = string.IsNullOrWhiteSpace(assetFileName) ? ExpectedAssetName : Path.GetFileName(assetFileName);
        if (!string.Equals(safeFileName, ExpectedAssetName, StringComparison.OrdinalIgnoreCase) &&
            !safeFileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Файл релиза программы не является Windows EXE.");
        }

        var transactionId = Guid.NewGuid().ToString("N");
        var updateDirectory = GetUpdateDirectory();
        var stagingDirectory = Path.Combine(updateDirectory, "staging-" + transactionId);
        Directory.CreateDirectory(stagingDirectory);

        var targetPath = Path.Combine(stagingDirectory, safeFileName);
        try
        {
            await using (var sourceStream = await _httpClient.GetStreamAsync(uri, cancellationToken))
            await using (var targetStream = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await sourceStream.CopyToAsync(targetStream, cancellationToken);
                await targetStream.FlushAsync(cancellationToken);
                targetStream.Flush(flushToDisk: true);
            }

            await VerifyPreparedExecutableAsync(targetPath, latestVersion, expectedDigest, verifyVersionMatch, cancellationToken);
            return targetPath;
        }
        catch (Exception ex) when (NetworkErrorTranslator.IsNetworkException(ex) && !cancellationToken.IsCancellationRequested)
        {
            StorageCleanupService.TryDeleteDirectoryWithin(stagingDirectory, updateDirectory);
            throw NetworkErrorTranslator.CreateGitHubException(ex, "Скачивание обновления программы");
        }
        catch
        {
            StorageCleanupService.TryDeleteDirectoryWithin(stagingDirectory, updateDirectory);
            throw;
        }
    }

    internal static async Task VerifyPreparedExecutableAsync(
        string executablePath,
        string expectedVersion,
        string? expectedDigest,
        bool verifyVersionMatch,
        CancellationToken cancellationToken = default)
    {
        PortableExecutableValidator.ValidateWindowsExecutable(executablePath, requireMatchingOsArchitecture: true);
        await PortableExecutableValidator.VerifySha256DigestAsync(executablePath, expectedDigest, cancellationToken);

        if (verifyVersionMatch && !string.IsNullOrWhiteSpace(expectedVersion))
        {
            var actualVersion = PortableExecutableValidator.ReadProductOrFileVersion(executablePath);
            var expectedParsed = ReleaseVersion.Parse(expectedVersion);
            var actualParsed = actualVersion is null ? null : ReleaseVersion.Parse(actualVersion);
            if (expectedParsed is not null && (actualParsed is null || actualParsed.CompareTo(expectedParsed) != 0))
            {
                throw new InvalidDataException(
                    $"Версия скачанного EXE ({actualVersion ?? "неизвестно"}) не совпадает с ожидаемым релизом {expectedVersion}.");
            }
        }
    }

    private static readonly object WebView2LoaderLock = new();
    private static bool _webView2LoaderConfigured;

    internal static void EnsureWebView2LoaderConfigured()
    {
        if (_webView2LoaderConfigured)
        {
            return;
        }

        lock (WebView2LoaderLock)
        {
            if (_webView2LoaderConfigured)
            {
                return;
            }

            _webView2LoaderConfigured = true;
            try
            {
                var archFolder = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
                var candidates = new List<string>();
                if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string searchDirs)
                {
                    candidates.AddRange(searchDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }

                if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
                {
                    candidates.Add(AppContext.BaseDirectory);
                }

                foreach (var rawDir in candidates)
                {
                    if (string.IsNullOrWhiteSpace(rawDir)) continue;
                    var dir = rawDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (File.Exists(Path.Combine(dir, "WebView2Loader.dll")))
                    {
                        CoreWebView2Environment.SetLoaderDllFolderPath(dir);
                        return;
                    }

                    var nested = Path.Combine(dir, "runtimes", archFolder, "native");
                    if (File.Exists(Path.Combine(nested, "WebView2Loader.dll")))
                    {
                        CoreWebView2Environment.SetLoaderDllFolderPath(nested);
                        return;
                    }
                }
            }
            catch
            {
            }
        }
    }

    internal static bool IsWebView2RuntimeAvailable(out string? runtimeVersion)
    {
        try
        {
            EnsureWebView2LoaderConfigured();
            runtimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString();
            return !string.IsNullOrWhiteSpace(runtimeVersion);
        }
        catch
        {
            runtimeVersion = null;
            return false;
        }
    }

    public Task LaunchPreparedUpdateAsync(
        string downloadedExecutablePath,
        string currentExecutablePath,
        int currentProcessId,
        string? hostedServiceName = null,
        bool restartHostedServiceDuringUpdate = false,
        bool reinstallHostedServiceAfterUpdate = false,
        string? hostedServiceInstallationRootPath = null,
        string? hostedServiceProfileToken = null,
        CancellationToken cancellationToken = default)
    {
        var serviceManager = new WindowsServiceManager();
        var serviceSnapshot = serviceManager.CaptureRegistrationSnapshot(
            installation: null,
            managerExecutablePath: currentExecutablePath);
        var expectedVersion = PortableExecutableValidator.ReadProductOrFileVersion(downloadedExecutablePath) ?? string.Empty;

        return LaunchTransactionalUpdateAsync(
            downloadedExecutablePath,
            currentExecutablePath,
            currentProcessId,
            expectedVersion,
            settingsDirectory: _appDataRootOverride ?? AppDataPaths.GetRoot(),
            restoreHiddenInTray: false,
            serviceSnapshot: serviceSnapshot,
            isolatedSettingsDirectory: null,
            ackTimeoutSeconds: 25,
            cancellationToken: cancellationToken);
    }

    internal async Task<ManagerUpdateTransaction> LaunchTransactionalUpdateAsync(
        string downloadedExecutablePath,
        string currentExecutablePath,
        int currentProcessId,
        string expectedVersion,
        string settingsDirectory,
        bool restoreHiddenInTray,
        ServiceRegistrationSnapshot serviceSnapshot,
        string? isolatedSettingsDirectory = null,
        int ackTimeoutSeconds = 25,
        int processExitTimeoutSeconds = 60,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(downloadedExecutablePath) || !File.Exists(downloadedExecutablePath))
        {
            throw new InvalidOperationException("Не найден скачанный файл новой версии программы.");
        }

        if (string.IsNullOrWhiteSpace(currentExecutablePath) || !File.Exists(currentExecutablePath))
        {
            throw new InvalidOperationException("Не удалось определить текущий файл ZapretManager.");
        }

        PortableExecutableValidator.ValidateWindowsExecutable(downloadedExecutablePath, requireMatchingOsArchitecture: true);

        var updateDirectory = GetUpdateDirectory();
        Directory.CreateDirectory(updateDirectory);

        var fullTarget = Path.GetFullPath(currentExecutablePath);
        var backupPath = fullTarget + ".old";

        if (IsUpdaterMutexHeld(fullTarget))
        {
            throw new InvalidOperationException("Обновление ZapretManager уже выполняется. Дождитесь завершения текущего процесса.");
        }

        if (HasUnfinishedTransactionProtectingBackup(updateDirectory, fullTarget, backupPath))
        {
            throw new InvalidOperationException(
                "Обнаружена незавершённая или аварийная транзакция обновления ZapretManager с сохранённой резервной копией (.old). " +
                "Чтобы не перезаписать единственную резервную копию, сначала завершите восстановление.");
        }

        PortableExecutableValidator.ValidateWindowsExecutable(fullTarget, requireMatchingOsArchitecture: true);

        var transactionId = Guid.NewGuid().ToString("N");
        var mutexName = GetUpdaterMutexName(fullTarget);
        var logPath = Path.Combine(updateDirectory, "manager-update.log");
        var ackPath = Path.Combine(updateDirectory, $"ack-{transactionId}.json");
        var txPath = Path.Combine(updateDirectory, $"tx-{transactionId}.json");
        var scriptPath = Path.Combine(updateDirectory, $"apply-manager-update-{transactionId}.ps1");
        var recoveryScriptPath = Path.Combine(updateDirectory, "recover-manager-update.ps1");
        var recoveryCmdPath = Path.Combine(updateDirectory, "recover-manager-update.cmd");

        string? settingsBackupPath = null;
        var liveSettingsPath = Path.Combine(settingsDirectory, "settings.json");
        if (File.Exists(liveSettingsPath))
        {
            settingsBackupPath = Path.Combine(updateDirectory, $"settings-{transactionId}.bak.json");
            File.Copy(liveSettingsPath, settingsBackupPath, overwrite: true);
        }

        var serviceHostedByTarget = serviceSnapshot.IsRegistered &&
            serviceSnapshot.UsesManagerServiceHost &&
            !string.IsNullOrWhiteSpace(serviceSnapshot.ExecutablePath) &&
            string.Equals(Path.GetFullPath(serviceSnapshot.ExecutablePath), fullTarget, StringComparison.OrdinalIgnoreCase);

        var now = DateTimeOffset.UtcNow;
        var transaction = new ManagerUpdateTransaction(
            TransactionId: transactionId,
            ExpectedVersion: NormalizeVersion(expectedVersion),
            SourceExecutablePath: Path.GetFullPath(downloadedExecutablePath),
            TargetExecutablePath: fullTarget,
            BackupExecutablePath: backupPath,
            SettingsDirectory: Path.GetFullPath(settingsDirectory),
            SettingsBackupPath: settingsBackupPath,
            AckFilePath: ackPath,
            LogPath: logPath,
            RestoreHiddenInTray: restoreHiddenInTray,
            ServiceInstalled: serviceSnapshot.IsRegistered,
            ServiceBelongsToTargetExecutable: serviceHostedByTarget,
            ServiceWasRunning: serviceHostedByTarget && serviceSnapshot.IsRunning,
            ServiceName: WindowsServiceManager.ServiceName,
            CreatedAtUtc: now,
            Phase: "Prepared",
            UpdatedAtUtc: now);

        AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(transaction, JsonOptions));

        await File.WriteAllTextAsync(
            recoveryScriptPath,
            BuildRecoveryScriptContent(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            cancellationToken);

        await File.WriteAllTextAsync(
            recoveryCmdPath,
            BuildRecoveryLauncherCmdContent(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            cancellationToken);

        await File.WriteAllTextAsync(
            scriptPath,
            BuildUpdateScriptContent(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            cancellationToken);

        var requiresElevation = !CanWriteToDirectory(Path.GetDirectoryName(fullTarget)!);
        var stagingParent = Path.GetDirectoryName(Path.GetFullPath(downloadedExecutablePath)) ?? string.Empty;
        var argsBuilder = new StringBuilder();
        argsBuilder.Append($"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File {QuoteArgument(scriptPath)} ");
        argsBuilder.Append($"-CurrentProcessId {currentProcessId} ");
        argsBuilder.Append($"-TransactionId {QuoteArgument(transactionId)} ");
        argsBuilder.Append($"-ExpectedVersion {QuoteArgument(transaction.ExpectedVersion)} ");
        argsBuilder.Append($"-SourcePath {QuoteArgument(transaction.SourceExecutablePath)} ");
        argsBuilder.Append($"-TargetPath {QuoteArgument(transaction.TargetExecutablePath)} ");
        argsBuilder.Append($"-BackupPath {QuoteArgument(transaction.BackupExecutablePath)} ");
        argsBuilder.Append($"-AckPath {QuoteArgument(ackPath)} ");
        argsBuilder.Append($"-TransactionFilePath {QuoteArgument(txPath)} ");
        argsBuilder.Append($"-StagingDir {QuoteArgument(stagingParent)} ");
        argsBuilder.Append($"-SettingsFilePath {QuoteArgument(liveSettingsPath)} ");
        argsBuilder.Append($"-SettingsBackupPath {QuoteArgument(settingsBackupPath ?? string.Empty)} ");
        argsBuilder.Append($"-LogPath {QuoteArgument(logPath)} ");
        argsBuilder.Append($"-HostedServiceName {QuoteArgument(transaction.ServiceName)} ");
        argsBuilder.Append($"-ServiceBelongsFlag {(transaction.ServiceBelongsToTargetExecutable ? 1 : 0)} ");
        argsBuilder.Append($"-ServiceWasRunningFlag {(transaction.ServiceWasRunning ? 1 : 0)} ");
        argsBuilder.Append($"-RestoreHiddenFlag {(restoreHiddenInTray ? 1 : 0)} ");
        argsBuilder.Append($"-IsolatedSettingsDir {QuoteArgument(isolatedSettingsDirectory ?? string.Empty)} ");
        argsBuilder.Append($"-AckTimeoutSeconds {Math.Clamp(ackTimeoutSeconds, 5, 120)} ");
        argsBuilder.Append($"-ProcessExitTimeoutSeconds {Math.Clamp(processExitTimeoutSeconds, 1, 300)} ");
        argsBuilder.Append($"-MutexName {QuoteArgument(mutexName)}");

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = argsBuilder.ToString(),
            WorkingDirectory = updateDirectory,
            UseShellExecute = true
        };

        if (requiresElevation)
        {
            startInfo.Verb = "runas";
        }

        try
        {
            _ = Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось запустить установщик обновления программы.");
            return transaction;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            StorageCleanupService.TryDeleteFileWithin(scriptPath, updateDirectory);
            StorageCleanupService.TryDeleteFileWithin(txPath, updateDirectory);
            if (!string.IsNullOrWhiteSpace(settingsBackupPath))
            {
                StorageCleanupService.TryDeleteFileWithin(settingsBackupPath, updateDirectory);
            }
            throw new OperationCanceledException("Обновление программы отменено.", ex);
        }
    }

    internal static void WriteReadinessAck(
        UpdateAckContext context,
        string status,
        string actualVersion,
        string mode,
        string? error = null)
    {
        var payload = new
        {
            transactionId = context.TransactionId,
            status,
            version = NormalizeVersion(actualVersion),
            pid = Environment.ProcessId,
            mode,
            error,
            timestampUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };

        AtomicFile.Write(context.AckFilePath, JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions));
    }

    internal static bool IsNewerManagerVersion(string candidateVersion, string currentVersion)
    {
        var candidate = ReleaseVersion.Parse(candidateVersion);
        var current = ReleaseVersion.Parse(currentVersion);
        if (candidate is not null && current is not null)
        {
            return candidate.CompareTo(current) > 0;
        }

        return ParseLegacyComparableVersion(currentVersion).CompareTo(ParseLegacyComparableVersion(candidateVersion)) < 0;
    }

    internal static bool IsOfficialDownloadUrl(string url, string tag, string assetName)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            uri.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            uri.IsDefaultPort &&
            uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 &&
            uri.Fragment.Length == 0 &&
            Uri.UnescapeDataString(uri.AbsolutePath)
                .Equals(OfficialDownloadPrefix + tag + "/" + assetName, StringComparison.Ordinal);
    }

    internal string GetUpdateDirectory() => AppDataPaths.GetManagerUpdateDirectory(_appDataRootOverride);

    private static AssetMatch? SelectWindowsManagerAsset(JsonArray assets, string tagName)
    {
        foreach (var node in assets)
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            var name = obj["name"]?.GetValue<string>()?.Trim();
            var url = obj["browser_download_url"]?.GetValue<string>()?.Trim();
            var digest = obj["digest"]?.GetValue<string>()?.Trim();

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            if (string.Equals(name, ExpectedAssetName, StringComparison.OrdinalIgnoreCase) &&
                IsOfficialDownloadUrl(url, tagName, name))
            {
                return new AssetMatch(name, url, digest);
            }
        }

        return null;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZapretManager");
        client.Timeout = TimeSpan.FromSeconds(30);
        return client;
    }

    private static string? ExtractTagName(HttpResponseMessage response)
    {
        var requestUri = response.RequestMessage?.RequestUri?.AbsoluteUri;
        if (!string.IsNullOrWhiteSpace(requestUri))
        {
            var match = Regex.Match(requestUri, "/releases/tag/(?<tag>[^/?#]+)", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                return match.Groups["tag"].Value;
            }
        }

        if (response.Headers.Location is not null)
        {
            var location = response.Headers.Location.ToString();
            var match = Regex.Match(location, "/releases/tag/(?<tag>[^/?#]+)", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                return match.Groups["tag"].Value;
            }
        }

        return null;
    }

    internal static string NormalizeVersion(string version)
    {
        var value = (version ?? string.Empty).Trim();
        var plus = value.IndexOf('+');
        if (plus > 0)
        {
            value = value[..plus];
        }

        return value.StartsWith('v') || value.StartsWith('V')
            ? value[1..]
            : value;
    }

    private static LegacyComparableVersion ParseLegacyComparableVersion(string version)
    {
        var normalized = NormalizeVersion(version);
        var parts = normalized.Split('-', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var numericParts = parts[0]
            .Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static item => int.TryParse(item, out var parsed) ? parsed : 0)
            .ToArray();

        var major = numericParts.Length > 0 ? numericParts[0] : 0;
        var minor = numericParts.Length > 1 ? numericParts[1] : 0;
        var patch = numericParts.Length > 2 ? numericParts[2] : 0;
        var isPrerelease = parts.Length > 1;
        return new LegacyComparableVersion(major, minor, patch, isPrerelease);
    }

    private static bool CanWriteToDirectory(string directoryPath)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            var testPath = Path.Combine(directoryPath, $".zapretmanager-write-test-{Guid.NewGuid():N}.tmp");
            using (File.Create(testPath, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string QuoteArgument(string argument)
        => $"\"{argument.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    internal static string GetUpdaterMutexName(string targetExecutablePath)
    {
        var normalized = Path.GetFullPath(targetExecutablePath).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return @"Local\ZapretManager.SelfUpdate." + Convert.ToHexString(hash[..8]);
    }

    internal static bool IsUpdaterMutexHeld(string? targetExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(targetExecutablePath))
        {
            return false;
        }

        try
        {
            var mutexName = GetUpdaterMutexName(targetExecutablePath);
            if (!Mutex.TryOpenExisting(mutexName, out var existing))
            {
                return false;
            }

            using (existing)
            {
                try
                {
                    if (existing.WaitOne(0))
                    {
                        existing.ReleaseMutex();
                        return false;
                    }

                    return true;
                }
                catch (AbandonedMutexException)
                {
                    try { existing.ReleaseMutex(); } catch { }
                    return false;
                }
            }
        }
        catch
        {
            return false;
        }
    }

    internal static bool HasUnfinishedTransactionProtectingBackup(string updateDirectory, string fullTarget, string backupPath)
    {
        if (!Directory.Exists(updateDirectory))
        {
            return false;
        }

        foreach (var file in Directory.EnumerateFiles(updateDirectory, "tx-*.json"))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".committed.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".reported.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".recovered.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (name.EndsWith(".failed.json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                    var root = doc.RootElement;
                    var backupPreserved = root.TryGetProperty("backupPreserved", out var bp) && bp.ValueKind == JsonValueKind.True;
                    var usable = root.TryGetProperty("usableExeAvailable", out var ua) && ua.ValueKind == JsonValueKind.True;
                    if ((backupPreserved || !usable) && File.Exists(backupPath))
                    {
                        return true;
                    }
                }
                catch
                {
                    if (File.Exists(backupPath)) return true;
                }

                continue;
            }

            // Plain uncommitted tx-<id>.json exists!
            if (File.Exists(backupPath) || !File.Exists(fullTarget))
            {
                return true;
            }
        }

        return false;
    }

    internal ManagerUpdateRecoveryReport InspectInterruptedTransactions(
        string? activeManagerExecutablePath,
        string? activeTransactionId = null,
        string? currentDisplayVersion = null)
    {
        var updateDirectory = GetUpdateDirectory();
        if (string.IsNullOrWhiteSpace(activeManagerExecutablePath) ||
            !Directory.Exists(updateDirectory) ||
            StorageCleanupService.IsReparsePoint(updateDirectory))
        {
            return new ManagerUpdateRecoveryReport(false, false, null, null);
        }

        var fullTarget = Path.GetFullPath(activeManagerExecutablePath);
        if (IsUpdaterMutexHeld(fullTarget))
        {
            return new ManagerUpdateRecoveryReport(false, false, null, null);
        }

        var finalizedCommit = false;
        foreach (var txFile in Directory.EnumerateFiles(updateDirectory, "tx-*.json").ToArray())
        {
            var name = Path.GetFileName(txFile);
            if (name.EndsWith(".committed.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".failed.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".reported.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".recovered.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(activeTransactionId) &&
                name.Contains(activeTransactionId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ManagerUpdateTransaction? tx = null;
            try
            {
                ReadOnlySpan<byte> bytes = File.ReadAllBytes(txFile);
                if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
                tx = JsonSerializer.Deserialize<ManagerUpdateTransaction>(bytes, JsonOptions);
            }
            catch
            {
                return new ManagerUpdateRecoveryReport(
                    HasBlockedTransaction: true,
                    FinalizedCommit: false,
                    NoticeMessage: "Обнаружен повреждённый журнал обновления ZapretManager. Резервные файлы сохранены.",
                    NoticeTone: "error",
                    DiagnosticDetails: $"Файл: {txFile}");
            }

            if (tx is null || !string.Equals(Path.GetFullPath(tx.TargetExecutablePath), fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Check if updater was killed right after writing a valid "ready" ack for the installed expected version.
            var ackReady = TryCheckMatchingReadyAck(tx.AckFilePath, tx.TransactionId, tx.ExpectedVersion);
            var actualVersion = NormalizeVersion(currentDisplayVersion ?? PortableExecutableValidator.ReadProductOrFileVersion(fullTarget) ?? string.Empty);
            var versionMatches = !string.IsNullOrWhiteSpace(tx.ExpectedVersion) &&
                string.Equals(actualVersion, NormalizeVersion(tx.ExpectedVersion), StringComparison.OrdinalIgnoreCase);

            var serviceStateMatches = true;
            if (tx.ServiceBelongsToTargetExecutable)
            {
                try
                {
                    var svc = new WindowsServiceManager().GetStatus();
                    serviceStateMatches = tx.ServiceWasRunning ? svc.IsRunning : svc.IsStopped;
                }
                catch
                {
                    serviceStateMatches = false;
                }
            }

            if (ackReady && versionMatches && serviceStateMatches &&
                TryValidateExecutableNoThrow(fullTarget))
            {
                var committedPath = Path.ChangeExtension(txFile, ".committed.json");
                var committedPayload = new
                {
                    transactionId = tx.TransactionId,
                    expectedVersion = tx.ExpectedVersion,
                    targetExecutablePath = fullTarget,
                    backupExecutablePath = tx.BackupExecutablePath,
                    runtimeVerified = true,
                    committedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                };
                AtomicFile.Write(committedPath, JsonSerializer.SerializeToUtf8Bytes(committedPayload, JsonOptions));
                StorageCleanupService.TryDeleteFileWithin(txFile, updateDirectory);
                finalizedCommit = true;
                continue;
            }

            var recoveryCmd = Path.Combine(updateDirectory, "recover-manager-update.cmd");
            var details = $"Транзакция: {tx.TransactionId}; фаза: {tx.Phase}; резервная копия: {tx.BackupExecutablePath}" +
                          (File.Exists(recoveryCmd) ? $"; скрипт восстановления: {recoveryCmd}" : string.Empty);
            return new ManagerUpdateRecoveryReport(
                HasBlockedTransaction: true,
                FinalizedCommit: finalizedCommit,
                NoticeMessage: "Обнаружено прерванное обновление ZapretManager. Временные файлы и резервная копия (.old) сохранены для безопасного восстановления.",
                NoticeTone: "warn",
                DiagnosticDetails: details);
        }

        // Check failed transactions to inform the user cleanly.
        foreach (var failedFile in Directory.EnumerateFiles(updateDirectory, "tx-*.failed.json").ToArray())
        {
            try
            {
                ReadOnlySpan<byte> bytes = File.ReadAllBytes(failedFile);
                if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
                using var doc = JsonDocument.Parse(bytes.ToArray());
                var root = doc.RootElement;
                var error = root.TryGetProperty("error", out var errProp) ? errProp.GetString() : null;
                var outcome = root.TryGetProperty("rollbackOutcome", out var outProp) ? outProp.GetString() : null;
                var usable = root.TryGetProperty("usableExeAvailable", out var uaProp) && uaProp.ValueKind == JsonValueKind.True;
                var backupPreserved = root.TryGetProperty("backupPreserved", out var bpProp) && bpProp.ValueKind == JsonValueKind.True;

                if (!usable || backupPreserved || string.Equals(outcome, "RollbackFailed", StringComparison.OrdinalIgnoreCase))
                {
                    var recoveryCmd = Path.Combine(updateDirectory, "recover-manager-update.cmd");
                    return new ManagerUpdateRecoveryReport(
                        HasBlockedTransaction: true,
                        FinalizedCommit: finalizedCommit,
                        NoticeMessage: $"Предыдущее обновление ZapretManager завершилось ошибкой ({error ?? "неизвестная причина"}). Резервная копия (.old) сохранена.",
                        NoticeTone: "error",
                        DiagnosticDetails: File.Exists(recoveryCmd) ? $"Для ручного восстановления запустите: {recoveryCmd}" : failedFile);
                }

                // Cleanly rolled back (OriginalIntact or RestoredFromBackup) — archive as reported so user sees it once.
                var reportedPath = failedFile[..^".failed.json".Length] + ".reported.json";
                try
                {
                    if (File.Exists(reportedPath)) File.Delete(reportedPath);
                    File.Move(failedFile, reportedPath);
                }
                catch
                {
                }

                return new ManagerUpdateRecoveryReport(
                    HasBlockedTransaction: false,
                    FinalizedCommit: finalizedCommit,
                    NoticeMessage: $"Обновление ZapretManager было отменено ({error ?? "сбой замены"}). Предыдущая версия восстановлена.",
                    NoticeTone: "warn",
                    DiagnosticDetails: $"Результат отката: {outcome ?? "Restored"}");
            }
            catch
            {
            }
        }

        return new ManagerUpdateRecoveryReport(false, finalizedCommit, null, null);
    }

    private static bool TryCheckMatchingReadyAck(string ackPath, string transactionId, string expectedVersion)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ackPath) || !File.Exists(ackPath)) return false;
            ReadOnlySpan<byte> bytes = File.ReadAllBytes(ackPath);
            if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
            using var doc = JsonDocument.Parse(bytes.ToArray());
            var root = doc.RootElement;
            if (!root.TryGetProperty("transactionId", out var txProp) ||
                !string.Equals(txProp.GetString(), transactionId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!root.TryGetProperty("status", out var statusProp) ||
                !string.Equals(statusProp.GetString(), "ready", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var ackVersion = root.TryGetProperty("version", out var verProp) ? verProp.GetString() : null;
            return string.IsNullOrWhiteSpace(expectedVersion) ||
                string.Equals(NormalizeVersion(ackVersion ?? string.Empty), NormalizeVersion(expectedVersion), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryValidateExecutableNoThrow(string path)
    {
        try
        {
            PortableExecutableValidator.ValidateWindowsExecutable(path, requireMatchingOsArchitecture: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string BuildRecoveryLauncherCmdContent()
    {
        return """
@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0recover-manager-update.ps1"
if errorlevel 1 (
  echo.
  echo Recovery reported an error. Check manager-update.log for details.
  pause
)
endlocal
""";
    }

    internal static string BuildRecoveryScriptContent()
    {
        return """
param(
    [string]$UpdateDirectory = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'

function Test-ValidPeExecutable {
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path)) { return $false }
    $fs = $null
    try {
        $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        if ($fs.Length -lt 64) { return $false }
        $header = New-Object byte[] 64
        $read = $fs.Read($header, 0, 64)
        if ($read -lt 64) { return $false }
        if ($header[0] -ne 0x4D -or $header[1] -ne 0x5A) { return $false }
        $peOffset = [System.BitConverter]::ToInt32($header, 0x3C)
        if ($peOffset -lt 64 -or $peOffset -gt ($fs.Length - 6)) { return $false }
        $fs.Position = $peOffset
        $sig = New-Object byte[] 4
        if ($fs.Read($sig, 0, 4) -lt 4) { return $false }
        return ($sig[0] -eq 0x50 -and $sig[1] -eq 0x45 -and $sig[2] -eq 0x00 -and $sig[3] -eq 0x00)
    } catch {
        return $false
    } finally {
        if ($null -ne $fs) { $fs.Close() }
    }
}

$candidates = @(Get-ChildItem -LiteralPath $UpdateDirectory -Filter 'tx-*.json' -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -notmatch '\.(committed|reported|recovered)\.json$' } |
    Sort-Object LastWriteTimeUtc -Descending)

if ($candidates.Count -eq 0) {
    Write-Output 'Незавершённых транзакций обновления ZapretManager не найдено.'
    exit 0
}

$txFile = $candidates[0]
$tx = Get-Content -LiteralPath $txFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
$targetPath = [string]$tx.targetExecutablePath
$backupPath = [string]$tx.backupExecutablePath
$settingsBackup = [string]$tx.settingsBackupPath
$settingsDir = [string]$tx.settingsDirectory
$serviceName = [string]$tx.serviceName
$serviceBelongs = [bool]$tx.serviceBelongsToTargetExecutable
$serviceWasRunning = [bool]$tx.serviceWasRunning

if ([string]::IsNullOrWhiteSpace($targetPath)) {
    throw "В журнале $($txFile.Name) отсутствует targetExecutablePath."
}

if ($serviceBelongs -and -not [string]::IsNullOrWhiteSpace($serviceName)) {
    $svc = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($null -ne $svc -and $svc.Status -ne 'Stopped') {
        Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
        try { $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(25)) } catch { }
    }
}

if (-not [string]::IsNullOrWhiteSpace($backupPath) -and (Test-Path -LiteralPath $backupPath)) {
    if (-not (Test-ValidPeExecutable -Path $backupPath)) {
        throw "Резервная копия $backupPath повреждена."
    }
    if (Test-Path -LiteralPath $targetPath) {
        Remove-Item -LiteralPath $targetPath -Force
    }
    Move-Item -LiteralPath $backupPath -Destination $targetPath -Force
} elseif (-not (Test-ValidPeExecutable -Path $targetPath)) {
    throw "Не найдена исправная копия ZapretManager ($targetPath или $backupPath)."
}

if (-not [string]::IsNullOrWhiteSpace($settingsBackup) -and (Test-Path -LiteralPath $settingsBackup) -and -not [string]::IsNullOrWhiteSpace($settingsDir)) {
    $settingsPath = Join-Path $settingsDir 'settings.json'
    if (-not (Test-Path -LiteralPath $settingsPath)) {
        Copy-Item -LiteralPath $settingsBackup -Destination $settingsPath -Force
    }
}

if ($serviceBelongs -and $serviceWasRunning -and -not [string]::IsNullOrWhiteSpace($serviceName)) {
    Start-Service -Name $serviceName -ErrorAction Stop
    $svc = Get-Service -Name $serviceName -ErrorAction Stop
    $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(25))
}

$recoveredPath = [System.IO.Path]::ChangeExtension($txFile.FullName, '.recovered.json')
@{
    recoveredAtUtc = (Get-Date).ToUniversalTime().ToString('O')
    targetExecutablePath = $targetPath
    serviceRestarted = ($serviceBelongs -and $serviceWasRunning)
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $recoveredPath -Encoding UTF8
Remove-Item -LiteralPath $txFile.FullName -Force -ErrorAction SilentlyContinue
Write-Output "Восстановление ZapretManager завершено: $targetPath"
""";
    }

    internal static string BuildUpdateScriptContent()
    {
        return """
param(
    [int]$CurrentProcessId,
    [string]$TransactionId,
    [string]$ExpectedVersion = '',
    [string]$SourcePath,
    [string]$TargetPath,
    [string]$BackupPath,
    [string]$AckPath,
    [string]$TransactionFilePath = '',
    [string]$StagingDir = '',
    [string]$SettingsFilePath = '',
    [string]$SettingsBackupPath = '',
    [string]$LogPath = '',
    [string]$HostedServiceName = '',
    [int]$ServiceBelongsFlag = 0,
    [int]$ServiceWasRunningFlag = 0,
    [int]$RestoreHiddenFlag = 0,
    [string]$IsolatedSettingsDir = '',
    [int]$AckTimeoutSeconds = 25,
    [int]$ProcessExitTimeoutSeconds = 60,
    [string]$MutexName = '',
    [int]$UnlockTimeoutMs = 15000
)

$ErrorActionPreference = 'Stop'
$serviceBelongs = $ServiceBelongsFlag -ne 0
$serviceWasRunning = $ServiceWasRunningFlag -ne 0
$restoreHidden = $RestoreHiddenFlag -ne 0

function Write-UpdateLog {
    param([string]$Message)
    if ([string]::IsNullOrWhiteSpace($LogPath)) { return }
    try {
        $directory = Split-Path -Path $LogPath -Parent
        if (-not [string]::IsNullOrWhiteSpace($directory)) {
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
        }
        Add-Content -LiteralPath $LogPath -Encoding UTF8 -Value ("[{0}] [{1}] {2}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff'), $TransactionId, $Message)
    } catch { }
}

function Test-ValidPeExecutable {
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path)) { return $false }
    $fs = $null
    try {
        $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        if ($fs.Length -lt 64) { return $false }
        $header = New-Object byte[] 64
        if ($fs.Read($header, 0, 64) -lt 64) { return $false }
        if ($header[0] -ne 0x4D -or $header[1] -ne 0x5A) { return $false }
        $peOffset = [System.BitConverter]::ToInt32($header, 0x3C)
        if ($peOffset -lt 64 -or $peOffset -gt ($fs.Length - 6)) { return $false }
        $fs.Position = $peOffset
        $sig = New-Object byte[] 4
        if ($fs.Read($sig, 0, 4) -lt 4) { return $false }
        return ($sig[0] -eq 0x50 -and $sig[1] -eq 0x45 -and $sig[2] -eq 0x00 -and $sig[3] -eq 0x00)
    } catch {
        return $false
    } finally {
        if ($null -ne $fs) { $fs.Close() }
    }
}

function Write-JsonAtomic {
    param([string]$Path, [hashtable]$Data)
    if ([string]::IsNullOrWhiteSpace($Path)) { return }
    $tmp = $Path + '.tmp'
    $json = $Data | ConvertTo-Json -Depth 5
    Set-Content -LiteralPath $tmp -Value $json -Encoding UTF8
    Move-Item -LiteralPath $tmp -Destination $Path -Force
}

function Wait-TargetExeUnlocked {
    param([string]$Path, [int]$TimeoutMs = 15000)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        if (-not (Test-Path -LiteralPath $Path)) { return $true }
        try {
            $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
            $fs.Close()
            return $true
        } catch {
            Start-Sleep -Milliseconds 150
        }
    }
    return $false
}

function Build-LaunchArgs {
    param([bool]$IncludeAck)
    $list = New-Object System.Collections.Generic.List[string]
    if ($restoreHidden) { $list.Add('"--start-hidden"') }
    if (-not [string]::IsNullOrWhiteSpace($IsolatedSettingsDir)) {
        $list.Add(('"--settings-directory=' + $IsolatedSettingsDir + '"'))
    }
    if ($IncludeAck) {
        $list.Add(('"--update-tx=' + $TransactionId + '"'))
        $list.Add(('"--update-ack=' + $AckPath + '"'))
    }
    return ,$list.ToArray()
}

$script:currentPhase = 'Prepared'
$serviceStoppedByUpdater = $false
$targetMovedToBackup = $false
$candidateInstalled = $false
$serviceStartedOnCandidate = $false

function Update-TransactionPhase {
    param([string]$Phase)
    $script:currentPhase = $Phase
    if ([string]::IsNullOrWhiteSpace($TransactionFilePath) -or -not (Test-Path -LiteralPath $TransactionFilePath)) { return }
    try {
        $existing = Get-Content -LiteralPath $TransactionFilePath -Raw -Encoding UTF8 | ConvertFrom-Json
        $map = @{}
        foreach ($prop in $existing.PSObject.Properties) {
            $map[$prop.Name] = $prop.Value
        }
        $map['phase'] = $Phase
        $map['updatedAtUtc'] = (Get-Date).ToUniversalTime().ToString('O')
        $map['serviceStoppedByUpdater'] = $serviceStoppedByUpdater
        $map['targetMovedToBackup'] = $targetMovedToBackup
        $map['candidateInstalled'] = $candidateInstalled
        $map['serviceStartedOnCandidate'] = $serviceStartedOnCandidate
        Write-JsonAtomic -Path $TransactionFilePath -Data $map
    } catch { }
}

$updaterMutex = $null
$mutexAcquired = $false
if (-not [string]::IsNullOrWhiteSpace($MutexName)) {
    try {
        $updaterMutex = New-Object System.Threading.Mutex($false, $MutexName)
        try {
            $mutexAcquired = $updaterMutex.WaitOne(5000)
        } catch [System.Threading.AbandonedMutexException] {
            $mutexAcquired = $true
        }
        if (-not $mutexAcquired) {
            Write-UpdateLog "Другой процесс updater уже удерживает mutex $MutexName. Повторный запуск отменён."
            exit 0
        }
    } catch {
        Write-UpdateLog "Не удалось инициализировать mutex updater: $($_.Exception.Message)"
    }
}

Write-UpdateLog "Старт транзакционного обновления программы. Target=$TargetPath; ExpectedVersion=$ExpectedVersion; ServiceBelongs=$serviceBelongs; ServiceWasRunning=$serviceWasRunning; RestoreHidden=$restoreHidden."

Update-TransactionPhase 'WaitingProcessExit'
$processExited = $true
$abortedWhileMainProcessAlive = $false
if ($CurrentProcessId -gt 0) {
    $processExited = $false
    $exitWatch = [System.Diagnostics.Stopwatch]::StartNew()
    while ($exitWatch.Elapsed.TotalSeconds -lt $ProcessExitTimeoutSeconds) {
        try {
            $mainProc = Get-Process -Id $CurrentProcessId -ErrorAction Stop
            if ($mainProc.HasExited) {
                $processExited = $true
                break
            }
            Start-Sleep -Milliseconds 250
        } catch {
            $processExited = $true
            break
        }
    }
}

$serviceDowntime = $null
$launchedCandidate = $null
$updateSucceeded = $false
$failureReason = ''
$serviceRestoreError = ''

try {
    if (-not $processExited) {
        $abortedWhileMainProcessAlive = $true
        throw "Основной процесс ZapretManager (PID $CurrentProcessId) не завершился за $ProcessExitTimeoutSeconds сек. Обновление безопасно отменено до остановки службы и изменения файлов."
    }

    if (Test-Path -LiteralPath $AckPath) {
        Remove-Item -LiteralPath $AckPath -Force -ErrorAction SilentlyContinue
    }

    if ($serviceBelongs -and $serviceWasRunning -and -not [string]::IsNullOrWhiteSpace($HostedServiceName)) {
        Update-TransactionPhase 'StoppingService'
        Write-UpdateLog "Останавливаем службу $HostedServiceName перед заменой EXE."
        $serviceDowntime = [System.Diagnostics.Stopwatch]::StartNew()
        $svc = Get-Service -Name $HostedServiceName -ErrorAction Stop
        if ($svc.Status -ne 'Stopped') {
            Stop-Service -Name $HostedServiceName -Force -ErrorAction Stop
            $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
            $serviceStoppedByUpdater = $true
        }
        Update-TransactionPhase 'ServiceStopped'
        Write-UpdateLog "Служба $HostedServiceName перешла в состояние Stopped."
    } elseif ($serviceBelongs -and -not $serviceWasRunning) {
        Write-UpdateLog "Служба $HostedServiceName установлена, но остановлена — оставляем остановленной без переустановки."
    }

    if (-not (Wait-TargetExeUnlocked -Path $TargetPath -TimeoutMs $UnlockTimeoutMs)) {
        throw "Файл $TargetPath остался занят после завершения менеджера и службы."
    }

    if (-not (Test-ValidPeExecutable -Path $SourcePath)) {
        throw "Файл новой версии $SourcePath отсутствует или не является корректным Windows EXE."
    }

    Update-TransactionPhase 'MovingToBackup'
    if (Test-Path -LiteralPath $BackupPath) {
        if (Test-ValidPeExecutable -Path $TargetPath) {
            Remove-Item -LiteralPath $BackupPath -Force
        } else {
            throw "Нельзя перезаписать резервную копию $BackupPath, так как текущий $TargetPath недоступен."
        }
    }

    if (Test-Path -LiteralPath $TargetPath) {
        Move-Item -LiteralPath $TargetPath -Destination $BackupPath -Force
        $targetMovedToBackup = $true
        Update-TransactionPhase 'MovedToBackup'
        Write-UpdateLog "Текущий EXE перемещён во временную резервную копию $BackupPath."
    }

    Move-Item -LiteralPath $SourcePath -Destination $TargetPath -Force
    $candidateInstalled = $true
    Update-TransactionPhase 'CandidateInstalled'
    Write-UpdateLog "Новый EXE установлен по пути $TargetPath."

    if ($serviceStoppedByUpdater -and -not [string]::IsNullOrWhiteSpace($HostedServiceName)) {
        Write-UpdateLog "Восстанавливаем работу службы $HostedServiceName на обновлённом EXE."
        Start-Service -Name $HostedServiceName -ErrorAction Stop
        $svc = Get-Service -Name $HostedServiceName -ErrorAction Stop
        $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(25))
        $serviceStartedOnCandidate = $true
        Update-TransactionPhase 'ServiceStartedOnCandidate'
        if ($null -ne $serviceDowntime) {
            $serviceDowntime.Stop()
            Write-UpdateLog ("Служба $HostedServiceName снова запущена. Время простоя: {0} мс." -f $serviceDowntime.ElapsedMilliseconds)
        }
    }

    Update-TransactionPhase 'AwaitingAck'
    $launchArgs = Build-LaunchArgs -IncludeAck $true
    Write-UpdateLog ("Запускаем обновлённый ZapretManager для подтверждения готовности. Args={0}" -f ($launchArgs -join ' '))
    if ($launchArgs.Count -gt 0) {
        $launchedCandidate = Start-Process -FilePath $TargetPath -ArgumentList $launchArgs -PassThru
    } else {
        $launchedCandidate = Start-Process -FilePath $TargetPath -PassThru
    }

    $ackWatch = [System.Diagnostics.Stopwatch]::StartNew()
    $ackReceived = $false
    while ($ackWatch.Elapsed.TotalSeconds -lt $AckTimeoutSeconds) {
        if (Test-Path -LiteralPath $AckPath) {
            try {
                $rawAck = Get-Content -LiteralPath $AckPath -Raw -Encoding UTF8 -ErrorAction Stop
                $ackObj = $rawAck | ConvertFrom-Json -ErrorAction Stop
                if ($ackObj.transactionId -eq $TransactionId) {
                    if ($ackObj.status -eq 'ready') {
                        $actualVer = [string]$ackObj.version
                        if (-not [string]::IsNullOrWhiteSpace($ExpectedVersion) -and
                            -not [string]::Equals($actualVer.TrimStart('v','V'), $ExpectedVersion.TrimStart('v','V'), [System.StringComparison]::OrdinalIgnoreCase)) {
                            throw "Подтверждение готовности пришло от неожиданной версии: '$actualVer' вместо '$ExpectedVersion'."
                        }
                        Write-UpdateLog "Получено подтверждение готовности: version=$actualVer; mode=$($ackObj.mode); pid=$($ackObj.pid)."
                        $ackReceived = $true
                        break
                    } else {
                        throw ("Новая версия сообщила об ошибке инициализации: " + [string]$ackObj.error)
                    }
                }
            } catch {
                if ($_.Exception.Message -match 'ошибке инициализации|неожиданной версии') { throw }
            }
        }

        if ($null -ne $launchedCandidate -and $launchedCandidate.HasExited) {
            throw ("Новая версия завершилась до подтверждения готовности (код выхода: {0})." -f $launchedCandidate.ExitCode)
        }

        Start-Sleep -Milliseconds 250
    }

    if (-not $ackReceived) {
        throw "Истёк таймаут ($AckTimeoutSeconds сек) ожидания подтверждения готовности новой версии."
    }

    if ($serviceBelongs -and -not [string]::IsNullOrWhiteSpace($HostedServiceName)) {
        $finalSvc = Get-Service -Name $HostedServiceName -ErrorAction Stop
        if ($serviceWasRunning -and $finalSvc.Status -ne 'Running') {
            throw "После обновления служба $HostedServiceName не осталась в состоянии Running (фактически: $($finalSvc.Status))."
        }
        if (-not $serviceWasRunning -and $finalSvc.Status -ne 'Stopped') {
            throw "После обновления ранее остановленная служба $HostedServiceName перешла в состояние $($finalSvc.Status)."
        }
    }

    if (-not (Test-ValidPeExecutable -Path $TargetPath)) {
        throw "Установленный файл $TargetPath не прошёл финальную проверку PE."
    }

    $committedTxPath = if (-not [string]::IsNullOrWhiteSpace($TransactionFilePath)) { [System.IO.Path]::ChangeExtension($TransactionFilePath, '.committed.json') } else { '' }
    if (-not [string]::IsNullOrWhiteSpace($committedTxPath)) {
        Write-JsonAtomic -Path $committedTxPath -Data @{
            transactionId = $TransactionId
            expectedVersion = $ExpectedVersion
            targetExecutablePath = $TargetPath
            backupExecutablePath = $BackupPath
            runtimeVerified = $true
            committedAtUtc = (Get-Date).ToUniversalTime().ToString('O')
        }
    }

    $updateSucceeded = $true
    Write-UpdateLog "Транзакция обновления подтверждена (Committed). Очищаем временную резервную копию и артефакты."

    $backupCleaned = $true
    if ($targetMovedToBackup -and (Test-Path -LiteralPath $BackupPath)) {
        try {
            Remove-Item -LiteralPath $BackupPath -Force -ErrorAction Stop
        } catch {
            $backupCleaned = $false
            Write-UpdateLog "Отложенная очистка $BackupPath (файл занят): $($_.Exception.Message)"
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($SettingsBackupPath) -and (Test-Path -LiteralPath $SettingsBackupPath)) {
        Remove-Item -LiteralPath $SettingsBackupPath -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $AckPath) {
        Remove-Item -LiteralPath $AckPath -Force -ErrorAction SilentlyContinue
    }
    if (-not [string]::IsNullOrWhiteSpace($TransactionFilePath) -and (Test-Path -LiteralPath $TransactionFilePath)) {
        Remove-Item -LiteralPath $TransactionFilePath -Force -ErrorAction SilentlyContinue
    }
    if ($backupCleaned -and -not [string]::IsNullOrWhiteSpace($committedTxPath) -and (Test-Path -LiteralPath $committedTxPath)) {
        Remove-Item -LiteralPath $committedTxPath -Force -ErrorAction SilentlyContinue
    }
    if (-not [string]::IsNullOrWhiteSpace($StagingDir) -and (Test-Path -LiteralPath $StagingDir)) {
        Remove-Item -LiteralPath $StagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-UpdateLog "Обновление программы завершено успешно."
}
catch {
    $failureReason = $_.Exception.Message
    Write-UpdateLog "ОШИБКА ОБНОВЛЕНИЯ (фаза $($script:currentPhase)): $failureReason. Выполняем откат."
    $failedPhase = $script:currentPhase
    Update-TransactionPhase 'RollingBack'

    if ($null -ne $launchedCandidate) {
        try {
            if (-not $launchedCandidate.HasExited) {
                Stop-Process -Id $launchedCandidate.Id -Force -ErrorAction SilentlyContinue
                $launchedCandidate.WaitForExit(5000) | Out-Null
            }
        } catch { }
    }

    # Stop service in catch ONLY if we started it on the candidate (or candidate was installed and service is running).
    if ($serviceBelongs -and ($serviceStartedOnCandidate -or $candidateInstalled) -and -not [string]::IsNullOrWhiteSpace($HostedServiceName)) {
        try {
            $svc = Get-Service -Name $HostedServiceName -ErrorAction SilentlyContinue
            if ($null -ne $svc -and $svc.Status -ne 'Stopped') {
                Stop-Service -Name $HostedServiceName -Force -ErrorAction SilentlyContinue
                $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(25))
            }
        } catch { }
    }

    $usableExeAvailable = $false
    $restoredFromBackup = $false
    $rollbackOutcome = 'RollbackFailed'

    if ($abortedWhileMainProcessAlive) {
        if (Test-ValidPeExecutable -Path $TargetPath) {
            $usableExeAvailable = $true
        }
        $rollbackOutcome = 'AbortedProcessRunning'
        Write-UpdateLog "Основной процесс (PID $CurrentProcessId) всё ещё работает — служба и файлы не изменялись; отменяем транзакцию без перезапуска."
        if (-not [string]::IsNullOrWhiteSpace($StagingDir) -and (Test-Path -LiteralPath $StagingDir)) {
            Remove-Item -LiteralPath $StagingDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    } elseif (-not $targetMovedToBackup -and -not $candidateInstalled) {
        # Replacement never started: check if original TargetPath is still intact on disk!
        if (Test-ValidPeExecutable -Path $TargetPath) {
            $usableExeAvailable = $true
            $rollbackOutcome = 'OriginalIntact'
            Write-UpdateLog "Замена EXE не выполнялась; исходный файл $TargetPath цел и используется для восстановления."
        } else {
            Write-UpdateLog "КРИТИЧЕСКАЯ ОШИБКА: замена не начиналась, но исходный файл $TargetPath отсутствует или повреждён."
        }
    } elseif ($targetMovedToBackup -and (Test-Path -LiteralPath $BackupPath)) {
        try {
            Wait-TargetExeUnlocked -Path $TargetPath -TimeoutMs 10000 | Out-Null
            if (Test-Path -LiteralPath $TargetPath) {
                Remove-Item -LiteralPath $TargetPath -Force -ErrorAction Stop
            }
            Move-Item -LiteralPath $BackupPath -Destination $TargetPath -Force -ErrorAction Stop
            if (Test-ValidPeExecutable -Path $TargetPath) {
                $usableExeAvailable = $true
                $restoredFromBackup = $true
                $rollbackOutcome = 'RestoredFromBackup'
                Write-UpdateLog "Предыдущий EXE успешно восстановлен из $BackupPath."
            } else {
                Write-UpdateLog "КРИТИЧЕСКАЯ ОШИБКА: восстановленный из $BackupPath файл не прошёл проверку PE."
            }
        } catch {
            Write-UpdateLog "КРИТИЧЕСКАЯ ОШИБКА ОТКАТА EXE: $($_.Exception.Message). Резервная копия $BackupPath сохранена."
        }
    } else {
        Write-UpdateLog "КРИТИЧЕСКАЯ ОШИБКА: не найдена резервная копия $BackupPath для отката после фазы $failedPhase."
    }

    # Restore settings backup only if candidate was launched or live settings file is missing.
    if (-not [string]::IsNullOrWhiteSpace($SettingsBackupPath) -and (Test-Path -LiteralPath $SettingsBackupPath) -and
        -not [string]::IsNullOrWhiteSpace($SettingsFilePath) -and
        ($null -ne $launchedCandidate -or -not (Test-Path -LiteralPath $SettingsFilePath))) {
        try {
            Copy-Item -LiteralPath $SettingsBackupPath -Destination $SettingsFilePath -Force -ErrorAction Stop
            Write-UpdateLog "Настройки восстановлены из резервной копии $SettingsBackupPath."
        } catch {
            Write-UpdateLog "Не удалось восстановить настройки: $($_.Exception.Message)"
        }
    }

    # Restore running service ONLY if updater stopped it (and original/restored EXE is usable). Never start a previously stopped service!
    if ($usableExeAvailable -and $serviceBelongs -and $serviceWasRunning -and $serviceStoppedByUpdater -and -not [string]::IsNullOrWhiteSpace($HostedServiceName)) {
        try {
            Start-Service -Name $HostedServiceName -ErrorAction Stop
            $svc = Get-Service -Name $HostedServiceName -ErrorAction Stop
            $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(25))
            Write-UpdateLog "Служба $HostedServiceName восстановлена в рабочее состояние."
        } catch {
            $serviceRestoreError = $_.Exception.Message
            Write-UpdateLog "Не удалось повторно запустить службу после отката: $serviceRestoreError"
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($TransactionFilePath)) {
        try {
            $failedTxPath = [System.IO.Path]::ChangeExtension($TransactionFilePath, '.failed.json')
            Write-JsonAtomic -Path $failedTxPath -Data @{
                transactionId = $TransactionId
                failedPhase = $failedPhase
                rollbackOutcome = $rollbackOutcome
                failedAtUtc = (Get-Date).ToUniversalTime().ToString('O')
                error = $failureReason
                serviceRestoreError = $serviceRestoreError
                usableExeAvailable = $usableExeAvailable
                restoredFromBackup = $restoredFromBackup
                restoredExe = $usableExeAvailable
                targetMovedToBackup = $targetMovedToBackup
                candidateInstalled = $candidateInstalled
                serviceStoppedByUpdater = $serviceStoppedByUpdater
                targetExecutablePath = $TargetPath
                backupExecutablePath = $BackupPath
                backupPreserved = (Test-Path -LiteralPath $BackupPath)
            }
            if ($rollbackOutcome -in @('OriginalIntact', 'RestoredFromBackup', 'AbortedProcessRunning') -and (Test-Path -LiteralPath $TransactionFilePath)) {
                Remove-Item -LiteralPath $TransactionFilePath -Force -ErrorAction SilentlyContinue
            }
        } catch { }
    }

    if ($usableExeAvailable -and -not $abortedWhileMainProcessAlive) {
        try {
            $restoreArgs = Build-LaunchArgs -IncludeAck $false
            if ($restoreArgs.Count -gt 0) {
                Start-Process -FilePath $TargetPath -ArgumentList $restoreArgs | Out-Null
            } else {
                Start-Process -FilePath $TargetPath | Out-Null
            }
            Write-UpdateLog "Исходная версия ZapretManager запущена после отмены обновления ($rollbackOutcome)."
        } catch {
            Write-UpdateLog "Не удалось запустить восстановленную версию: $($_.Exception.Message)"
        }
    }
}
finally {
    if ($mutexAcquired -and $null -ne $updaterMutex) {
        try { $updaterMutex.ReleaseMutex() } catch { }
    }
    if ($null -ne $updaterMutex) {
        try { $updaterMutex.Dispose() } catch { }
    }
    if ($updateSucceeded) {
        Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
    }
}
""";
    }

    private sealed record AssetMatch(string Name, string DownloadUrl, string? Digest);

    private readonly record struct LegacyComparableVersion(int Major, int Minor, int Patch, bool IsPrerelease)
        : IComparable<LegacyComparableVersion>
    {
        public int CompareTo(LegacyComparableVersion other)
        {
            var c = Major.CompareTo(other.Major);
            if (c != 0) return c;
            c = Minor.CompareTo(other.Minor);
            if (c != 0) return c;
            c = Patch.CompareTo(other.Patch);
            if (c != 0) return c;
            return IsPrerelease == other.IsPrerelease ? 0 : (IsPrerelease ? -1 : 1);
        }
    }
}
