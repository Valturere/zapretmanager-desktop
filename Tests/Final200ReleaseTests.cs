using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using ZapretManager.Desktop;
using ZapretManager.Models;
using ZapretManager.Services;

namespace ZapretManager.Tests;

public sealed class Final200ReleaseTests : IDisposable
{
    private readonly string _root;

    public Final200ReleaseTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"zm-final200-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void WinDivert_OwnerScenario_RunningDisabledFromCurrentBuildWithoutWinws_IsSuccessWithoutRemoveButton()
    {
        const string installBin = @"D:\Program Files\zapret-discord-youtube-1.10.4\bin";
        var input = new WinDivertDiagnosticInput(
            HasInstallation: true,
            InstallationBinPath: installBin,
            RequiredInstallationFilesPresent: true,
            MissingOrCorruptFileReason: null,
            WinwsRunning: false,
            ProcessQueryError: null,
            ServiceQuery: new WindowsServiceQueryResult(
                WindowsServiceQueryState.Running,
                DisplayName: "WinDivert",
                ErrorMessage: null,
                Win32ExitCode: 0,
                ServiceSpecificExitCode: 0,
                ServiceType: 1),
            RegisteredImagePath: @"\??\D:\Program Files\zapret-discord-youtube-1.10.4\bin\WinDivert64.sys",
            ServiceStartValue: 4, // Disabled
            ServiceTypeValue: 1,  // KERNEL_DRIVER
            RegisteredDriverFileExists: true);

        var (item, hasStale) = DiagnosticsService.EvaluateWinDivert(input);

        Assert.Equal(DiagnosticsSeverity.Success, item.Severity);
        Assert.Equal("Драйвер WinDivert загружен из текущей сборки Zapret. Признаков конфликта не обнаружено.", item.Message);
        Assert.False(hasStale);
    }

    [Fact]
    public void WinDivert_AbsentOrStoppedCurrentBuild_IsSuccessWithoutUnnecessaryDeleteButton()
    {
        const string installBin = @"C:\Zapret\bin";

        var absent = DiagnosticsService.EvaluateWinDivert(new WinDivertDiagnosticInput(
            HasInstallation: true,
            InstallationBinPath: installBin,
            RequiredInstallationFilesPresent: true,
            MissingOrCorruptFileReason: null,
            WinwsRunning: false,
            ProcessQueryError: null,
            ServiceQuery: new WindowsServiceQueryResult(WindowsServiceQueryState.NotFound),
            RegisteredImagePath: null,
            ServiceStartValue: null,
            ServiceTypeValue: null,
            RegisteredDriverFileExists: null));

        Assert.Equal(DiagnosticsSeverity.Success, absent.Item.Severity);
        Assert.False(absent.HasStaleWinDivert);

        var stoppedCurrent = DiagnosticsService.EvaluateWinDivert(new WinDivertDiagnosticInput(
            HasInstallation: true,
            InstallationBinPath: installBin,
            RequiredInstallationFilesPresent: true,
            MissingOrCorruptFileReason: null,
            WinwsRunning: false,
            ProcessQueryError: null,
            ServiceQuery: new WindowsServiceQueryResult(WindowsServiceQueryState.Stopped, Win32ExitCode: 1077),
            RegisteredImagePath: @"\??\C:\Zapret\bin\WinDivert64.sys",
            ServiceStartValue: 3,
            ServiceTypeValue: 1,
            RegisteredDriverFileExists: true));

        Assert.Equal(DiagnosticsSeverity.Success, stoppedCurrent.Item.Severity);
        Assert.False(stoppedCurrent.HasStaleWinDivert);
    }

