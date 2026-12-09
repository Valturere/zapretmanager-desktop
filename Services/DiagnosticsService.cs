using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using ZapretManager.Models;

namespace ZapretManager.Services;

internal enum WindowsServiceQueryState
{
    Running,
    Stopped,
    StartPending,
    StopPending,
    Paused,
    PausePending,
    ContinuePending,
    NotFound,
    AccessDenied,
    UnknownError
}

internal readonly record struct WindowsServiceQueryResult(
    WindowsServiceQueryState State,
    string? DisplayName = null,
    string? ErrorMessage = null,
    int? Win32ExitCode = null,
    int? ServiceSpecificExitCode = null,
    int? ServiceType = null);

internal sealed record WinDivertDiagnosticInput(
    bool HasInstallation,
    string? InstallationBinPath,
    bool RequiredInstallationFilesPresent,
    string? MissingOrCorruptFileReason,
    bool WinwsRunning,
    string? ProcessQueryError,
    WindowsServiceQueryResult ServiceQuery,
    string? RegisteredImagePath,
    int? ServiceStartValue,
    int? ServiceTypeValue,
    bool? RegisteredDriverFileExists);

internal enum EnumerationOutcome
{
    Success,
    Partial,
    AccessDenied,
    Failed
}

internal readonly record struct ServiceEntry(string ServiceName, string DisplayName);

internal sealed record ServiceEnumerationResult(
    EnumerationOutcome Outcome,
    IReadOnlyList<ServiceEntry> Services,
    int UnreadableCount = 0,
    string? ErrorMessage = null);

internal sealed record NetworkAdapterEnumerationResult(
    EnumerationOutcome Outcome,
    string[] ActiveVpnMatches,
    string[] AllVpnAdapterMatches,
    string? ErrorMessage = null);

internal enum TcpTimestampsState
{
    Enabled,
    Disabled,
    Indeterminate
}

public sealed class DiagnosticsService
{
    private static readonly string[] ConflictingBypassServices = ["GoodbyeDPI", "discordfix_zapret", "winws1", "winws2"];
    private static readonly Encoding OemEncoding = Encoding.GetEncoding(866);
    private static readonly string LocalAppDataPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string[] VpnMarkers =
    [
        "VPN",
        "HAPP",
        "WINTUN",
        "WIREGUARD",
        "OPENVPN",
        "TAP",
        "TUN",
        "TAILSCALE",
        "ZEROTIER",
        "AMNEZIA",
        "OUTLINE",
        "TUN2SOCKS",
        "RADMIN"
    ];
    private static readonly (string BrowserName, string LocalStatePath)[] BrowserSecureDnsCandidates =
    [
        ("Chrome", Path.Combine(LocalAppDataPath, "Google", "Chrome", "User Data", "Local State")),
        ("Edge", Path.Combine(LocalAppDataPath, "Microsoft", "Edge", "User Data", "Local State")),
        ("Brave", Path.Combine(LocalAppDataPath, "BraveSoftware", "Brave-Browser", "User Data", "Local State")),
        ("Yandex", Path.Combine(LocalAppDataPath, "Yandex", "YandexBrowser", "User Data", "Local State"))
    ];

    internal static int GetPlannedCheckCount(ZapretInstallation? installation)
        => installation is not null ? 16 : 13;

    public async Task<DiagnosticsReport> RunAsync(
        ZapretInstallation? installation,
        IProgress<DiagnosticsProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var items = new List<DiagnosticsCheckItem>();
        var totalChecks = GetPlannedCheckCount(installation);

        void ReportStatus(string text)
        {
            progress?.Report(new DiagnosticsProgressUpdate
            {
                StatusText = text,
                CompletedChecks = items.Count,
                TotalChecks = totalChecks
            });
        }

        void AddItem(DiagnosticsCheckItem item)
        {
            items.Add(item);
            progress?.Report(new DiagnosticsProgressUpdate
            {
                StatusText = $"Проверено {items.Count} из {totalChecks}: {item.Title}",
                Item = item,
                CompletedChecks = items.Count,
                TotalChecks = totalChecks
            });
        }

        async Task RunCheckAsync(string statusText, Func<DiagnosticsCheckItem> check)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReportStatus(statusText);
            var item = await Task.Run(check, cancellationToken);
            AddItem(item);
        }

        async Task<T> RunStepAsync<T>(string statusText, Func<T> step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReportStatus(statusText);
            return await Task.Run(step, cancellationToken);
        }

        // Enumerate installed Windows services once per diagnostics run so conflict checks stay fast and consistent.
        var serviceEnumeration = await Task.Run(EnumerateServices, cancellationToken);

        await RunCheckAsync("Проверяем Base Filtering Engine...", CheckBaseFilteringEngine);
        await RunCheckAsync("Проверяем системный прокси...", CheckProxy);
        await RunCheckAsync("Проверяем Adguard...", CheckAdguard);
        await RunCheckAsync("Проверяем Killer...", () => EvaluateKillerServices(serviceEnumeration));
        await RunCheckAsync("Проверяем Intel Connectivity...", () => EvaluateIntelConnectivity(serviceEnumeration));
        await RunCheckAsync("Проверяем Check Point...", () => EvaluateCheckPoint(serviceEnumeration));
        await RunCheckAsync("Проверяем SmartByte...", () => EvaluateSmartByte(serviceEnumeration));

        if (installation is not null)
        {
            await RunCheckAsync("Проверяем драйвер WinDivert...", () => CheckWinDivertDriverFile(installation));
            await RunCheckAsync("Проверяем кириллицу в пути...", () => new DiagnosticsCheckItem
            {
                Title = "Кириллица в пути zapret",
                Severity = InstallationPathDiagnostics.ContainsCyrillic(installation.RootPath) ? DiagnosticsSeverity.Warning : DiagnosticsSeverity.Success,
                Message = InstallationPathDiagnostics.ContainsCyrillic(installation.RootPath)
                    ? @"Путь установки содержит кириллические символы. Если обход работает нестабильно, попробуйте путь вроде C:\zapret."
                    : "Кириллических символов в пути нет."
            });
            await RunCheckAsync("Проверяем папку OneDrive...", () =>
            {
                var inside = InstallationPathDiagnostics.IsInsideOneDrive(installation.RootPath, InstallationPathDiagnostics.GetOneDriveRoots());
                return new DiagnosticsCheckItem
                {
                    Title = "OneDrive",
                    Severity = inside ? DiagnosticsSeverity.Warning : DiagnosticsSeverity.Success,
                    Message = inside ? "Zapret находится в папке OneDrive. Синхронизация может блокировать файлы; перенесите установку за её пределы."
                        : "Zapret находится вне папок OneDrive."
                };
            });
        }

        await RunCheckAsync("Проверяем VPN...", () => CheckVpnServices(serviceEnumeration));
        await RunCheckAsync("Проверяем Secure DNS...", CheckSecureDns);
        await RunCheckAsync("Проверяем hosts...", CheckHostsFile);

        var tcpCheck = await RunStepAsync("Проверяем TCP timestamps...", () =>
            CheckTcpTimestampsAsync(cancellationToken).GetAwaiter().GetResult());
        AddItem(tcpCheck.Item);

        var staleWinDivertCheck = await RunStepAsync("Проверяем WinDivert...", () => CheckStaleWinDivert(installation));
        AddItem(staleWinDivertCheck.Item);

