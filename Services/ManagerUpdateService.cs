using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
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

        var transactionId = Guid.NewGuid().ToString("N");
        var fullTarget = Path.GetFullPath(currentExecutablePath);
        var backupPath = fullTarget + ".old";
        var logPath = Path.Combine(updateDirectory, "manager-update.log");
        var ackPath = Path.Combine(updateDirectory, $"ack-{transactionId}.json");
        var txPath = Path.Combine(updateDirectory, $"tx-{transactionId}.json");
        var scriptPath = Path.Combine(updateDirectory, $"apply-manager-update-{transactionId}.ps1");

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
            CreatedAtUtc: DateTimeOffset.UtcNow);

        AtomicFile.Write(txPath, JsonSerializer.SerializeToUtf8Bytes(transaction, JsonOptions));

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
        argsBuilder.Append($"-AckTimeoutSeconds {Math.Clamp(ackTimeoutSeconds, 5, 120)}");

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
    [int]$AckTimeoutSeconds = 25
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
            Start-Sleep -Milliseconds 200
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

Write-UpdateLog "Старт транзакционного обновления программы. Target=$TargetPath; ExpectedVersion=$ExpectedVersion; ServiceBelongs=$serviceBelongs; ServiceWasRunning=$serviceWasRunning; RestoreHidden=$restoreHidden."

for ($i = 0; $i -lt 120; $i++) {
    try {
        Get-Process -Id $CurrentProcessId -ErrorAction Stop | Out-Null
        Start-Sleep -Milliseconds 500
    } catch {
        break
    }
}

$backupCreated = $false
$targetReplaced = $false
$serviceStoppedByUpdater = $false
$serviceDowntime = $null
$launchedCandidate = $null
$updateSucceeded = $false
$failureReason = ''