    [Fact]
    public void WinDivert_DifferentFolderOrPrefixTrap_IsWarningAndNeverDeletesForeignDriver()
    {
        const string installBin = @"D:\Zapret\bin";

        // Prefix trap: D:\Zapret-other\bin must NOT match D:\Zapret\bin.
        var prefixTrap = DiagnosticsService.EvaluateWinDivert(new WinDivertDiagnosticInput(
            HasInstallation: true,
            InstallationBinPath: installBin,
            RequiredInstallationFilesPresent: true,
            MissingOrCorruptFileReason: null,
            WinwsRunning: false,
            ProcessQueryError: null,
            ServiceQuery: new WindowsServiceQueryResult(WindowsServiceQueryState.Running, Win32ExitCode: 0),
            RegisteredImagePath: @"\??\D:\Zapret-other\bin\WinDivert64.sys",
            ServiceStartValue: 3,
            ServiceTypeValue: 1,
            RegisteredDriverFileExists: true));

        Assert.Equal(DiagnosticsSeverity.Warning, prefixTrap.Item.Severity);
        Assert.False(prefixTrap.HasStaleWinDivert);
        Assert.Contains("само по себе не доказывает несовместимость", prefixTrap.Item.Details ?? string.Empty);

        // Foreign existing app driver (stopped): warning, NEVER offer delete!
        var foreignStopped = DiagnosticsService.EvaluateWinDivert(new WinDivertDiagnosticInput(
            HasInstallation: true,
            InstallationBinPath: installBin,
            RequiredInstallationFilesPresent: true,
            MissingOrCorruptFileReason: null,
            WinwsRunning: false,
            ProcessQueryError: null,
            ServiceQuery: new WindowsServiceQueryResult(WindowsServiceQueryState.Stopped, Win32ExitCode: 0),
            RegisteredImagePath: @"\??\C:\OtherApp\WinDivert64.sys",
            ServiceStartValue: 3,
            ServiceTypeValue: 1,
            RegisteredDriverFileExists: true));

        Assert.Equal(DiagnosticsSeverity.Warning, foreignStopped.Item.Severity);
        Assert.False(foreignStopped.HasStaleWinDivert);
    }

    [Fact]
    public void WinDivert_UnknownOwnershipAndQueryErrors_AreWarning()
    {
        var unknownPath = DiagnosticsService.EvaluateWinDivert(new WinDivertDiagnosticInput(
            HasInstallation: true,
            InstallationBinPath: @"C:\Zapret\bin",
            RequiredInstallationFilesPresent: true,
            MissingOrCorruptFileReason: null,
            WinwsRunning: false,
            ProcessQueryError: null,
            ServiceQuery: new WindowsServiceQueryResult(WindowsServiceQueryState.Running, Win32ExitCode: 0),
            RegisteredImagePath: null,
            ServiceStartValue: 3,
            ServiceTypeValue: 1,
            RegisteredDriverFileExists: null));

        Assert.Equal(DiagnosticsSeverity.Warning, unknownPath.Item.Severity);
        Assert.False(unknownPath.HasStaleWinDivert);

        var accessDenied = DiagnosticsService.EvaluateWinDivert(new WinDivertDiagnosticInput(
            HasInstallation: true,
            InstallationBinPath: @"C:\Zapret\bin",
            RequiredInstallationFilesPresent: true,
            MissingOrCorruptFileReason: null,
            WinwsRunning: false,
            ProcessQueryError: null,
            ServiceQuery: new WindowsServiceQueryResult(WindowsServiceQueryState.AccessDenied, ErrorMessage: "Access denied"),
            RegisteredImagePath: null,
            ServiceStartValue: null,
            ServiceTypeValue: null,
            RegisteredDriverFileExists: null));

        Assert.Equal(DiagnosticsSeverity.Warning, accessDenied.Item.Severity);
        Assert.False(accessDenied.HasStaleWinDivert);
    }