        var conflictingServicesCheck = await RunStepAsync("Проверяем конфликтующие bypass-службы...", CheckConflictingServices);
        AddItem(conflictingServicesCheck.Item);

        ReportStatus("Диагностика завершена.");

        return new DiagnosticsReport
        {
            Items = items,
            NeedsTcpTimestampFix = tcpCheck.NeedsFix,
            HasStaleWinDivert = staleWinDivertCheck.HasStaleWinDivert,
            ConflictingServices = conflictingServicesCheck.Services
        };
    }

    public Task<bool> EnableTcpTimestampsAsync(CancellationToken cancellationToken = default)
        => RunNetshMutationAsync("interface tcp set global timestamps=enabled", cancellationToken);

    public async Task<bool> RemoveStaleWinDivertAsync(ZapretInstallation? installation, CancellationToken cancellationToken = default)
    {
        if (IsAnyWinwsRunning()) return false;
        var inspection = InspectWinDivert(installation, winwsRunning: false, processError: null);
        var (_, hasStale) = EvaluateWinDivert(inspection);
        if (!hasStale) return false;
        return await RunScMutationAsync("delete", "WinDivert", cancellationToken);
    }

    public async Task<IReadOnlyList<string>> RemoveConflictingServicesAsync(IEnumerable<string> services, CancellationToken cancellationToken = default)
    {
        var removed = new List<string>();

        foreach (var serviceName in services.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!ServiceExists(serviceName))
            {
                continue;
            }

            _ = await RunScMutationAsync("stop", serviceName, cancellationToken);
            if (await RunScMutationAsync("delete", serviceName, cancellationToken))
            {
                removed.Add(serviceName);
            }
        }

        return removed;
    }

    private static DiagnosticsCheckItem CheckBaseFilteringEngine()
    {
        var bfe = QueryService("BFE");
        var firewall = QueryService("MpsSvc");
        return EvaluateBaseFilteringEngine(bfe, firewall);
    }

    internal static DiagnosticsCheckItem EvaluateBaseFilteringEngine(
        WindowsServiceQueryResult bfe,
        WindowsServiceQueryResult firewall)
    {
        if (bfe.State == WindowsServiceQueryState.Running)
        {
            if (firewall.State == WindowsServiceQueryState.Running)
            {
                return new DiagnosticsCheckItem
                {
                    Title = "Base Filtering Engine",
                    Severity = DiagnosticsSeverity.Success,
                    Message = "Службы Base Filtering Engine (BFE) и брандмауэр Windows (MpsSvc) работают."
                };
            }

            if (firewall.State is WindowsServiceQueryState.Stopped or WindowsServiceQueryState.StopPending or WindowsServiceQueryState.Paused)
            {
                return new DiagnosticsCheckItem
                {
                    Title = "Base Filtering Engine",
                    Severity = DiagnosticsSeverity.Warning,
                    Message = "Служба BFE работает, но служба брандмауэра Windows (MpsSvc) остановлена.",
                    Details = "Некоторые фильтры и правила сети могут работать иначе при остановленном MpsSvc."
                };
            }

            return new DiagnosticsCheckItem
            {
                Title = "Base Filtering Engine",
                Severity = DiagnosticsSeverity.Success,
                Message = "Служба BFE работает.",
                Details = firewall.State == WindowsServiceQueryState.NotFound
                    ? "Служба MpsSvc не найдена в системе."
                    : $"Состояние службы MpsSvc: {FormatServiceState(firewall)}."
            };
        }

        if (bfe.State is WindowsServiceQueryState.StartPending or WindowsServiceQueryState.ContinuePending)
        {
            return new DiagnosticsCheckItem
            {
                Title = "Base Filtering Engine",
                Severity = DiagnosticsSeverity.Warning,
                Message = "Служба BFE находится в процессе запуска.",
                Details = $"Текущее состояние: {FormatServiceState(bfe)}; MpsSvc: {FormatServiceState(firewall)}."
            };
        }

        if (bfe.State is WindowsServiceQueryState.AccessDenied or WindowsServiceQueryState.UnknownError)
        {
            return new DiagnosticsCheckItem
            {
                Title = "Base Filtering Engine",
                Severity = DiagnosticsSeverity.Warning,
                Message = bfe.State == WindowsServiceQueryState.AccessDenied
                    ? "Недостаточно прав для проверки состояния службы BFE."
                    : "Не удалось определить состояние службы BFE.",
                Details = string.IsNullOrWhiteSpace(bfe.ErrorMessage)
                    ? $"Ошибка запроса SCM (MpsSvc: {FormatServiceState(firewall)})."
                    : $"{bfe.ErrorMessage} (MpsSvc: {FormatServiceState(firewall)})."
            };
        }

        if (bfe.State == WindowsServiceQueryState.NotFound)
        {
            return new DiagnosticsCheckItem
            {
                Title = "Base Filtering Engine",
                Severity = DiagnosticsSeverity.Error,
                Message = "Служба Base Filtering Engine (BFE) не найдена в системе.",
                Details = $"MpsSvc: {FormatServiceState(firewall)}."
            };
        }

        // BFE is genuinely Stopped / StopPending / Paused.
        return new DiagnosticsCheckItem
        {
            Title = "Base Filtering Engine",
            Severity = DiagnosticsSeverity.Error,
            Message = "Служба Base Filtering Engine (BFE) остановлена.",
            Details = $"Фактическое состояние BFE: {FormatServiceState(bfe)}; MpsSvc: {FormatServiceState(firewall)}."
        };
    }

    private static string FormatServiceState(WindowsServiceQueryResult result) => result.State switch
    {
        WindowsServiceQueryState.Running => "Running",
        WindowsServiceQueryState.Stopped => "Stopped",
        WindowsServiceQueryState.StartPending => "StartPending",
        WindowsServiceQueryState.StopPending => "StopPending",
        WindowsServiceQueryState.Paused => "Paused",
        WindowsServiceQueryState.PausePending => "PausePending",
        WindowsServiceQueryState.ContinuePending => "ContinuePending",
        WindowsServiceQueryState.NotFound => "не найдена",
        WindowsServiceQueryState.AccessDenied => "нет доступа",
        _ => "неизвестно"
    };

    private static DiagnosticsCheckItem CheckProxy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            var proxyEnabled = Convert.ToInt32(key?.GetValue("ProxyEnable") ?? 0) == 1;
            var proxyServer = key?.GetValue("ProxyServer")?.ToString();

            return new DiagnosticsCheckItem
            {
                Title = "Системный прокси",
                Severity = proxyEnabled ? DiagnosticsSeverity.Warning : DiagnosticsSeverity.Success,
                Message = proxyEnabled
                    ? $"Прокси включён: {proxyServer ?? "неизвестно"}. Убедись, что он действительно нужен."
                    : "Прокси не включён."
            };
        }
        catch (Exception ex)
        {
            return new DiagnosticsCheckItem
            {
                Title = "Системный прокси",
                Severity = DiagnosticsSeverity.Warning,
                Message = $"Не удалось проверить прокси: {ex.Message}"
            };
        }
    }

    private static async Task<(DiagnosticsCheckItem Item, bool NeedsFix)> CheckTcpTimestampsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (exitCode, output) = await RunCommandCaptureWithExitCodeAsync("netsh", "interface tcp show global", cancellationToken);
            return EvaluateTcpTimestamps(output, exitCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (new DiagnosticsCheckItem
            {
                Title = "TCP timestamps",
                Severity = DiagnosticsSeverity.Warning,
                Message = "Не удалось проверить состояние TCP timestamps.",
                Details = ex.Message
            }, false);
        }
    }

    internal static (DiagnosticsCheckItem Item, bool NeedsFix) EvaluateTcpTimestamps(string output, int exitCode)
    {
        var state = exitCode != 0 ? TcpTimestampsState.Indeterminate : ParseTcpTimestampsState(output);
        return state switch
        {
            TcpTimestampsState.Enabled => (new DiagnosticsCheckItem
            {
                Title = "TCP timestamps",
                Severity = DiagnosticsSeverity.Success,
                Message = "TCP timestamps включены."
            }, false),
            TcpTimestampsState.Disabled => (new DiagnosticsCheckItem
            {
                Title = "TCP timestamps",
                Severity = DiagnosticsSeverity.Warning,
                Message = "TCP timestamps выключены. Flowseal рекомендует включить их."
            }, true),
            _ => (new DiagnosticsCheckItem
            {
                Title = "TCP timestamps",
                Severity = DiagnosticsSeverity.Warning,
                Message = "Не удалось достоверно определить состояние TCP timestamps.",
                Details = string.IsNullOrWhiteSpace(output)
                    ? $"netsh вернул код выхода {exitCode} без данных."
                    : $"Код выхода netsh: {exitCode}."
            }, false)
        };
    }

    internal static TcpTimestampsState ParseTcpTimestampsState(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return TcpTimestampsState.Indeterminate;
        }

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!ContainsAny(line, "timestamp", "timestamps", "rfc 1323", "временн", "метк"))
            {
                continue;
            }

            if (ContainsAny(line, "enabled", "включ", "разреш"))
            {
                return TcpTimestampsState.Enabled;
            }

            if (ContainsAny(line, "disabled", "выключ", "отключ", "запрещ"))
            {
                return TcpTimestampsState.Disabled;
            }
        }

        return TcpTimestampsState.Indeterminate;
    }

    private static bool ContainsAny(string value, params string[] markers)
    {
        return markers.Any(marker => value.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private static DiagnosticsCheckItem CheckAdguard()
    {
        try
        {
            var processes = Process.GetProcessesByName("AdguardSvc");
            var found = processes.Length > 0;
            foreach (var p in processes) p.Dispose();
            return new DiagnosticsCheckItem
            {
                Title = "Adguard",
                Severity = found ? DiagnosticsSeverity.Error : DiagnosticsSeverity.Success,
                Message = found
                    ? "Обнаружен AdguardSvc.exe. Он может конфликтовать с Discord и zapret."
                    : "Adguard не обнаружен."
            };
        }
        catch (Exception ex)
        {
            var svc = QueryService("AdguardSvc");
            if (svc.State is WindowsServiceQueryState.Running or WindowsServiceQueryState.StartPending)
            {
                return new DiagnosticsCheckItem
                {
                    Title = "Adguard",
                    Severity = DiagnosticsSeverity.Error,
                    Message = "Обнаружена активная служба AdguardSvc. Она может конфликтовать с Discord и zapret."
                };
            }

            return new DiagnosticsCheckItem
            {
                Title = "Adguard",
                Severity = DiagnosticsSeverity.Warning,
                Message = "Не удалось проверить наличие AdguardSvc.",
                Details = ex.Message
            };
        }
    }

    private static DiagnosticsCheckItem BuildIncompleteServiceCheck(string title, ServiceEnumerationResult result, string noneMessage) =>
        result.Outcome switch
        {
            EnumerationOutcome.AccessDenied => new DiagnosticsCheckItem
            {
                Title = title,
                Severity = DiagnosticsSeverity.Warning,
                Message = "Недостаточно прав для перечисления служб Windows — проверка не выполнена.",
                Details = result.ErrorMessage
            },
            EnumerationOutcome.Failed => new DiagnosticsCheckItem
            {
                Title = title,
                Severity = DiagnosticsSeverity.Warning,
                Message = "Не удалось получить список служб Windows — состояние неизвестно.",
                Details = result.ErrorMessage
            },
            EnumerationOutcome.Partial => new DiagnosticsCheckItem
            {
                Title = title,
                Severity = DiagnosticsSeverity.Warning,
                Message = $"Проверка выполнена частично: не удалось прочитать часть служб ({result.UnreadableCount}).",
                Details = $"{noneMessage} Среди недоступных служб возможны непроверенные записи."
            },
            _ => new DiagnosticsCheckItem
            {
                Title = title,
                Severity = DiagnosticsSeverity.Success,
                Message = noneMessage
            }
        };

    internal static DiagnosticsCheckItem EvaluateKillerServices(ServiceEnumerationResult services)
    {
        var found = services.Services
            .Where(service => ContainsIgnoreCase(service.ServiceName, "Killer") || ContainsIgnoreCase(service.DisplayName, "Killer"))
            .Select(service => service.DisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (found.Length > 0)
        {
            return new DiagnosticsCheckItem
            {
                Title = "Killer",
                Severity = DiagnosticsSeverity.Error,
                Message = $"Найдены службы Killer: {string.Join(", ", found)}."
            };
        }

        return BuildIncompleteServiceCheck("Killer", services, "Конфликтующих служб Killer не найдено.");
    }

    internal static DiagnosticsCheckItem EvaluateIntelConnectivity(ServiceEnumerationResult services)
    {
        var found = services.Services
            .Where(service =>
                ContainsIgnoreCase(service.ServiceName, "Intel") &&
                ContainsIgnoreCase(service.DisplayName, "Connectivity") &&
                ContainsIgnoreCase(service.DisplayName, "Network"))
            .Select(service => service.DisplayName)
            .FirstOrDefault();

        if (found is not null)
        {
            return new DiagnosticsCheckItem
            {
                Title = "Intel Connectivity",
                Severity = DiagnosticsSeverity.Error,
                Message = $"Найдена служба {found}. Она может конфликтовать с zapret."
            };
        }

        return BuildIncompleteServiceCheck("Intel Connectivity", services, "Конфликтующих служб Intel Connectivity не найдено.");
    }

    internal static DiagnosticsCheckItem EvaluateCheckPoint(ServiceEnumerationResult services)
    {
        var found = services.Services
            .Where(service => ContainsIgnoreCase(service.ServiceName, "TracSrvWrapper") || ContainsIgnoreCase(service.ServiceName, "EPWD"))
            .Select(service => service.ServiceName)
            .ToArray();

        if (found.Length > 0)
        {
            return new DiagnosticsCheckItem
            {
                Title = "Check Point",
                Severity = DiagnosticsSeverity.Error,
                Message = $"Найдены службы Check Point: {string.Join(", ", found)}."
            };
        }

        return BuildIncompleteServiceCheck("Check Point", services, "Службы Check Point не найдены.");
    }

    internal static DiagnosticsCheckItem EvaluateSmartByte(ServiceEnumerationResult services)
    {
        var found = services.Services
            .Where(service => ContainsIgnoreCase(service.ServiceName, "SmartByte") || ContainsIgnoreCase(service.DisplayName, "SmartByte"))
            .Select(service => service.DisplayName)
            .ToArray();

        if (found.Length > 0)
        {
            return new DiagnosticsCheckItem
            {
                Title = "SmartByte",
                Severity = DiagnosticsSeverity.Error,
                Message = $"Найдены службы SmartByte: {string.Join(", ", found)}."
            };
        }

        return BuildIncompleteServiceCheck("SmartByte", services, "SmartByte не обнаружен.");
    }

    private static DiagnosticsCheckItem CheckWinDivertDriverFile(ZapretInstallation installation)
    {
        try
        {
            var (present, reason) = InspectInstallationWinDivertFiles(installation.BinPath);
            return new DiagnosticsCheckItem
            {
                Title = "WinDivert драйвер",
                Severity = present ? DiagnosticsSeverity.Success : DiagnosticsSeverity.Error,
                Message = present
                    ? "Обязательные файлы драйвера WinDivert найдены."
                    : reason ?? "Обязательные файлы WinDivert не найдены в папке bin."
            };
        }
        catch (Exception ex)
        {
            return new DiagnosticsCheckItem
            {
                Title = "WinDivert драйвер",
                Severity = DiagnosticsSeverity.Warning,
                Message = "Не удалось проверить файлы драйвера WinDivert в папке bin.",
                Details = ex.Message
            };
        }
    }

    internal static (bool Present, string? Reason) InspectInstallationWinDivertFiles(string? binPath)
    {
        if (string.IsNullOrWhiteSpace(binPath) || !Directory.Exists(binPath))
        {
            return (false, "Папка bin текущей сборки Zapret не найдена.");
        }

        var dllPath = Path.Combine(binPath, "WinDivert.dll");
        if (!HasValidPeFile(dllPath))
        {
            return (false, File.Exists(dllPath)
                ? "Файл WinDivert.dll в папке bin пуст или повреждён."
                : "Файл WinDivert.dll не найден в папке bin.");
        }

        var sys64 = Path.Combine(binPath, "WinDivert64.sys");
        var sys32 = Path.Combine(binPath, "WinDivert32.sys");
        var hasSys64 = HasValidPeFile(sys64);
        var hasSys32 = HasValidPeFile(sys32);
        if (!hasSys64 && !hasSys32)
        {
            var existsBroken = File.Exists(sys64) || File.Exists(sys32);
            return (false, existsBroken
                ? "Файл драйвера WinDivert (.sys) в папке bin пуст или повреждён."
                : "Файл WinDivert64.sys не найден в папке bin.");
        }

        return (true, null);
    }

    private static bool HasValidPeFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);
            if (info.Length < 64) return false;
            Span<byte> header = stackalloc byte[2];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return stream.Read(header) == 2 && header[0] == (byte)'M' && header[1] == (byte)'Z';
        }
        catch
        {
            return false;
        }
    }

    private static DiagnosticsCheckItem CheckVpnServices(ServiceEnumerationResult services)
    {
        var adapters = EnumerateVpnAdapters();
        return EvaluateVpn(adapters, services);
    }

    internal static DiagnosticsCheckItem EvaluateVpn(
        NetworkAdapterEnumerationResult adapters,
        ServiceEnumerationResult services)
    {
        var serviceMatches = services.Services
            .Where(service => MatchesVpnSignature(service.ServiceName) || MatchesVpnSignature(service.DisplayName))
            .Select(service => $"служба {service.DisplayName}")
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var componentMatches = serviceMatches
            .Concat(adapters.AllVpnAdapterMatches)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (adapters.ActiveVpnMatches.Length > 0)
        {
            return new DiagnosticsCheckItem
            {
                Title = "VPN",
                Severity = DiagnosticsSeverity.Warning,
                Message = "Обнаружен активный VPN.",
                Details = $"Обнаружен активный VPN: {string.Join(", ", adapters.ActiveVpnMatches)}. На время проверки и работы zapret лучше отключить VPN."
            };
        }

        var issues = new List<string>();
        if (adapters.Outcome == EnumerationOutcome.Failed)
        {
            issues.Add($"не удалось перечислить сетевые адаптеры ({adapters.ErrorMessage ?? "ошибка API"})");
        }
        else if (adapters.Outcome == EnumerationOutcome.Partial)
        {
            issues.Add("часть сетевых адаптеров не удалось проверить полностью");
        }

        if (services.Outcome == EnumerationOutcome.AccessDenied)
        {
            issues.Add("нет доступа к списку служб Windows");
        }
        else if (services.Outcome == EnumerationOutcome.Failed)
        {
            issues.Add($"не удалось перечислить службы Windows ({services.ErrorMessage ?? "ошибка SCM"})");
        }
        else if (services.Outcome == EnumerationOutcome.Partial)
        {
            issues.Add($"не удалось прочитать часть служб Windows ({services.UnreadableCount})");
        }

        if (issues.Count > 0)
        {
            var extra = componentMatches.Length > 0
                ? $" Обнаруженные компоненты: {string.Join(", ", componentMatches)}."
                : string.Empty;
            return new DiagnosticsCheckItem
            {
                Title = "VPN",
                Severity = DiagnosticsSeverity.Warning,
                Message = "Проверка VPN выполнена не полностью — состояние не подтверждено.",
                Details = $"Причина: {string.Join("; ", issues)}.{extra}"
            };
        }

        return new DiagnosticsCheckItem
        {
            Title = "VPN",
            Severity = DiagnosticsSeverity.Success,
            Message = "Активный VPN не обнаружен.",
            Details = componentMatches.Length > 0
                ? $"Активный VPN не обнаружен. В системе есть установленные VPN-компоненты: {string.Join(", ", componentMatches)}."
                : null
        };
    }

    private static NetworkAdapterEnumerationResult EnumerateVpnAdapters()
    {
        try
        {
            var all = NetworkInterface.GetAllNetworkInterfaces();
            var activeMatches = new List<string>();
            var allMatches = new List<string>();
            var partial = false;

            foreach (var adapter in all)
            {
                if (!IsVpnLikeAdapter(adapter)) continue;
                var label = $"адаптер {adapter.Name}";
                allMatches.Add(label);

                if (adapter.OperationalStatus == OperationalStatus.Up)
                {
                    var addressing = TryCheckActiveVpnAddressing(adapter, out var failed);
                    if (failed) partial = true;
                    if (addressing) activeMatches.Add(label);
                }
            }

            return new NetworkAdapterEnumerationResult(
                partial ? EnumerationOutcome.Partial : EnumerationOutcome.Success,
                activeMatches.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                allMatches.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }
        catch (Exception ex)
        {
            return new NetworkAdapterEnumerationResult(EnumerationOutcome.Failed, [], [], ex.Message);
        }
    }

    private static bool TryCheckActiveVpnAddressing(NetworkInterface adapter, out bool failed)
    {
        failed = false;
        try
        {
            var properties = adapter.GetIPProperties();
            var hasUsableAddress = properties.UnicastAddresses.Any(address =>
            {
                var ip = address.Address;
                if (IPAddress.IsLoopback(ip))
                {
                    return false;
                }

                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    var bytes = ip.GetAddressBytes();
                    return !(bytes[0] == 169 && bytes[1] == 254);
                }

                if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    return !ip.IsIPv6LinkLocal;
                }

                return false;
            });

            if (!hasUsableAddress)
            {
                return false;
            }

            var hasGateway = properties.GatewayAddresses.Any(gateway =>
                gateway.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 &&
                !gateway.Address.Equals(IPAddress.Any) &&
                !gateway.Address.Equals(IPAddress.IPv6Any) &&
                !gateway.Address.Equals(IPAddress.None) &&
                !gateway.Address.Equals(IPAddress.IPv6None));

            var hasDns = properties.DnsAddresses.Any(address =>
                address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 &&
                !IPAddress.IsLoopback(address));

            return hasGateway || hasDns;
        }
        catch
        {
            failed = true;
            return false;
        }
    }

    private static bool IsVpnLikeAdapter(NetworkInterface adapter)
    {
        return adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
               MatchesVpnSignature(adapter.Name) ||
               MatchesVpnSignature(adapter.Description);
    }

    private static bool MatchesVpnSignature(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return VpnMarkers.Any(marker => ContainsIgnoreCase(value, marker));
    }

    private static DiagnosticsCheckItem CheckSecureDns()
    {
        try
        {
            var windowsEnabled = IsWindowsSecureDnsConfigured();
            var browserStatuses = GetBrowserSecureDnsStatuses();
            var confirmedBrowsers = browserStatuses
                .Where(status => status.IsConfirmed)
                .Select(status => status.BrowserName)
                .ToArray();
            var automaticBrowsers = browserStatuses
                .Where(status => !status.IsConfirmed)
                .Select(status => status.BrowserName)
                .ToArray();

            var details = BuildSecureDnsDetails(windowsEnabled, confirmedBrowsers, automaticBrowsers);

            if (windowsEnabled && confirmedBrowsers.Length > 0)
            {
                return new DiagnosticsCheckItem
                {
                    Title = "Secure DNS",
                    Severity = DiagnosticsSeverity.Success,
                    Message = $"Обнаружен Secure DNS в Windows и браузере: {string.Join(", ", confirmedBrowsers)}.",
                    Details = details
                };
            }

            if (windowsEnabled)
            {
                return new DiagnosticsCheckItem
                {
                    Title = "Secure DNS",
                    Severity = DiagnosticsSeverity.Success,
                    Message = "Обнаружен Secure DNS в Windows (DoH).",
                    Details = details
                };
            }

            if (confirmedBrowsers.Length > 0)
            {
                return new DiagnosticsCheckItem
                {
                    Title = "Secure DNS",
                    Severity = DiagnosticsSeverity.Success,
                    Message = $"Обнаружен Secure DNS в браузере: {string.Join(", ", confirmedBrowsers)}.",
                    Details = details
                };
            }

            if (automaticBrowsers.Length > 0)
            {
                return new DiagnosticsCheckItem
                {
                    Title = "Secure DNS",
                    Severity = DiagnosticsSeverity.Warning,
                    Message = $"В браузере включён Secure DNS в авто-режиме: {string.Join(", ", automaticBrowsers)}.",
                    Details = details
                };
            }

            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters");
            return new DiagnosticsCheckItem
            {
                Title = "Secure DNS",
                Severity = HasEncryptedDnsFlag(root) ? DiagnosticsSeverity.Success : DiagnosticsSeverity.Warning,
                Message = "Secure DNS не обнаружен. Flowseal рекомендует настроить его в браузере или Windows."
            };
        }
        catch (Exception ex)
        {
            return new DiagnosticsCheckItem
            {
                Title = "Secure DNS",
                Severity = DiagnosticsSeverity.Warning,
                Message = $"Не удалось проверить secure DNS: {ex.Message}"
            };
        }
    }

    private static string? BuildSecureDnsDetails(bool windowsEnabled, IReadOnlyList<string> confirmedBrowsers, IReadOnlyList<string> automaticBrowsers)
    {
        var parts = new List<string>();

        if (windowsEnabled)
        {
            parts.Add("Windows DoH обнаружен.");
        }

        if (confirmedBrowsers.Count > 0)
        {
            parts.Add($"Браузерный Secure DNS обнаружен: {string.Join(", ", confirmedBrowsers)}.");
        }

        if (automaticBrowsers.Count > 0)
        {
            parts.Add($"Авто-режим Secure DNS включён: {string.Join(", ", automaticBrowsers)}.");
        }

        if (!windowsEnabled && (confirmedBrowsers.Count > 0 || automaticBrowsers.Count > 0))
        {
            parts.Add("Это влияет на браузер, но проверка конфигов и системные приложения используют системный DNS.");
        }

        return parts.Count > 0 ? string.Join(" ", parts) : null;
    }

    private static DiagnosticsCheckItem CheckHostsFile()
    {
        try
        {
            var hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
            if (!File.Exists(hostsPath))
            {
                return new DiagnosticsCheckItem
                {
                    Title = "hosts",
                    Severity = DiagnosticsSeverity.Success,
                    Message = "Конфликтующих записей в hosts не обнаружено."
                };
            }

            var content = File.ReadAllText(hostsPath);
            var hasYoutubeEntries = content.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                                    content.Contains("yotou.be", StringComparison.OrdinalIgnoreCase);

            return new DiagnosticsCheckItem
            {
                Title = "hosts",
                Severity = hasYoutubeEntries ? DiagnosticsSeverity.Warning : DiagnosticsSeverity.Success,
                Message = hasYoutubeEntries
                    ? "В hosts найдены записи для youtube.com или yotou.be."
                    : "Конфликтующих записей в hosts не обнаружено."
            };
        }
        catch (Exception ex)
        {
            return new DiagnosticsCheckItem
            {
                Title = "hosts",
                Severity = DiagnosticsSeverity.Warning,
                Message = $"Не удалось проверить hosts: {ex.Message}"
            };
        }
    }

    private static bool IsAnyWinwsRunning()
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ZapretEngine.FirstGenerationExecutable))
            .Concat(Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ZapretEngine.SecondGenerationExecutable)))
            .ToArray();
        var running = processes.Length > 0;
        foreach (var process in processes)
        {
            process.Dispose();
        }
        return running;
    }

    private static (DiagnosticsCheckItem Item, bool HasStaleWinDivert) CheckStaleWinDivert(ZapretInstallation? installation)
    {
        var winwsRunning = false;
        string? processError = null;
        try
        {
            winwsRunning = IsAnyWinwsRunning();
        }
        catch (Exception ex)
        {
            processError = ex.Message;
        }

        var snapshot = InspectWinDivert(installation, winwsRunning, processError);
        return EvaluateWinDivert(snapshot);
    }

    private static WinDivertDiagnosticInput InspectWinDivert(
        ZapretInstallation? installation,
        bool winwsRunning,
        string? processError)
    {
        var (filesPresent, filesReason) = installation is null
            ? (true, null)
            : InspectInstallationWinDivertFiles(installation.BinPath);

        var serviceQuery = QueryService("WinDivert");
        string? imagePath = null;
        int? startValue = null;
        int? typeValue = serviceQuery.ServiceType;
        bool? driverFileExists = null;

        if (serviceQuery.State is not (WindowsServiceQueryState.NotFound or WindowsServiceQueryState.AccessDenied or WindowsServiceQueryState.UnknownError))
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WinDivert");
                if (key is not null)
                {
                    imagePath = key.GetValue("ImagePath") as string;
                    if (key.GetValue("Start") is int startInt) startValue = startInt;
                    if (typeValue is null && key.GetValue("Type") is int typeInt) typeValue = typeInt;
                }
            }
            catch
            {
                // Leave imagePath null so EvaluateWinDivert treats ownership as indeterminate Warning.
            }

            if (TryNormalizeWinDivertPath(imagePath, out var canonical))
            {
                driverFileExists = File.Exists(canonical);
            }
        }

        return new WinDivertDiagnosticInput(
            HasInstallation: installation is not null,
            InstallationBinPath: installation?.BinPath,
            RequiredInstallationFilesPresent: filesPresent,
            MissingOrCorruptFileReason: filesReason,
            WinwsRunning: winwsRunning,
            ProcessQueryError: processError,
            ServiceQuery: serviceQuery,
            RegisteredImagePath: imagePath,
            ServiceStartValue: startValue,
            ServiceTypeValue: typeValue,
            RegisteredDriverFileExists: driverFileExists);
    }

    // Legacy compatibility wrapper preserved for existing RC.3 tests.
    internal static (DiagnosticsCheckItem Item, bool HasStaleWinDivert) EvaluateStaleWinDivert(
        bool winwsRunning,
        string? processError,
        WindowsServiceQueryResult windivertQuery,
        bool removable)
    {
        var input = new WinDivertDiagnosticInput(
            HasInstallation: false,
            InstallationBinPath: null,
            RequiredInstallationFilesPresent: true,
            MissingOrCorruptFileReason: null,
            WinwsRunning: winwsRunning,
            ProcessQueryError: processError,
            ServiceQuery: windivertQuery,
            RegisteredImagePath: null,
            ServiceStartValue: null,
            ServiceTypeValue: 1,
            RegisteredDriverFileExists: null);
        return EvaluateWinDivert(input);
    }

    internal static (DiagnosticsCheckItem Item, bool HasStaleWinDivert) EvaluateWinDivert(WinDivertDiagnosticInput input)
    {
        if (input.ProcessQueryError is not null ||
            input.ServiceQuery.State is WindowsServiceQueryState.AccessDenied or WindowsServiceQueryState.UnknownError)
        {
            return (new DiagnosticsCheckItem
            {
                Title = "WinDivert",
                Severity = DiagnosticsSeverity.Warning,
                Message = input.ServiceQuery.State == WindowsServiceQueryState.AccessDenied
                    ? "Недостаточно прав для проверки состояния драйвера WinDivert."
                    : "Не удалось достоверно проверить состояние драйвера WinDivert.",
                Details = input.ProcessQueryError ?? input.ServiceQuery.ErrorMessage
            }, false);
        }

        if (input.HasInstallation && !input.RequiredInstallationFilesPresent)
        {
            return (new DiagnosticsCheckItem
            {
                Title = "WinDivert",
                Severity = DiagnosticsSeverity.Error,
                Message = input.MissingOrCorruptFileReason ?? "Отсутствуют или повреждены обязательные файлы драйвера WinDivert в текущей сборке Zapret."
            }, false);
        }

        if (input.ServiceQuery.State == WindowsServiceQueryState.NotFound)
        {
            return (new DiagnosticsCheckItem
            {
                Title = "WinDivert",
                Severity = DiagnosticsSeverity.Success,
                Message = input.HasInstallation
                    ? "Драйвер WinDivert не зарегистрирован в SCM; обязательные файлы текущей сборки присутствуют. Признаков конфликта не обнаружено."
                    : "Драйвер WinDivert не зарегистрирован в системе. Признаков конфликта не обнаружено."
            }, false);
        }

        var hasValidPath = TryNormalizeWinDivertPath(input.RegisteredImagePath, out var canonicalDriverPath);
        if (!hasValidPath)
        {
            return (new DiagnosticsCheckItem
            {
                Title = "WinDivert",
                Severity = DiagnosticsSeverity.Warning,
                Message = "Драйвер WinDivert зарегистрирован в системе, но его путь и принадлежность не определены.",
                Details = string.IsNullOrWhiteSpace(input.RegisteredImagePath)
                    ? "Параметр ImagePath службы WinDivert отсутствует или недоступен."
                    : $"Не удалось разобрать ImagePath: {input.RegisteredImagePath}"
            }, false);
        }

        var belongsToCurrent = input.HasInstallation &&
                               !string.IsNullOrWhiteSpace(input.InstallationBinPath) &&
                               IsDriverPathInInstallationBin(canonicalDriverPath, input.InstallationBinPath);

        // Windows SCM reports 0 (NO_ERROR), 1062 (ERROR_SERVICE_NOT_ACTIVE), or 1077 (ERROR_SERVICE_NEVER_STARTED) for healthy stopped services.
        var confirmedLoadFailure = input.ServiceQuery.State == WindowsServiceQueryState.Stopped &&
                                   input.ServiceQuery.Win32ExitCode is int exitCode &&
                                   exitCode != 0 && exitCode != 1062 && exitCode != 1077;

        if (confirmedLoadFailure)
        {
            var code = input.ServiceQuery.Win32ExitCode!.Value;
            return (new DiagnosticsCheckItem
            {
                Title = "WinDivert",
                Severity = belongsToCurrent ? DiagnosticsSeverity.Error : DiagnosticsSeverity.Warning,
                Message = belongsToCurrent
                    ? $"Не удалось загрузить или запустить драйвер WinDivert текущей сборки (код ошибки Windows: {code})."
                    : $"Зарегистрированный драйвер WinDivert из другой папки завершился с кодом ошибки Windows {code}.",
                Details = $"Зарегистрированный ImagePath: {canonicalDriverPath}"
            }, false);
        }

        if (belongsToCurrent)
        {
            if (input.RegisteredDriverFileExists == false)
            {
                return (new DiagnosticsCheckItem
                {
                    Title = "WinDivert",
                    Severity = DiagnosticsSeverity.Error,
                    Message = "Зарегистрированный файл драйвера WinDivert текущей сборки отсутствует на диске.",
                    Details = $"Ожидаемый путь: {canonicalDriverPath}"
                }, false);
            }

            if (input.ServiceQuery.State == WindowsServiceQueryState.Running)
            {
                // WinDivert commonly remains loaded in kernel memory after winws/winws2 exits (including with StartMode=Disabled).
                // When ImagePath matches the current Zapret installation and no error/conflict signals exist, this is healthy.
                return (new DiagnosticsCheckItem
                {
                    Title = "WinDivert",
                    Severity = DiagnosticsSeverity.Success,
                    Message = "Драйвер WinDivert загружен из текущей сборки Zapret. Признаков конфликта не обнаружено."
                }, false);
            }

            if (input.ServiceQuery.State == WindowsServiceQueryState.Stopped)
            {
                return (new DiagnosticsCheckItem
                {
                    Title = "WinDivert",
                    Severity = DiagnosticsSeverity.Success,
                    Message = "Драйвер WinDivert текущей сборки Zapret остановлен. Признаков конфликта не обнаружено."
                }, false);
            }

            return (new DiagnosticsCheckItem
            {
                Title = "WinDivert",
                Severity = DiagnosticsSeverity.Warning,
                Message = $"Драйвер WinDivert текущей сборки находится в переходном состоянии ({FormatServiceState(input.ServiceQuery)}).",
                Details = $"Зарегистрированный ImagePath: {canonicalDriverPath}"
            }, false);
        }

        // Driver does NOT belong to the currently selected installation.
        // Only offer safe removal if it is a stopped, orphaned Zapret driver whose .sys file no longer exists on disk.
        var isSafeOrphanedZapretDriver =
            input.ServiceQuery.State == WindowsServiceQueryState.Stopped &&
            !input.WinwsRunning &&
            input.RegisteredDriverFileExists == false &&
            IsWinDivertSysFileName(canonicalDriverPath) &&
            LooksLikeZapretDriverPath(canonicalDriverPath);

        if (isSafeOrphanedZapretDriver)
        {
            return (new DiagnosticsCheckItem
            {
                Title = "WinDivert",
                Severity = DiagnosticsSeverity.Warning,
                Message = "Обнаружена остаточная регистрация остановленного драйвера WinDivert от удалённой сборки Zapret.",
                Details = $"Файл по зарегистрированному пути отсутствует: {canonicalDriverPath}."
            }, true);
        }

        if (!input.HasInstallation)
        {
            return (new DiagnosticsCheckItem
            {
                Title = "WinDivert",
                Severity = DiagnosticsSeverity.Warning,
                Message = "Обнаружен зарегистрированный драйвер WinDivert, но сборка Zapret не выбрана — принадлежность не определена.",
                Details = $"Зарегистрированный ImagePath: {canonicalDriverPath}."
            }, false);
        }

        return (new DiagnosticsCheckItem
        {
            Title = "WinDivert",
            Severity = DiagnosticsSeverity.Warning,
            Message = input.ServiceQuery.State == WindowsServiceQueryState.Running
                ? "Обнаружен загруженный драйвер WinDivert, зарегистрированный из другой папки или сборки."
                : "Обнаружен драйвер WinDivert, зарегистрированный из другой папки или сборки.",
            Details = $"Зарегистрированный ImagePath: {canonicalDriverPath}. Отличие пути указывает на другую папку регистрации и само по себе не доказывает несовместимость драйвера; проверьте, не использует ли его другая сборка или программа."
        }, false);
    }

    internal static bool TryNormalizeWinDivertPath(string? rawImagePath, out string canonicalFullPath)
    {
        canonicalFullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawImagePath)) return false;

        var candidate = rawImagePath.Trim().Trim('"').Trim();
        if (candidate.Length == 0) return false;

        if (candidate.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            candidate = candidate[4..];
        }
        else if (candidate.StartsWith(@"\GLOBAL??\", StringComparison.OrdinalIgnoreCase))
        {
            candidate = candidate[10..];
        }
        else if (candidate.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            candidate = Path.Combine(windowsDir, candidate[12..]);
        }
        else if (candidate.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase))
        {
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            candidate = Path.Combine(windowsDir, candidate);
        }

        if (!Path.IsPathFullyQualified(candidate))
        {
            return false;
        }

        try
        {
            canonicalFullPath = Path.GetFullPath(candidate);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsWinDivertSysFileName(string canonicalDriverPath)
    {
        var file = Path.GetFileName(canonicalDriverPath);
        return file.Equals("WinDivert64.sys", StringComparison.OrdinalIgnoreCase) ||
               file.Equals("WinDivert32.sys", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsDriverPathInInstallationBin(string canonicalDriverPath, string installationBinPath)
    {
        if (!IsWinDivertSysFileName(canonicalDriverPath) || string.IsNullOrWhiteSpace(installationBinPath))
        {
            return false;
        }

        try
        {
            var driverDir = Path.GetDirectoryName(Path.GetFullPath(canonicalDriverPath));
            if (string.IsNullOrWhiteSpace(driverDir)) return false;

            var normalizedDriverDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(driverDir));
            var normalizedBinDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installationBinPath));
            return string.Equals(normalizedDriverDir, normalizedBinDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool LooksLikeZapretDriverPath(string canonicalDriverPath)
    {
        var dir = Path.GetDirectoryName(canonicalDriverPath);
        if (string.IsNullOrWhiteSpace(dir)) return false;
        var parentName = Path.GetFileName(dir);
        if (!string.Equals(parentName, "bin", StringComparison.OrdinalIgnoreCase)) return false;
        var grandParent = Directory.GetParent(dir)?.FullName ?? dir;
        return grandParent.Contains("zapret", StringComparison.OrdinalIgnoreCase);
    }

    private static (DiagnosticsCheckItem Item, IReadOnlyList<string> Services) CheckConflictingServices()
    {
        var queries = ConflictingBypassServices.Select(name => (name, QueryService(name))).ToArray();
        return EvaluateConflictingServices(queries);
    }

    internal static (DiagnosticsCheckItem Item, IReadOnlyList<string> Services) EvaluateConflictingServices(
        IReadOnlyList<(string ServiceName, WindowsServiceQueryResult Query)> queries)
    {
        var found = new List<string>();
        var indeterminate = new List<string>();

        foreach (var (name, query) in queries)
        {
            switch (query.State)
            {
                case WindowsServiceQueryState.NotFound:
                    break;
                case WindowsServiceQueryState.AccessDenied:
                case WindowsServiceQueryState.UnknownError:
                    indeterminate.Add(name);
                    break;
                default:
                    found.Add(name);
                    break;
            }
        }

        if (found.Count > 0)
        {
            return (new DiagnosticsCheckItem
            {
                Title = "Конфликтующие bypass-службы",
                Severity = DiagnosticsSeverity.Error,
                Message = $"Найдены конфликтующие службы: {string.Join(", ", found)}.",
                Details = indeterminate.Count > 0
                    ? $"Не удалось проверить службы: {string.Join(", ", indeterminate)}."
                    : null
            }, found);
        }

        if (indeterminate.Count > 0)
        {
            return (new DiagnosticsCheckItem
            {
                Title = "Конфликтующие bypass-службы",
                Severity = DiagnosticsSeverity.Warning,
                Message = $"Не удалось достоверно проверить службы: {string.Join(", ", indeterminate)}.",
                Details = "Недостаточно прав или ошибка SCM; отсутствие конфликта не подтверждено."
            }, []);
        }

        return (new DiagnosticsCheckItem
        {
            Title = "Конфликтующие bypass-службы",
            Severity = DiagnosticsSeverity.Success,
            Message = "Конфликтующих bypass-служб не найдено."
        }, []);
    }

    private static bool HasEncryptedDnsFlag(RegistryKey? key)
    {
        if (key is null)
        {
            return false;
        }

        if (Convert.ToInt32(key.GetValue("DohFlags") ?? 0) > 0)
        {
            return true;
        }

        foreach (var childName in key.GetSubKeyNames())
        {
            using var child = key.OpenSubKey(childName);
            if (HasEncryptedDnsFlag(child))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWindowsSecureDnsConfigured()
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters");
            if (HasEncryptedDnsFlag(root) || HasModernDohMarkers(root))
            {
                return true;
            }
        }
        catch
        {
            // ignored
        }

        try
        {
            var output = RunCommandCaptureAsync(
                    "powershell.exe",
                    "-NoProfile -Command \"Get-DnsClientDohServerAddress -ErrorAction SilentlyContinue | Where-Object { $_.DohTemplate -or $_.DohTemplateTemplate -or $_.AutoUpgrade -or $_.AllowFallbackToUdp } | ForEach-Object { $_.ServerAddress }\"",
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            return output
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Any(line => !string.IsNullOrWhiteSpace(line));
        }
        catch
        {
            return false;
        }
    }

    private static bool HasModernDohMarkers(RegistryKey? key)
    {
        if (key is null)
        {
            return false;
        }

        if (key.GetValueNames().Any(name =>
                string.Equals(name, "DohTemplate", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "DohFlags", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "AutoUpgrade", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "AllowFallbackToUdp", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        foreach (var childName in key.GetSubKeyNames())
        {
            if (string.Equals(childName, "DohProfileSettings", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(childName, "DohInterfaceSettings", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(childName, "Doh", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(childName, "Doh6", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            using var child = key.OpenSubKey(childName);
            if (HasModernDohMarkers(child))
            {
                return true;
            }
        }

        return false;
    }

    private static BrowserSecureDnsStatus[] GetBrowserSecureDnsStatuses()
    {
        var results = new List<BrowserSecureDnsStatus>();

        foreach (var candidate in BrowserSecureDnsCandidates)
        {
            var status = TryReadBrowserSecureDnsStatus(candidate.BrowserName, candidate.LocalStatePath);
            if (status is not null)
            {
                results.Add(status);
            }
        }

        return [.. results];
    }

    private static BrowserSecureDnsStatus? TryReadBrowserSecureDnsStatus(string browserName, string localStatePath)
    {
        try
        {
            if (!File.Exists(localStatePath))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(localStatePath));
            if (!document.RootElement.TryGetProperty("dns_over_https", out var dnsNode) ||
                dnsNode.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var mode = TryGetJsonString(dnsNode, "mode");
            if (string.IsNullOrWhiteSpace(mode) || string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var templates = TryGetJsonString(dnsNode, "templates");
            var isConfirmed =
                string.Equals(mode, "secure", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(templates) && !string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase));

            return new BrowserSecureDnsStatus(browserName, mode, isConfirmed);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetJsonString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return property.GetString();
    }

    private sealed record BrowserSecureDnsStatus(string BrowserName, string Mode, bool IsConfirmed);

    private static bool ServiceExists(string serviceName)
    {
        var result = QueryService(serviceName);
        return result.State is not (WindowsServiceQueryState.NotFound or WindowsServiceQueryState.AccessDenied or WindowsServiceQueryState.UnknownError);
    }

    internal static WindowsServiceQueryResult QueryService(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return new WindowsServiceQueryResult(WindowsServiceQueryState.NotFound);
        }

        try
        {
            using var controller = new ServiceController(serviceName);
            var status = controller.Status;
            string? displayName = null;
            try { displayName = controller.DisplayName; } catch { }

            int? win32ExitCode = null;
            int? serviceSpecificExitCode = null;
            int? serviceType = null;
            try
            {
                if (QueryServiceStatus(controller.ServiceHandle.DangerousGetHandle(), out var nativeStatus))
                {
                    win32ExitCode = unchecked((int)nativeStatus.dwWin32ExitCode);
                    serviceSpecificExitCode = unchecked((int)nativeStatus.dwServiceSpecificExitCode);
                    serviceType = unchecked((int)nativeStatus.dwServiceType);
                }
            }
            catch
            {
                // Non-fatal: fall back to status without extended Win32 exit codes.
            }

            var mapped = status switch
            {
                ServiceControllerStatus.Running => WindowsServiceQueryState.Running,
                ServiceControllerStatus.Stopped => WindowsServiceQueryState.Stopped,
                ServiceControllerStatus.StartPending => WindowsServiceQueryState.StartPending,
                ServiceControllerStatus.StopPending => WindowsServiceQueryState.StopPending,
                ServiceControllerStatus.Paused => WindowsServiceQueryState.Paused,
                ServiceControllerStatus.PausePending => WindowsServiceQueryState.PausePending,
                ServiceControllerStatus.ContinuePending => WindowsServiceQueryState.ContinuePending,
                _ => WindowsServiceQueryState.UnknownError
            };

            return new WindowsServiceQueryResult(mapped, displayName, null, win32ExitCode, serviceSpecificExitCode, serviceType);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception win32)
        {
            return MapWin32ServiceError(win32);
        }
        catch (Win32Exception win32)
        {
            return MapWin32ServiceError(win32);
        }
        catch (InvalidOperationException ex)
        {
            return new WindowsServiceQueryResult(WindowsServiceQueryState.NotFound, ErrorMessage: ex.Message);
        }
        catch (Exception ex)
        {
            return new WindowsServiceQueryResult(WindowsServiceQueryState.UnknownError, ErrorMessage: ex.Message);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeServiceStatus
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, out NativeServiceStatus lpServiceStatus);

    private static WindowsServiceQueryResult MapWin32ServiceError(Win32Exception ex) => ex.NativeErrorCode switch
    {
        1060 => new WindowsServiceQueryResult(WindowsServiceQueryState.NotFound, ErrorMessage: ex.Message),
        5 => new WindowsServiceQueryResult(WindowsServiceQueryState.AccessDenied, ErrorMessage: ex.Message),
        _ => new WindowsServiceQueryResult(WindowsServiceQueryState.UnknownError, ErrorMessage: $"Win32 {ex.NativeErrorCode}: {ex.Message}")
    };

    internal static ServiceEnumerationResult EnumerateServices()
    {
        try
        {
            var controllers = ServiceController.GetServices();
            var services = new List<ServiceEntry>(controllers.Length);
            var unreadable = 0;

            foreach (var controller in controllers)
            {
                using (controller)
                {
                    string name;
                    try
                    {
                        name = controller.ServiceName;
                    }
                    catch
                    {
                        unreadable++;
                        continue;
                    }

                    var display = name;
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(controller.DisplayName))
                        {
                            display = controller.DisplayName;
                        }
                    }
                    catch
                    {
                    }

                    services.Add(new ServiceEntry(name, display));
                }
            }

            return new ServiceEnumerationResult(
                unreadable > 0 ? EnumerationOutcome.Partial : EnumerationOutcome.Success,
                services,
                unreadable);
        }
        catch (Win32Exception win32) when (win32.NativeErrorCode == 5)
        {
            return new ServiceEnumerationResult(EnumerationOutcome.AccessDenied, [], ErrorMessage: win32.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new ServiceEnumerationResult(EnumerationOutcome.AccessDenied, [], ErrorMessage: ex.Message);
        }
        catch (Exception ex)
        {
            return new ServiceEnumerationResult(EnumerationOutcome.Failed, [], ErrorMessage: ex.Message);
        }
    }

    private static bool ContainsIgnoreCase(string value, string fragment)
        => value.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;

    private static async Task<string> RunCommandCaptureAsync(string fileName, string arguments, CancellationToken cancellationToken)
    {
        var (_, output) = await RunCommandCaptureWithExitCodeAsync(fileName, arguments, cancellationToken);
        return output;
    }

    private static async Task<(int ExitCode, string Output)> RunCommandCaptureWithExitCodeAsync(string fileName, string arguments, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = OemEncoding,
                StandardErrorEncoding = OemEncoding,
                CreateNoWindow = true
            }
        };

        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = (await outputTask).Trim();
        var error = (await errorTask).Trim();
        var combined = string.IsNullOrWhiteSpace(error) ? output : $"{output}{Environment.NewLine}{error}".Trim();
        return (process.ExitCode, combined);
    }

    private static async Task<bool> RunNetshMutationAsync(string arguments, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("netsh", arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = OemEncoding,
                StandardErrorEncoding = OemEncoding,
                CreateNoWindow = true
            }
        };

        process.Start();
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode == 0;
    }

    private static async Task<bool> RunScMutationAsync(string command, string serviceName, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("sc.exe", $"{command} \"{serviceName}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = OemEncoding,
                StandardErrorEncoding = OemEncoding,
                CreateNoWindow = true
            }
        };

        process.Start();
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode == 0;
    }
}
