using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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
    string? ErrorMessage = null);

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

        await RunCheckAsync("Проверяем Base Filtering Engine...", CheckBaseFilteringEngine);
        await RunCheckAsync("Проверяем системный прокси...", CheckProxy);
        await RunCheckAsync("Проверяем Adguard...", CheckAdguard);
        await RunCheckAsync("Проверяем Killer...", CheckKillerServices);
        await RunCheckAsync("Проверяем Intel Connectivity...", CheckIntelConnectivity);
        await RunCheckAsync("Проверяем Check Point...", CheckCheckPoint);
        await RunCheckAsync("Проверяем SmartByte...", CheckSmartByte);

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

        await RunCheckAsync("Проверяем VPN...", CheckVpnServices);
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
        if (!IsStoppedDriverOfInstallation(installation, "WinDivert")) return false;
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
        var output = await RunCommandCaptureAsync("netsh", "interface tcp show global", cancellationToken);
        var enabled = IsTcpTimestampsEnabled(output);

        return (new DiagnosticsCheckItem
        {
            Title = "TCP timestamps",
            Severity = enabled ? DiagnosticsSeverity.Success : DiagnosticsSeverity.Warning,
            Message = enabled
                ? "TCP timestamps включены."
                : "TCP timestamps выключены. Flowseal рекомендует включить их."
        }, !enabled);
    }

    private static bool IsTcpTimestampsEnabled(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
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
                return true;
            }

            if (ContainsAny(line, "disabled", "выключ", "отключ", "запрещ"))
            {
                return false;
            }
        }

        return false;
    }

    private static bool ContainsAny(string value, params string[] markers)
    {
        return markers.Any(marker => value.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private static DiagnosticsCheckItem CheckAdguard()
    {
        var found = Process.GetProcessesByName("AdguardSvc").Any();
        return new DiagnosticsCheckItem
        {
            Title = "Adguard",
            Severity = found ? DiagnosticsSeverity.Error : DiagnosticsSeverity.Success,
            Message = found
                ? "Обнаружен AdguardSvc.exe. Он может конфликтовать с Discord и zapret."
                : "Adguard не обнаружен."
        };
    }

    private static DiagnosticsCheckItem CheckKillerServices()
    {
        var found = GetServices()
            .Where(service => ContainsIgnoreCase(service.ServiceName, "Killer") || ContainsIgnoreCase(service.DisplayName, "Killer"))
            .Select(service => service.DisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new DiagnosticsCheckItem
        {
            Title = "Killer",
            Severity = found.Length > 0 ? DiagnosticsSeverity.Error : DiagnosticsSeverity.Success,
            Message = found.Length > 0
                ? $"Найдены службы Killer: {string.Join(", ", found)}."
                : "Конфликтующих служб Killer не найдено."
        };
    }

    private static DiagnosticsCheckItem CheckIntelConnectivity()
    {
        var found = GetServices()
            .Where(service =>
                ContainsIgnoreCase(service.ServiceName, "Intel") &&
                ContainsIgnoreCase(service.DisplayName, "Connectivity") &&
                ContainsIgnoreCase(service.DisplayName, "Network"))
            .Select(service => service.DisplayName)
            .FirstOrDefault();

        return new DiagnosticsCheckItem
        {
            Title = "Intel Connectivity",
            Severity = found is null ? DiagnosticsSeverity.Success : DiagnosticsSeverity.Error,
            Message = found is null
                ? "Конфликтующих служб Intel Connectivity не найдено."
                : $"Найдена служба {found}. Она может конфликтовать с zapret."
        };
    }

    private static DiagnosticsCheckItem CheckCheckPoint()
    {
        var found = GetServices()
            .Where(service => ContainsIgnoreCase(service.ServiceName, "TracSrvWrapper") || ContainsIgnoreCase(service.ServiceName, "EPWD"))
            .Select(service => service.ServiceName)
            .ToArray();

        return new DiagnosticsCheckItem
        {
            Title = "Check Point",
            Severity = found.Length > 0 ? DiagnosticsSeverity.Error : DiagnosticsSeverity.Success,
            Message = found.Length > 0
                ? $"Найдены службы Check Point: {string.Join(", ", found)}."
                : "Службы Check Point не найдены."
        };
    }

    private static DiagnosticsCheckItem CheckSmartByte()
    {
        var found = GetServices()
            .Where(service => ContainsIgnoreCase(service.ServiceName, "SmartByte") || ContainsIgnoreCase(service.DisplayName, "SmartByte"))
            .Select(service => service.DisplayName)
            .ToArray();

        return new DiagnosticsCheckItem
        {
            Title = "SmartByte",
            Severity = found.Length > 0 ? DiagnosticsSeverity.Error : DiagnosticsSeverity.Success,
            Message = found.Length > 0
                ? $"Найдены службы SmartByte: {string.Join(", ", found)}."
                : "SmartByte не обнаружен."
        };
    }

    private static DiagnosticsCheckItem CheckWinDivertDriverFile(ZapretInstallation installation)
    {
        var hasSys = Directory.Exists(installation.BinPath) &&
                     Directory.EnumerateFiles(installation.BinPath, "*.sys", SearchOption.TopDirectoryOnly).Any();

        return new DiagnosticsCheckItem
        {
            Title = "WinDivert драйвер",
            Severity = hasSys ? DiagnosticsSeverity.Success : DiagnosticsSeverity.Error,
            Message = hasSys
                ? "Файл драйвера WinDivert найден."
                : "Файл WinDivert64.sys не найден в папке bin."
        };
    }

    private static DiagnosticsCheckItem CheckVpnServices()
    {
        var activeAdapters = GetActiveVpnAdapterMatches();
        var componentMatches = GetVpnComponentMatches();

        return new DiagnosticsCheckItem
        {
            Title = "VPN",
            Severity = activeAdapters.Length > 0 ? DiagnosticsSeverity.Warning : DiagnosticsSeverity.Success,
            Message = activeAdapters.Length > 0
                ? "Обнаружен активный VPN."
                : "Активный VPN не обнаружен.",
            Details = activeAdapters.Length > 0
                ? $"Обнаружен активный VPN: {string.Join(", ", activeAdapters)}. На время проверки и работы zapret лучше отключить VPN."
                : componentMatches.Length > 0
                    ? $"Активный VPN не обнаружен. В системе есть установленные VPN-компоненты: {string.Join(", ", componentMatches)}."
                    : null
        };
    }

    private static string[] GetActiveVpnAdapterMatches()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter =>
                    adapter.OperationalStatus == OperationalStatus.Up &&
                    IsVpnLikeAdapter(adapter) &&
                    HasActiveVpnAddressing(adapter))
                .Select(adapter => $"адаптер {adapter.Name}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static string[] GetVpnComponentMatches()
    {
        try
        {
            var serviceMatches = GetServices()
                .Where(service => MatchesVpnSignature(service.ServiceName) || MatchesVpnSignature(service.DisplayName))
                .Select(service => $"служба {service.DisplayName}")
                .Distinct(StringComparer.OrdinalIgnoreCase);

            var adapterMatches = NetworkInterface.GetAllNetworkInterfaces()
                .Where(IsVpnLikeAdapter)
                .Select(adapter => $"адаптер {adapter.Name}")
                .Distinct(StringComparer.OrdinalIgnoreCase);

            return serviceMatches
                .Concat(adapterMatches)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static bool IsVpnLikeAdapter(NetworkInterface adapter)
    {
        return adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
               MatchesVpnSignature(adapter.Name) ||
               MatchesVpnSignature(adapter.Description);
    }

    private static bool HasActiveVpnAddressing(NetworkInterface adapter)
    {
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
            return false;
        }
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

    private static (DiagnosticsCheckItem Item, bool HasStaleWinDivert) CheckStaleWinDivert(ZapretInstallation? installation)
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ZapretEngine.FirstGenerationExecutable))
            .Concat(Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ZapretEngine.SecondGenerationExecutable)))
            .ToArray();
        var winwsRunning = processes.Length > 0;
        foreach (var process in processes)
        {
            process.Dispose();
        }
        var windivertQuery = QueryService("WinDivert");
        var stale = !winwsRunning &&
                    windivertQuery.State is WindowsServiceQueryState.Running or WindowsServiceQueryState.StopPending;

        var removable = !winwsRunning && IsStoppedDriverOfInstallation(installation, "WinDivert");
        return (new DiagnosticsCheckItem
        {
            Title = "WinDivert",
            Severity = stale ? DiagnosticsSeverity.Warning : DiagnosticsSeverity.Success,
            Message = stale
                ? "Служба WinDivert активна без процесса Zapret. Проверьте, использует ли её другое приложение."
                : removable ? "Остановленный драйвер относится к выбранной сборке Zapret." : "Конфликт WinDivert не обнаружен."
        }, removable);
    }

    private static bool IsStoppedDriverOfInstallation(ZapretInstallation? installation, string serviceName)
    {
        if (installation is null || QueryService(serviceName).State != WindowsServiceQueryState.Stopped) return false;
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
        if (key?.GetValue("ImagePath") is not string path) return false;
        path = path.Trim().Trim('"');
        if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path[4..];
        if (!Path.IsPathFullyQualified(path)) return false;
        var file = Path.GetFileName(path);
        return (file.Equals("WinDivert64.sys", StringComparison.OrdinalIgnoreCase) || file.Equals("WinDivert32.sys", StringComparison.OrdinalIgnoreCase)) &&
            string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), installation.BinPath, StringComparison.OrdinalIgnoreCase);
    }

    private static (DiagnosticsCheckItem Item, IReadOnlyList<string> Services) CheckConflictingServices()
    {
        var found = ConflictingBypassServices.Where(ServiceExists).ToArray();
        return (new DiagnosticsCheckItem
        {
            Title = "Конфликтующие bypass-службы",
            Severity = found.Length > 0 ? DiagnosticsSeverity.Error : DiagnosticsSeverity.Success,
            Message = found.Length > 0
                ? $"Найдены конфликтующие службы: {string.Join(", ", found)}."
                : "Конфликтующих bypass-служб не найдено."
        }, found);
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
        return result.State is not (WindowsServiceQueryState.NotFound or WindowsServiceQueryState.UnknownError);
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

            return new WindowsServiceQueryResult(mapped, displayName);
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

    private static WindowsServiceQueryResult MapWin32ServiceError(Win32Exception ex) => ex.NativeErrorCode switch
    {
        1060 => new WindowsServiceQueryResult(WindowsServiceQueryState.NotFound, ErrorMessage: ex.Message),
        5 => new WindowsServiceQueryResult(WindowsServiceQueryState.AccessDenied, ErrorMessage: ex.Message),
        _ => new WindowsServiceQueryResult(WindowsServiceQueryState.UnknownError, ErrorMessage: $"Win32 {ex.NativeErrorCode}: {ex.Message}")
    };

    private static (string ServiceName, string DisplayName)[] GetServices()
    {
        try
        {
            var controllers = ServiceController.GetServices();
            var services = new List<(string ServiceName, string DisplayName)>(controllers.Length);
            foreach (var controller in controllers)
            {
                using (controller)
                {
                    try
                    {
                        var name = controller.ServiceName;
                        var display = string.IsNullOrWhiteSpace(controller.DisplayName) ? name : controller.DisplayName;
                        services.Add((name, display));
                    }
                    catch
                    {
                    }
                }
            }

            return [.. services];
        }
        catch
        {
            return [];
        }
    }

    private static bool ContainsIgnoreCase(string value, string fragment)
        => value.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;

    private static async Task<string> RunCommandCaptureAsync(string fileName, string arguments, CancellationToken cancellationToken)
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
        return string.IsNullOrWhiteSpace(error) ? output : $"{output}{Environment.NewLine}{error}".Trim();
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