try {
    if (Test-Path -LiteralPath $AckPath) {
        Remove-Item -LiteralPath $AckPath -Force -ErrorAction SilentlyContinue
    }

    if ($serviceBelongs -and $serviceWasRunning -and -not [string]::IsNullOrWhiteSpace($HostedServiceName)) {
        Write-UpdateLog "Останавливаем службу $HostedServiceName перед заменой EXE."
        $serviceDowntime = [System.Diagnostics.Stopwatch]::StartNew()
        $svc = Get-Service -Name $HostedServiceName -ErrorAction Stop
        if ($svc.Status -ne 'Stopped') {
            Stop-Service -Name $HostedServiceName -Force -ErrorAction Stop
            $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
            $serviceStoppedByUpdater = $true
        }
        Write-UpdateLog "Служба $HostedServiceName перешла в состояние Stopped."
    } elseif ($serviceBelongs -and -not $serviceWasRunning) {
        Write-UpdateLog "Служба $HostedServiceName установлена, но остановлена — оставляем остановленной без переустановки."
    }

    if (-not (Wait-TargetExeUnlocked -Path $TargetPath -TimeoutMs 15000)) {
        throw "Файл $TargetPath остался занят после завершения менеджера и службы."
    }

    if (Test-Path -LiteralPath $BackupPath) {
        Remove-Item -LiteralPath $BackupPath -Force
    }

    if (Test-Path -LiteralPath $TargetPath) {
        Move-Item -LiteralPath $TargetPath -Destination $BackupPath -Force
        $backupCreated = $true
        Write-UpdateLog "Текущий EXE перемещён во временную резервную копию $BackupPath."
    }

    Move-Item -LiteralPath $SourcePath -Destination $TargetPath -Force
    $targetReplaced = $true
    Write-UpdateLog "Новый EXE установлен по пути $TargetPath."

    if ($serviceStoppedByUpdater -and -not [string]::IsNullOrWhiteSpace($HostedServiceName)) {
        Write-UpdateLog "Восстанавливаем работу службы $HostedServiceName на обновлённом EXE."
        Start-Service -Name $HostedServiceName -ErrorAction Stop
        $svc = Get-Service -Name $HostedServiceName -ErrorAction Stop
        $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(25))
        if ($null -ne $serviceDowntime) {
            $serviceDowntime.Stop()
            Write-UpdateLog ("Служба $HostedServiceName снова запущена. Время простоя: {0} мс." -f $serviceDowntime.ElapsedMilliseconds)
        }
    }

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

    $updateSucceeded = $true
    Write-UpdateLog "Транзакция обновления подтверждена. Очищаем временную резервную копию и артефакты."

    if ($backupCreated -and (Test-Path -LiteralPath $BackupPath)) {
        Remove-Item -LiteralPath $BackupPath -Force -ErrorAction SilentlyContinue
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
    if (-not [string]::IsNullOrWhiteSpace($StagingDir) -and (Test-Path -LiteralPath $StagingDir)) {
        Remove-Item -LiteralPath $StagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-UpdateLog "Обновление программы завершено успешно."
}
catch {
    $failureReason = $_.Exception.Message
    Write-UpdateLog "ОШИБКА ОБНОВЛЕНИЯ: $failureReason. Выполняем откат."

    if ($null -ne $launchedCandidate) {
        try {
            if (-not $launchedCandidate.HasExited) {
                Stop-Process -Id $launchedCandidate.Id -Force -ErrorAction SilentlyContinue
                $launchedCandidate.WaitForExit(5000) | Out-Null
            }
        } catch { }
    }

    if ($serviceBelongs -and -not [string]::IsNullOrWhiteSpace($HostedServiceName)) {
        try {
            $svc = Get-Service -Name $HostedServiceName -ErrorAction SilentlyContinue
            if ($null -ne $svc -and $svc.Status -ne 'Stopped') {
                Stop-Service -Name $HostedServiceName -Force -ErrorAction SilentlyContinue
                $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(25))
            }
        } catch { }
    }

    $restoredExe = $false
    if ($backupCreated -and (Test-Path -LiteralPath $BackupPath)) {
        try {
            Wait-TargetExeUnlocked -Path $TargetPath -TimeoutMs 10000 | Out-Null
            if (Test-Path -LiteralPath $TargetPath) {
                Remove-Item -LiteralPath $TargetPath -Force -ErrorAction Stop
            }
            Move-Item -LiteralPath $BackupPath -Destination $TargetPath -Force -ErrorAction Stop
            $restoredExe = $true
            Write-UpdateLog "Предыдущий EXE успешно восстановлен из $BackupPath."
        } catch {
            Write-UpdateLog "КРИТИЧЕСКАЯ ОШИБКА ОТКАТА EXE: $($_.Exception.Message). Резервная копия $BackupPath сохранена."
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($SettingsBackupPath) -and (Test-Path -LiteralPath $SettingsBackupPath) -and
        -not [string]::IsNullOrWhiteSpace($SettingsFilePath)) {
        try {
            Copy-Item -LiteralPath $SettingsBackupPath -Destination $SettingsFilePath -Force -ErrorAction Stop
            Write-UpdateLog "Настройки восстановлены из резервной копии $SettingsBackupPath."
        } catch {
            Write-UpdateLog "Не удалось восстановить настройки: $($_.Exception.Message)"
        }
    }

    if ($serviceBelongs -and $serviceWasRunning -and $restoredExe -and -not [string]::IsNullOrWhiteSpace($HostedServiceName)) {
        try {
            Start-Service -Name $HostedServiceName -ErrorAction Stop
            $svc = Get-Service -Name $HostedServiceName -ErrorAction Stop
            $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(25))
            Write-UpdateLog "Служба $HostedServiceName восстановлена в рабочее состояние."
        } catch {
            Write-UpdateLog "Не удалось повторно запустить службу после отката: $($_.Exception.Message)"
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($TransactionFilePath) -and (Test-Path -LiteralPath $TransactionFilePath)) {
        try {
            $failedTxPath = [System.IO.Path]::ChangeExtension($TransactionFilePath, '.failed.json')
            $diagObj = @{
                transactionId = $TransactionId
                failedAtUtc = (Get-Date).ToUniversalTime().ToString('O')
                error = $failureReason
                restoredExe = $restoredExe
                backupPreserved = (Test-Path -LiteralPath $BackupPath)
            }
            $diagObj | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $failedTxPath -Encoding UTF8
            Remove-Item -LiteralPath $TransactionFilePath -Force -ErrorAction SilentlyContinue
        } catch { }
    }

    if ($restoredExe) {
        try {
            $restoreArgs = Build-LaunchArgs -IncludeAck $false
            if ($restoreArgs.Count -gt 0) {
                Start-Process -FilePath $TargetPath -ArgumentList $restoreArgs | Out-Null
            } else {
                Start-Process -FilePath $TargetPath | Out-Null
            }
            Write-UpdateLog "Предыдущая версия ZapretManager запущена после отката."
        } catch {
            Write-UpdateLog "Не удалось запустить восстановленную версию: $($_.Exception.Message)"
        }
    }
}
finally {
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