    [Fact]
    public void WinDivert_MissingFilesOrConfirmedLoadError_IsError_AndOrphanedZapretStoppedAllowsSafeRemoval()
    {
        var missingFiles = DiagnosticsService.EvaluateWinDivert(new WinDivertDiagnosticInput(
            HasInstallation: true,
            InstallationBinPath: @"C:\Zapret\bin",
            RequiredInstallationFilesPresent: false,
            MissingOrCorruptFileReason: "Файл WinDivert64.sys не найден в папке bin.",
            WinwsRunning: false,
            ProcessQueryError: null,
            ServiceQuery: new WindowsServiceQueryResult(WindowsServiceQueryState.NotFound),
            RegisteredImagePath: null,
            ServiceStartValue: null,
            ServiceTypeValue: null,
            RegisteredDriverFileExists: null));

        Assert.Equal(DiagnosticsSeverity.Error, missingFiles.Item.Severity);
        Assert.False(missingFiles.HasStaleWinDivert);

        var loadError = DiagnosticsService.EvaluateWinDivert(new WinDivertDiagnosticInput(
            HasInstallation: true,
            InstallationBinPath: @"C:\Zapret\bin",
            RequiredInstallationFilesPresent: true,
            MissingOrCorruptFileReason: null,
            WinwsRunning: false,
            ProcessQueryError: null,
            ServiceQuery: new WindowsServiceQueryResult(WindowsServiceQueryState.Stopped, Win32ExitCode: 577),
            RegisteredImagePath: @"\??\C:\Zapret\bin\WinDivert64.sys",
            ServiceStartValue: 3,
            ServiceTypeValue: 1,
            RegisteredDriverFileExists: true));

        Assert.Equal(DiagnosticsSeverity.Error, loadError.Item.Severity);
        Assert.False(loadError.HasStaleWinDivert);

        var orphanedStoppedZapret = DiagnosticsService.EvaluateWinDivert(new WinDivertDiagnosticInput(
            HasInstallation: true,
            InstallationBinPath: @"C:\Zapret-2.0.0\bin",
            RequiredInstallationFilesPresent: true,
            MissingOrCorruptFileReason: null,
            WinwsRunning: false,
            ProcessQueryError: null,
            ServiceQuery: new WindowsServiceQueryResult(WindowsServiceQueryState.Stopped, Win32ExitCode: 0),
            RegisteredImagePath: @"\??\C:\Old\zapret-1.9.0\bin\WinDivert64.sys",
            ServiceStartValue: 3,
            ServiceTypeValue: 1,
            RegisteredDriverFileExists: false));

        Assert.Equal(DiagnosticsSeverity.Warning, orphanedStoppedZapret.Item.Severity);
        Assert.True(orphanedStoppedZapret.HasStaleWinDivert);
    }

    [Fact]
    public void WinDivert_CanonicalPathNormalization_HandlesNtPrefixesAndQuotes()
    {
        Assert.True(DiagnosticsService.TryNormalizeWinDivertPath(
            "\"\\??\\D:\\Program Files\\zapret-discord-youtube-1.10.4\\bin\\WinDivert64.sys\"",
            out var normalized));
        Assert.Equal(@"D:\Program Files\zapret-discord-youtube-1.10.4\bin\WinDivert64.sys", normalized);
        Assert.True(DiagnosticsService.IsDriverPathInInstallationBin(
            normalized,
            @"D:\Program Files\zapret-discord-youtube-1.10.4\bin\"));
        Assert.False(DiagnosticsService.IsDriverPathInInstallationBin(
            @"D:\Program Files\zapret-discord-youtube-1.10.4-copy\bin\WinDivert64.sys",
            @"D:\Program Files\zapret-discord-youtube-1.10.4\bin"));
    }

    [Fact]
    public void ListEditor_PreservesUtf8Bom_Crlf_Cyrillic_AndComputesExactRevisionAndByteLength()
    {
        var (session, installRoot) = CreateTestSessionWithInstallation();
        var listPath = Path.Combine(installRoot, "lists", "list-general-user.txt");
        var initialText = "# Пользовательский список с кириллицей\r\nexample.com\r\n";
        var initialBytes = DesktopSession.EncodeUtf8Bytes(initialText, emitBom: true);
        Assert.Equal(0xEF, initialBytes[0]);
        Assert.Equal(0xBB, initialBytes[1]);
        Assert.Equal(0xBF, initialBytes[2]);
        File.WriteAllBytes(listPath, initialBytes);

        var openedJson = JsonSerializer.SerializeToElement(session.OpenEditableList("include"), DesktopSession.Json);
        Assert.True(openedJson.GetProperty("supported").GetBoolean());
        Assert.Equal("UTF-8 с BOM", openedJson.GetProperty("encoding").GetString());
        Assert.Equal("CRLF", openedJson.GetProperty("lineEnding").GetString());
        Assert.Equal(initialBytes.LongLength, openedJson.GetProperty("byteLength").GetInt64());
        var revision = openedJson.GetProperty("revision").GetString()!;

        // Simulate browser <textarea> which sends LF-only string back on save!
        var editedFromTextarea = "# Пользовательский список с кириллицей\nexample.com\nnewdomain.org\n";
        var beginJson = JsonSerializer.SerializeToElement(
            session.BeginChunkedSaveList(new DesktopSession.ListSaveBeginRequest("include", revision, editedFromTextarea.Length)),
            DesktopSession.Json);
        var token = beginJson.GetProperty("token").GetString()!;
        session.AppendChunkedSaveList(new DesktopSession.ListSaveAppendRequest(token, editedFromTextarea));
        var commitJson = JsonSerializer.SerializeToElement(
            session.CommitChunkedSaveList(new DesktopSession.ListSaveCommitRequest(token)),
            DesktopSession.Json);

        var writtenBytes = File.ReadAllBytes(listPath);
        Assert.True(writtenBytes.Length >= 3);
        Assert.Equal(0xEF, writtenBytes[0]);
        Assert.Equal(0xBB, writtenBytes[1]);
        Assert.Equal(0xBF, writtenBytes[2]);

        var expectedText = "# Пользовательский список с кириллицей\r\nexample.com\r\nnewdomain.org\r\n";
        Assert.Equal(expectedText, Encoding.UTF8.GetString(writtenBytes, 3, writtenBytes.Length - 3));
        Assert.Equal(writtenBytes.LongLength, commitJson.GetProperty("byteLength").GetInt64());
        var expectedRev = Convert.ToHexString(SHA256.HashData(writtenBytes));
        var returnedRev = commitJson.GetProperty("revision").GetString()!;
        Assert.Equal(expectedRev, returnedRev);

        var statusJson = JsonSerializer.SerializeToElement(
            session.CheckEditableListStatus(new DesktopSession.ListStatusRequest("include", returnedRev)),
            DesktopSession.Json);
        Assert.False(statusJson.GetProperty("externalChanged").GetBoolean());
    }

    [Fact]
    public void ListEditor_PreservesUtf8WithoutBom_AndLfLineEndings()
    {
        var (session, installRoot) = CreateTestSessionWithInstallation();
        var listPath = Path.Combine(installRoot, "lists", "list-exclude-user.txt");
        var initialText = "# Исключения LF\nlocal.test\n";
        var initialBytes = new UTF8Encoding(false).GetBytes(initialText);
        File.WriteAllBytes(listPath, initialBytes);

        var openedJson = JsonSerializer.SerializeToElement(session.OpenEditableList("exclude"), DesktopSession.Json);
        Assert.Equal("UTF-8", openedJson.GetProperty("encoding").GetString());
        Assert.Equal("LF", openedJson.GetProperty("lineEnding").GetString());
        var revision = openedJson.GetProperty("revision").GetString()!;

        var edited = "# Исключения LF\nlocal.test\nsecond.test\n";
        var beginJson = JsonSerializer.SerializeToElement(
            session.BeginChunkedSaveList(new DesktopSession.ListSaveBeginRequest("exclude", revision, edited.Length)),
            DesktopSession.Json);
        var token = beginJson.GetProperty("token").GetString()!;
        session.AppendChunkedSaveList(new DesktopSession.ListSaveAppendRequest(token, edited));
        var commitJson = JsonSerializer.SerializeToElement(
            session.CommitChunkedSaveList(new DesktopSession.ListSaveCommitRequest(token)),
            DesktopSession.Json);

        var writtenBytes = File.ReadAllBytes(listPath);
        Assert.False(writtenBytes.Length >= 3 && writtenBytes[0] == 0xEF && writtenBytes[1] == 0xBB && writtenBytes[2] == 0xBF);
        var writtenText = Encoding.UTF8.GetString(writtenBytes);
        Assert.DoesNotContain("\r\n", writtenText);
        Assert.Equal(edited, writtenText);
        Assert.Equal(writtenBytes.LongLength, commitJson.GetProperty("byteLength").GetInt64());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(writtenBytes)), commitJson.GetProperty("revision").GetString());
    }

    [Fact]
    public void ListEditor_RejectsUnsupportedEncodingsNonDestructivelyAndSuggestsNotepad()
    {
        var (session, installRoot) = CreateTestSessionWithInstallation();
        var listPath = Path.Combine(installRoot, "lists", "list-general-user.txt");

        // 1. UTF-16 LE with BOM
        var utf16Bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("example.com\r\n")).ToArray();
        File.WriteAllBytes(listPath, utf16Bytes);
        var utf16Opened = JsonSerializer.SerializeToElement(session.OpenEditableList("include"), DesktopSession.Json);
        Assert.False(utf16Opened.GetProperty("supported").GetBoolean());
        Assert.True(utf16Opened.GetProperty("unsupportedEncoding").GetBoolean());
        Assert.Equal("UTF-16 LE", utf16Opened.GetProperty("encoding").GetString());
        Assert.Contains("Блокнот", utf16Opened.GetProperty("message").GetString() ?? string.Empty);

        // 2. Windows-1251 Cyrillic bytes (invalid UTF-8 sequence — must NOT decode with U+FFFD!)
        var cp1251Bytes = new byte[] { (byte)'#', (byte)' ', 0xCF, 0xF0, 0xE8, 0xE2, 0xE5, 0xF2, (byte)'\n' };
        File.WriteAllBytes(listPath, cp1251Bytes);
        var cp1251Opened = JsonSerializer.SerializeToElement(session.OpenEditableList("include"), DesktopSession.Json);
        Assert.False(cp1251Opened.GetProperty("supported").GetBoolean());
        Assert.True(cp1251Opened.GetProperty("unsupportedEncoding").GetBoolean());
        Assert.Contains("Блокнот", cp1251Opened.GetProperty("message").GetString() ?? string.Empty);
        // Verify original file on disk was NOT modified.
        Assert.Equal(cp1251Bytes, File.ReadAllBytes(listPath));
    }

    [Fact]
    public void Stable200Version_DoesNotOfferDowngradeToPublishedV110()
    {
        Assert.False(ReleaseVersion.IsNewer("1.1.0", "2.0.0"));
        Assert.True(ReleaseVersion.IsNewer("2.0.0", "1.1.0"));
        Assert.True(ReleaseVersion.IsNewer("2.0.0", "2.0.0-rc.3"));

        var comparison = DesktopSession.EvaluateComponentComparison(
            isInstalled: true,
            installedVersion: "2.0.0",
            availableVersion: "1.1.0",
            candidateCompatible: true,
            checkError: null);

        Assert.False(comparison.UpdateAvailable);
        Assert.Equal("ahead", comparison.Status);
    }

    [Fact]
    public void EmbeddedLicenses_ContainOfflineDotNetRuntimeNoticesAndNoFrameFlowGpl()
    {
        var licensesJson = JsonSerializer.SerializeToElement(DesktopSession.ReadEmbeddedLicenses(), DesktopSession.Json);
        var mit = licensesJson.GetProperty("mit").GetString() ?? string.Empty;
        var notices = licensesJson.GetProperty("notices").GetString() ?? string.Empty;

        Assert.Contains("MIT License", mit);
        Assert.Contains("Valturere", mit);
        Assert.Contains("React, React DOM (`19.2.7`) и Scheduler (`0.27.0`)", notices);
        Assert.Contains("MICROSOFT .NET LIBRARY", notices);
        Assert.Contains("License notice for Unicode data", notices);
        Assert.Contains("License notice for zlib-ng", notices);
        Assert.DoesNotContain("FrameFlow", notices, StringComparison.OrdinalIgnoreCase);
    }

    private (DesktopSession Session, string InstallRoot) CreateTestSessionWithInstallation()
    {
        var appData = Path.Combine(_root, "appdata");
        var installRoot = Path.Combine(_root, "zapret-2.0.0");
        Directory.CreateDirectory(appData);
        Directory.CreateDirectory(Path.Combine(installRoot, "bin"));
        Directory.CreateDirectory(Path.Combine(installRoot, "lists"));
        Directory.CreateDirectory(Path.Combine(installRoot, "utils"));
        Directory.CreateDirectory(Path.Combine(installRoot, "lua"));

        var pe64 = new byte[128];
        pe64[0] = (byte)'M';
        pe64[1] = (byte)'Z';
        File.WriteAllBytes(Path.Combine(installRoot, "bin", "winws2.exe"), pe64);
        File.WriteAllBytes(Path.Combine(installRoot, "bin", "WinDivert.dll"), pe64);
        File.WriteAllBytes(Path.Combine(installRoot, "bin", "WinDivert64.sys"), pe64);
        File.WriteAllBytes(Path.Combine(installRoot, "bin", "cygwin1.dll"), pe64);
        File.WriteAllText(Path.Combine(installRoot, "lua", "zapret-lib.lua"), "-- lib");
        File.WriteAllText(Path.Combine(installRoot, "lua", "zapret-antidpi.lua"), "-- antidpi");
        File.WriteAllText(Path.Combine(installRoot, "service.bat"), "set \"LOCAL_VERSION=2.0.0\"\r\n");
        File.WriteAllText(Path.Combine(installRoot, "general.bat"), "@echo off\r\n");

        var settingsService = new AppSettingsService(appData);
        settingsService.Save(new AppSettings
        {
            LastInstallationPath = installRoot
        });

        var session = new DesktopSession(settingsService, isolated: false);
        session.Initialize();
        return (session, installRoot);
    }
}
