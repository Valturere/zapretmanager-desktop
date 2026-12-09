using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using ZapretManager.Models;
using ZapretManager.Services;
using Forms = System.Windows.Forms;

namespace ZapretManager.Desktop;

public partial class DesktopWindow : Window
{
    private const string Host = "zapretmanager.local";
    private const string Entry = "https://" + Host + "/index.html";
    private const string RuntimeDownload = "https://developer.microsoft.com/microsoft-edge/webview2/#download";
    private static readonly IReadOnlyDictionary<string, string> LocalResources = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["/index.html"] = "text/html; charset=utf-8",
        ["/main.js"] = "text/javascript; charset=utf-8",
        ["/main.css"] = "text/css; charset=utf-8",
        ["/favicon.ico"] = "image/vnd.microsoft.icon"
    };
    private static readonly IReadOnlyDictionary<string, string> Links = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["project"] = "https://github.com/Valturere/zapretmanager-desktop",
        ["manager"] = "https://github.com/Valturere/zapretmanager-desktop/releases",
        ["zapret"] = "https://github.com/Flowseal/zapret-discord-youtube/releases",
        ["telegram"] = "https://github.com/Flowseal/tg-ws-proxy/releases",
        ["guide"] = "https://github.com/Flowseal/tg-ws-proxy/blob/main/docs/RU/CfProxy.md",
        ["license"] = "https://github.com/Valturere/zapretmanager-desktop/blob/main/LICENSE",
        ["dotnetNotices"] = "https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT",
        ["flowsealZapret"] = "https://github.com/Flowseal/zapret-discord-youtube",
        ["flowsealTelegram"] = "https://github.com/Flowseal/tg-ws-proxy",
        ["bolvanZapret"] = "https://github.com/bol-van/zapret",
        ["bolvanZapret2"] = "https://github.com/bol-van/zapret2",
        ["windivert"] = "https://github.com/basil00/WinDivert",
        ["hyperion"] = "https://github.com/hyperion-cs/dpi-checkers"
    };
    private static readonly HashSet<string> Pages = new(StringComparer.Ordinal)
    {
        "overview", "profiles", "telegram", "network", "components", "diagnostics", "settings"
    };

    private readonly DesktopSession _session;
    private readonly UpdateAckContext? _updateAck;
    private bool _updateAckWritten;
    private readonly Forms.NotifyIcon _tray;
    private readonly System.Drawing.Icon? _icon;
    private readonly string _browserData;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _scheduledUpdates = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _bootUpdateTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly SemaphoreSlim _settingsRequestGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _requests = [];
    private WebView2? _browser;
    private CancellationTokenSource? _browserInitCts;
    private Action? _browserCleanup;
    private DispatcherTimer? _releaseTimer;
    private Task _browserExit = Task.CompletedTask;
    private Guid? _activeOperation;
    private string? _activeName;
    private int _releaseId;
    private bool _ready;
    private bool _connected;
    private bool _releasePending;
    private string _releaseMode = "hide";
    private bool _closing;
    private bool _quit;
    private bool _exitConfirmed;
    private bool _shutdownForUpdate;
    private bool _pendingConfirmedShutdown;
    private TaskCompletionSource<bool>? _shutdownPrepTcs;
    private bool _switchingToLegacy;
    private bool _light;
    private bool _needsRuntime;
    private bool _checkingInBackground;
    private string _page = "overview";

    internal DesktopWindow(string? isolatedDirectory, UpdateAckContext? updateAck = null)
    {
        InitializeComponent();
        _updateAck = updateAck;
        _browserData = Path.Combine(isolatedDirectory ?? AppDataPaths.GetRoot(), "WebView2");
        _session = new DesktopSession(isolatedDirectory is null ? new AppSettingsService() : new AppSettingsService(isolatedDirectory),
            isolatedDirectory is not null);
        _session.Changed += SendSnapshot;
        _session.IsWindowVisibleProvider = () => IsVisible;
        _session.PrepareForShutdownAsync = PrepareForShutdownFromHostAsync;
        _session.ShutdownRequested += () => _ = Dispatcher.BeginInvoke(() =>
        {
            if (_activeOperation is not null)
            {
                _pendingConfirmedShutdown = true;
                return;
            }
            CompleteConfirmedShutdown();
        });
        _session.Initialize(updateAck?.TransactionId);
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath) && isolatedDirectory is null)
        {
            new StorageCleanupService().CleanupManagerUpdateArtifacts(
                activeManagerExecutablePath: Environment.ProcessPath,
                activeTransactionId: updateAck?.TransactionId,
                allowBackupExeCleanup: updateAck is null,
                currentDisplayVersion: DesktopSession.GetManagerDisplayVersion());
        }
        SetTheme(false);

        _icon = LoadTrayIcon();
        var trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Opening += (_, _) => RebuildTrayMenu(trayMenu);
        RebuildTrayMenu(trayMenu);
        _tray = new Forms.NotifyIcon
        {
            Icon = _icon ?? System.Drawing.SystemIcons.Application,
            Text = "ZapretManager",
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => Dispatcher.Invoke(BringToFront);
        _tray.MouseUp += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                Dispatcher.Invoke(BringToFront);
            }
        };
        _session.UpdateAvailable += message => _tray.ShowBalloonTip(5000, "ZapretManager", message, Forms.ToolTipIcon.Info);
        _bootUpdateTimer.Tick += async (_, _) =>
        {
            _bootUpdateTimer.Stop();
            await TryRunScheduledUpdateCheckAsync();
        };
        _bootUpdateTimer.Start();
        _scheduledUpdates.Tick += async (_, _) => await TryRunScheduledUpdateCheckAsync();
        _scheduledUpdates.Start();
        _poll.Tick += (_, _) =>
        {
            try { _session.RefreshRuntime(); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
        };
        StateChanged += (_, _) =>
        {
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            if (WindowState == WindowState.Minimized && _session.MinimizeToTray) RequestRelease("hide");
        };
    }

    internal void ConfirmHiddenStartupIfNeeded()
    {
        if (_updateAck is null || _updateAckWritten) return;
        try
        {
            if (_session.HasCriticalStartupError)
            {
                WriteUpdateAckOnce("failed", "hidden", _session.CriticalStartupError ?? "Ошибка инициализации настроек.");
                return;
            }

            foreach (var asset in LocalResources.Keys)
            {
                using var stream = typeof(DesktopWindow).Assembly.GetManifestResourceStream("DesktopAssets." + asset[1..]);
                if (stream is null || stream.Length == 0)
                {
                    WriteUpdateAckOnce("failed", "hidden", $"Отсутствует встроенный ресурс интерфейса {asset}.");
                    return;
                }
            }

            if (!ManagerUpdateService.IsWebView2RuntimeAvailable(out _))
            {
                WriteUpdateAckOnce("failed", "hidden", "Microsoft Edge WebView2 Runtime не найден.");
                return;
            }

            WriteUpdateAckOnce("ready", "hidden");
        }
        catch (Exception ex)
        {
            WriteUpdateAckOnce("failed", "hidden", ex.Message);
        }
    }

    private void WriteUpdateAckOnce(string status, string mode, string? error = null)
    {
        if (_updateAck is null || _updateAckWritten) return;
        _updateAckWritten = true;
        try
        {
            ManagerUpdateService.WriteReadinessAck(_updateAck, status, DesktopSession.GetManagerDisplayVersion(), mode, error);
        }
        catch
        {
        }
    }

    internal void BringToFront()
    {
        if (_closing) return;
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
        _poll.Start();
        _session.RefreshRuntime();
        _ = InitializeBrowserAsync();
    }

    private async Task InitializeBrowserAsync()
    {
        if (_closing || _browser is not null || !IsVisible) return;
        StartupPanel.Visibility = Visibility.Visible;
        ReopenButton.Visibility = Visibility.Collapsed;
        FallbackWpfButton.Visibility = Visibility.Collapsed;
        StartupMessage.Text = "Открываем интерфейс…";
        if (!ManagerUpdateService.IsWebView2RuntimeAvailable(out _))
        {
            ShowBrowserError(
                "Не найден Microsoft Edge WebView2 Runtime. Вы можете установить официальный WebView2 Runtime или открыть классический интерфейс — настройки, служба Zapret и TG WS Proxy сохранятся без изменений.",
                needsRuntime: true);
            return;
        }
        var view = new WebView2 { Visibility = Visibility.Hidden, DefaultBackgroundColor = BrowserBackground };
        _browser = view;
        _browserInitCts?.Cancel();
        _browserInitCts?.Dispose();
        var initCts = new CancellationTokenSource();
        _browserInitCts = initCts;
        BrowserHost.Children.Add(view);
        try
        {
            await _browserExit;
            if (!ReferenceEquals(view, _browser)) return;
            ManagerUpdateService.EnsureWebView2LoaderConfigured();
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: _browserData);
            if (!ReferenceEquals(view, _browser)) return;
            await view.EnsureCoreWebView2Async(environment);
            if (!ReferenceEquals(view, _browser)) return;
            var web = view.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = true;
            web.Settings.IsZoomControlEnabled = false;
            web.Settings.IsPinchZoomEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;

            EventHandler<CoreWebView2NavigationStartingEventArgs> onNavStarting = (_, args) => args.Cancel = args.Uri != Entry;
            EventHandler<CoreWebView2NavigationStartingEventArgs> onFrameNavStarting = (_, args) => args.Cancel = true;
            EventHandler<CoreWebView2NewWindowRequestedEventArgs> onNewWindow = (_, args) => args.Handled = true;
            EventHandler<CoreWebView2DownloadStartingEventArgs> onDownload = (_, args) => args.Cancel = true;
            EventHandler<CoreWebView2PermissionRequestedEventArgs> onPermission = (_, args) => args.State = CoreWebView2PermissionState.Deny;
            EventHandler<CoreWebView2WebResourceRequestedEventArgs> onResource = (_, args) =>
            {
                if (!AllowedResource(args.Request.Uri) || args.Request.Method != "GET")
                {
                    args.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
                    return;
                }

                var name = new Uri(args.Request.Uri).AbsolutePath;
                var content = typeof(DesktopWindow).Assembly.GetManifestResourceStream("DesktopAssets." + name[1..]);
                args.Response = content is null
                    ? environment.CreateWebResourceResponse(null, 404, "Not Found", "")
                    : environment.CreateWebResourceResponse(content, 200, "OK",
                        $"Content-Type: {LocalResources[name]}\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store\r\n" +
                        "Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'");
            };
            EventHandler<CoreWebView2NavigationCompletedEventArgs> onNavCompleted = (_, args) =>
            {
                if (!ReferenceEquals(view, _browser)) return;
                if (args.IsSuccess) view.Visibility = Visibility.Visible;
                else ShowBrowserError("Не удалось открыть локальный интерфейс.");
            };

            System.Windows.Input.KeyEventHandler onPreviewKeyDown = (_, args) =>
            {
                var key = args.Key == System.Windows.Input.Key.System ? args.SystemKey : args.Key;
                var mods = System.Windows.Input.Keyboard.Modifiers;
                var ctrlOnly = mods.HasFlag(System.Windows.Input.ModifierKeys.Control) && !mods.HasFlag(System.Windows.Input.ModifierKeys.Alt);
                if (ctrlOnly && (key == System.Windows.Input.Key.F || key == System.Windows.Input.Key.S))
                {
                    args.Handled = true;
                    var action = key == System.Windows.Input.Key.F ? "find" : "save";
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_ready && ReferenceEquals(view, _browser) && view.CoreWebView2 is { } activeWeb)
                        {
                            Send(activeWeb, new { type = "shortcut", action });
                        }
                    });
                    return;
                }
                if (key is System.Windows.Input.Key.F3 or System.Windows.Input.Key.F5 or System.Windows.Input.Key.F7 or System.Windows.Input.Key.F12
                        or System.Windows.Input.Key.BrowserBack or System.Windows.Input.Key.BrowserForward or System.Windows.Input.Key.BrowserRefresh ||
                    (ctrlOnly && key is System.Windows.Input.Key.R or System.Windows.Input.Key.P or System.Windows.Input.Key.G
                        or System.Windows.Input.Key.H or System.Windows.Input.Key.J or System.Windows.Input.Key.D
                        or System.Windows.Input.Key.U or System.Windows.Input.Key.O or System.Windows.Input.Key.N
                        or System.Windows.Input.Key.T or System.Windows.Input.Key.W))
                {
                    args.Handled = true;
                }
            };

            view.PreviewKeyDown += onPreviewKeyDown;
            web.NavigationStarting += onNavStarting;
            web.FrameNavigationStarting += onFrameNavStarting;
            web.NewWindowRequested += onNewWindow;
            web.DownloadStarting += onDownload;
            web.PermissionRequested += onPermission;
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            web.WebResourceRequested += onResource;
            web.WebMessageReceived += ReceiveMessage;
            web.NavigationCompleted += onNavCompleted;

            _browserCleanup = () =>
            {
                view.PreviewKeyDown -= onPreviewKeyDown;
                web.NavigationStarting -= onNavStarting;
                web.FrameNavigationStarting -= onFrameNavStarting;
                web.NewWindowRequested -= onNewWindow;
                web.DownloadStarting -= onDownload;
                web.PermissionRequested -= onPermission;
                web.WebResourceRequested -= onResource;
                web.WebMessageReceived -= ReceiveMessage;
                web.NavigationCompleted -= onNavCompleted;
            };

            web.Navigate(Entry);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(12), initCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (ReferenceEquals(view, _browser) && !_ready)
                ShowBrowserError("Интерфейс не подтвердил готовность.");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            if (ReferenceEquals(view, _browser))
                ShowBrowserError("Для нового интерфейса нужен Microsoft Edge WebView2 Runtime. Установите официальный компонент или откройте классический интерфейс.", true);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            if (ReferenceEquals(view, _browser))
                ShowBrowserError($"Не удалось загрузить компонент WebView2Loader.dll ({ex.Message}). Вы можете перейти в классический интерфейс.", true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ReferenceEquals(view, _browser)) ShowBrowserError(ex.Message);
        }
    }

    internal static bool AllowedResource(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host == Host &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        LocalResources.ContainsKey(uri.AbsolutePath);

    private async void ReceiveMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_closing || args.Source != Entry || sender is not CoreWebView2 web || !ReferenceEquals(web, _browser?.CoreWebView2)) return;
        try
        {
            var json = args.WebMessageAsJson;
            if (json.Length > 512 * 1024) return;
            using var message = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var data = message.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String) return;
            switch (type.GetString())
            {
                case "connect" when !_connected:
                    _connected = true;
                    SendSnapshot();
                    break;
                case "ready" when _connected && !_ready:
                    _ready = true;
                    _browserInitCts?.Cancel();
                    _browser.Visibility = Visibility.Visible;
                    StartupPanel.Visibility = Visibility.Collapsed;
                    if (_session.HasCriticalStartupError)
                    {
                        WriteUpdateAckOnce("failed", "visible-react", _session.CriticalStartupError ?? "Ошибка миграции настроек.");
                    }
                    else
                    {
                        WriteUpdateAckOnce("ready", "visible-react");
                    }
                    break;
                case "appearance" when _connected && data.TryGetProperty("theme", out var theme) &&
                                       theme.ValueKind == JsonValueKind.String:
                    if (theme.GetString() is "light" or "dark") SetTheme(theme.GetString() == "light");
                    break;
                case "releaseAwaitUser" when _releasePending && data.TryGetProperty("request", out var awaitId) &&
                                             awaitId.ValueKind == JsonValueKind.Number && awaitId.TryGetInt32(out var awaitNum) && awaitNum == _releaseId:
                    _releaseTimer?.Stop();
                    _releaseTimer = null;
                    _ = Dispatcher.BeginInvoke(BringToFront);
                    break;
                case "releaseResponse" when _releasePending && data.TryGetProperty("request", out var id) &&
                                            id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var number) && number == _releaseId:
                    _releasePending = false;
                    _releaseTimer?.Stop();
                    _releaseTimer = null;
                    var allow = data.TryGetProperty("allow", out var allowProp)
                        ? allowProp.ValueKind == JsonValueKind.True
                        : data.TryGetProperty("page", out _);
                    if (data.TryGetProperty("page", out var page) && page.ValueKind == JsonValueKind.String &&
                        Pages.Contains(page.GetString()!))
                    {
                        _page = page.GetString()!;
                    }
                    if (_shutdownPrepTcs is { } prepTcs)
                    {
                        _shutdownPrepTcs = null;
                        if (!allow)
                        {
                            _quit = false;
                            _shutdownForUpdate = false;
                        }
                        prepTcs.TrySetResult(allow);
                        break;
                    }
                    if (!allow)
                    {
                        if (_releaseMode != "hide")
                        {
                            _quit = false;
                            _shutdownForUpdate = false;
                        }
                        if (WindowState == WindowState.Minimized)
                        {
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                SystemCommands.RestoreWindow(this);
                                Activate();
                            });
                        }
                    }
                    else if (_releaseMode == "hide")
                    {
                        _ = Dispatcher.BeginInvoke(HideAndRelease);
                    }
                    else
                    {
                        _exitConfirmed = true;
                        _quit = true;
                        _ = Dispatcher.BeginInvoke(Close);
                    }
                    break;
                case "openLink" when _ready && data.TryGetProperty("id", out var link) &&
                                     link.ValueKind == JsonValueKind.String && Links.TryGetValue(link.GetString()!, out var url):
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
                    break;
                case "request" when _ready:
                    var request = data.Deserialize<RequestMessage>(DesktopSession.Json);
                    if (request is not null) await ExecuteRequestAsync(web, request);
                    break;
                case "cancelRequest" when _ready && data.TryGetProperty("id", out var cancel) &&
                                          cancel.ValueKind == JsonValueKind.String && cancel.TryGetGuid(out var cancelId):
                    if (_requests.TryGetValue(cancelId, out var cancellation)) cancellation.Cancel();
                    break;
            }
        }
        catch (JsonException) { }
        catch (Win32Exception) { Send(web, new { type = "linkError" }); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (ReferenceEquals(web, _browser?.CoreWebView2)) ShowBrowserError("Не удалось получить состояние ZapretManager.");
        }
    }

    private async Task ExecuteRequestAsync(CoreWebView2 web, RequestMessage message)
    {
        var id = message.Id;
        if (id == Guid.Empty || _requests.ContainsKey(id)) return;
        if (message.Request is null || message.Request.Payload.ValueKind != JsonValueKind.Object ||
            string.IsNullOrWhiteSpace(message.Request.Operation) || message.Request.Operation.Length > 40)
        {
            Send(web, new Response("response", id, false, null, "Некорректный запрос."));
            return;
        }

        var operation = message.Request.Operation;
        if (operation == "cancelProbe" && !message.Request.Payload.EnumerateObject().Any())
        {
            var stopped = false;
            if (_activeName == "runProbe" && _activeOperation is { } running && _requests.TryGetValue(running, out var active))
            {
                active.Cancel();
                stopped = true;
            }
            Send(web, new Response("response", id, stopped, null, stopped ? null : "Проверка не запущена."));
            return;
        }
        var allowDuringShutdownPrep = _shutdownPrepTcs is not null && operation == "saveNetwork";
        var serializedSettings = operation is "saveGeneral" or "saveTelegram" or "dismissRestart" || allowDuringShutdownPrep;
        var nonBlocking = serializedSettings || operation is
            "loadZapretReleases" or "readList" or "openList" or "readListChunk" or "checkListStatus" or
            "openListInNotepad" or "beginSaveList" or "appendSaveListChunk" or "readTelegramLog" or
            "readLicenses" or "openFolder" or "openTelegramLink";
        if ((!nonBlocking && _activeOperation is not null) || _requests.Count >= 12)
        {
            Send(web, new Response("response", id, false, null, "Дождитесь завершения текущей операции."));
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _requests.Add(id, cancellation);
        var settingsAcquired = false;
        try
        {
            if (serializedSettings)
            {
                await _settingsRequestGate.WaitAsync(cancellation.Token);
                settingsAcquired = true;
            }
            if (!nonBlocking)
            {
                _activeOperation = id;
                _activeName = operation;
                _session.Operation = operation switch
                {
                    "startZapret" => "Запуск Zapret",
                    "stopZapret" => "Остановка Zapret",
                    "restartZapret" => "Перезапуск Zapret",
                    "setService" => "Настройка службы Windows",
                    "checkUpdates" => "Проверка обновлений",
                    "runDiagnostics" => "Диагностика",
                    "runProbe" => "Проверка профилей",
                    "zapretVersion" => "Подготовка сборки Zapret",
                    "component" => "Обслуживание компонента",
                    "telegram" => "Управление TG WS Proxy",
                    "autoTelegram" => "Автонастройка TG WS Proxy",
                    "testCloudflare" => "Проверка маршрутов Cloudflare",
                    "saveNetwork" => "Сохранение сетевых параметров",
                    "saveSettings" => "Сохранение настроек",
                    "saveTelegram" => "Сохранение настроек TG WS Proxy",
                    "saveTargetGroups" => "Сохранение групп целей",
                    "saveList" or "commitSaveList" => "Сохранение списка",
                    "maintenance" => "Выполнение обслуживания",
                    _ => "Выполняется операция"
                };
                SendSnapshot();
            }
            var result = await _session.ExecuteAsync(operation, message.Request.Payload, cancellation.Token);
            Send(web, new Response("response", id, true, result, null));
            if (serializedSettings)
            {
                SendSnapshot();
            }
        }
        catch (Exception ex)
        {
            var error = ex switch
            {
                OperationCanceledException => "Операция отменена.",
                JsonException => "Некорректные параметры операции.",
                HttpRequestException => "Не удалось получить данные с GitHub.",
                UnauthorizedAccessException => "Для операции требуются дополнительные права.",
                Win32Exception => "Windows не смогла выполнить операцию. Проверьте права и состояние службы.",
                ArgumentException or InvalidOperationException or InvalidDataException or TimeoutException => ex.Message,
                _ => "Операцию не удалось выполнить."
            };
            Send(web, new Response("response", id, false, null, error));
        }
        finally
        {
            if (settingsAcquired)
            {
                _settingsRequestGate.Release();
            }
            _requests.Remove(id);
            if (!nonBlocking)
            {
                _activeOperation = null;
                _activeName = null;
                _session.Operation = null;
                _session.RefreshRuntime();
                SendSnapshot();
                if (_pendingConfirmedShutdown)
                {
                    _pendingConfirmedShutdown = false;
                    _ = Dispatcher.BeginInvoke(CompleteConfirmedShutdown);
                }
            }
        }
    }

    private async Task TryRunScheduledUpdateCheckAsync()
    {
        if (_closing || _checkingInBackground || !_session.ShouldCheckAutomatically) return;
        _checkingInBackground = true;
        try
        {
            await _session.CheckScheduledUpdatesAsync(_shutdown.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException or UnauthorizedAccessException)
        {
        }
        finally
        {
            _checkingInBackground = false;
        }
    }

    private void SendSnapshot()
    {
        if (_closing) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(SendSnapshot);
            return;
        }
        if (_connected && _browser?.CoreWebView2 is { } web)
            Send(web, new { type = "snapshot", state = _session.Snapshot(), page = _page });
    }

    private void Send(CoreWebView2 web, object value)
    {
        if (ReferenceEquals(web, _browser?.CoreWebView2))
            web.PostWebMessageAsJson(JsonSerializer.Serialize(value, DesktopSession.Json));
    }

    private async Task<bool> PrepareForShutdownFromHostAsync(string reason, CancellationToken token)
    {
        var prepTask = await Dispatcher.InvokeAsync(() =>
        {
            if (_closing) return Task.FromResult(false);
            if (!_ready || _browser?.CoreWebView2 is null)
            {
                return Task.FromResult(true);
            }

            if (_shutdownPrepTcs is not null)
            {
                return _shutdownPrepTcs.Task;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _shutdownPrepTcs = tcs;
            RequestRelease("shutdown");
            return tcs.Task;
        });

        using var reg = token.Register(() =>
        {
            var pending = Interlocked.Exchange(ref _shutdownPrepTcs, null);
            pending?.TrySetResult(false);
        });

        var approved = await prepTask;
        if (!approved)
        {
            return false;
        }

        // Wait for any serialized settings persistence in C# to finish flushing to disk before capturing state.
        await _settingsRequestGate.WaitAsync(token);
        _settingsRequestGate.Release();
        return true;
    }

    private void CompleteConfirmedShutdown()
    {
        if (_closing) return;
        _shutdownForUpdate = true;
        _exitConfirmed = true;
        _quit = true;
        Close();
    }

    private bool HasBlockingNonSaveOperation =>
        _activeOperation is not null &&
        _activeName is not ("saveNetwork" or "saveSettings" or "saveTelegram" or "saveGeneral");

    private void RequestRelease(string mode)
    {
        if (!_ready || _browser?.CoreWebView2 is not { } web)
        {
            if (mode == "hide")
            {
                HideAndRelease();
            }
            else
            {
                _exitConfirmed = true;
                _quit = true;
                _ = Dispatcher.BeginInvoke(Close);
            }
            return;
        }
        if (_releasePending && (_releaseMode == mode || _releaseMode != "hide")) return;
        _releasePending = true;
        _releaseMode = mode;
        var id = ++_releaseId;
        Send(web, new { type = "prepareRelease", request = id, mode });
        _releaseTimer?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_releaseId != id || !_releasePending) return;
            _releasePending = false;
            if (ReferenceEquals(_releaseTimer, timer)) _releaseTimer = null;
            if (_releaseMode == "hide")
            {
                if (WindowState == WindowState.Minimized)
                {
                    SystemCommands.RestoreWindow(this);
                    Activate();
                }
                return;
            }
            if (_releaseMode == "shutdown")
            {
                if (_shutdownPrepTcs is { } prepTcs)
                {
                    _shutdownPrepTcs = null;
                    prepTcs.TrySetResult(false);
                    return;
                }
                _exitConfirmed = true;
                _quit = true;
                Close();
                return;
            }
            BringToFront();
            var confirm = System.Windows.MessageBox.Show(
                "Интерфейс не подтвердил завершение сохранения. Закрыть ZapretManager без ожидания?",
                "ZapretManager",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm == MessageBoxResult.Yes)
            {
                _exitConfirmed = true;
                _quit = true;
                Close();
            }
            else
            {
                _quit = false;
            }
        };
        _releaseTimer = timer;
        timer.Start();
    }

    private void HideAndRelease()
    {
        Hide();
        ShowInTaskbar = false;
        _poll.Stop();
        DisposeBrowser();
    }

    private void RebuildTrayMenu(Forms.ContextMenuStrip menu)
    {
        menu.Items.Clear();
        var state = _session.GetTrayState();
        var busy = _activeOperation is not null;

        menu.Items.Add("Открыть ZapretManager", null, (_, _) => Dispatcher.Invoke(BringToFront));
        menu.Items.Add(new Forms.ToolStripSeparator());

        if (state.HasInstallation)
        {
            var profileLabel = string.IsNullOrWhiteSpace(state.SelectedProfileName) ? string.Empty : $" ({state.SelectedProfileName})";
            var zapretItem = new Forms.ToolStripMenuItem(state.ZapretRunning ? "Остановить Zapret" : $"Запустить Zapret{profileLabel}")
            {
                Enabled = !busy && !state.Isolated && (state.ZapretRunning || !string.IsNullOrWhiteSpace(state.SelectedProfileName))
            };
            zapretItem.Click += (_, _) => _ = RunTrayActionAsync("Управление Zapret", _session.ToggleZapretFromTrayAsync);
            menu.Items.Add(zapretItem);

            var serviceProfile = state.ServiceInstalled
                ? (state.ServiceProfileName ?? state.SelectedProfileName ?? "Zapret")
                : (state.SelectedProfileName ?? "Zapret");
            var serviceItem = new Forms.ToolStripMenuItem(state.ServiceInstalled
                ? $"Удалить службу: {serviceProfile}"
                : $"Установить службу: {serviceProfile}")
            {
                Enabled = !busy && !state.Isolated && (state.ServiceInstalled || !string.IsNullOrWhiteSpace(state.SelectedProfileName))
            };
            serviceItem.Click += (_, _) =>
            {
                var prompt = state.ServiceInstalled
                    ? $"Удалить службу Windows «zapret» ({serviceProfile})?"
                    : $"Установить и запустить службу Windows «zapret» с профилем «{serviceProfile}»?";
                if (System.Windows.MessageBox.Show(prompt, "ZapretManager", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    return;
                }

                _ = RunTrayActionAsync("Настройка службы Windows", _ => _session.ToggleServiceFromTrayAsync());
            };
            menu.Items.Add(serviceItem);

            var gameItem = new Forms.ToolStripMenuItem(state.GameModeEnabled ? "Выключить игровой режим" : "Включить игровой режим")
            {
                Enabled = !busy && !state.Isolated
            };
            gameItem.Click += (_, _) => _ = RunTrayActionAsync("Игровой режим", _session.ToggleGameModeFromTrayAsync);
            menu.Items.Add(gameItem);
        }

        if (state.TelegramInstalled)
        {
            var tgItem = new Forms.ToolStripMenuItem(state.TelegramRunning ? "Остановить TG WS Proxy" : "Запустить TG WS Proxy")
            {
                Enabled = !busy && !state.Isolated
            };
            tgItem.Click += (_, _) => _ = RunTrayActionAsync("Управление TG WS Proxy", _session.ToggleTelegramFromTrayAsync);
            menu.Items.Add(tgItem);
        }

        if (!state.Isolated)
        {
            var dnsMenu = new Forms.ToolStripMenuItem("DNS") { Enabled = !busy };
            var dnsEntries = new List<(string Key, string Label)>
            {
                (DnsService.SystemProfileKey, "Системный (DHCP)"),
                ("cloudflare", "Cloudflare DNS"),
                ("google", "Google DNS"),
                ("quad9", "Quad9 DNS")
            };
            if (state.HasCustomDns)
            {
                dnsEntries.Add((DnsService.CustomProfileKey, "Пользовательский DNS"));
            }

            foreach (var (key, label) in dnsEntries)
            {
                var dnsItem = new Forms.ToolStripMenuItem(label)
                {
                    Checked = string.Equals(state.CurrentDnsProfileKey, key, StringComparison.OrdinalIgnoreCase)
                };
                var capturedKey = key;
                dnsItem.Click += (_, _) => _ = RunTrayActionAsync("Применение DNS", token => _session.ApplyDnsFromTrayAsync(capturedKey, token));
                dnsMenu.DropDownItems.Add(dnsItem);
            }

            menu.Items.Add(dnsMenu);

            var updateItem = new Forms.ToolStripMenuItem("Проверить обновления") { Enabled = !busy && !_checkingInBackground };
            updateItem.Click += (_, _) => _ = RunTrayActionAsync("Проверка обновлений", async token =>
            {
                var summary = await _session.CheckUpdatesFromTrayAsync(token);
                _tray.ShowBalloonTip(5000, "ZapretManager", summary, Forms.ToolTipIcon.Info);
            });
            menu.Items.Add(updateItem);
        }

        menu.Items.Add(new Forms.ToolStripSeparator());
        var exitItem = new Forms.ToolStripMenuItem("Выход") { Enabled = !busy };
        exitItem.Click += (_, _) => Dispatcher.Invoke(RequestExit);
        menu.Items.Add(exitItem);
    }

    private async Task RunTrayActionAsync(string label, Func<CancellationToken, Task> action)
    {
        if (_activeOperation is not null || _closing)
        {
            _tray.ShowBalloonTip(4000, "ZapretManager", "Дождитесь завершения текущей операции.", Forms.ToolTipIcon.Info);
            return;
        }

        var id = Guid.NewGuid();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _requests.Add(id, cancellation);
        _activeOperation = id;
        _activeName = "tray";
        _session.Operation = label;
        SendSnapshot();
        try
        {
            await action(cancellation.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _tray.ShowBalloonTip(5000, "ZapretManager", ex.Message, Forms.ToolTipIcon.Warning);
        }
        finally
        {
            _requests.Remove(id);
            _activeOperation = null;
            _activeName = null;
            _session.Operation = null;
            _session.RefreshRuntime();
            SendSnapshot();
        }
    }

    private void RequestExit()
    {
        if (HasBlockingNonSaveOperation)
        {
            System.Windows.MessageBox.Show("Дождитесь окончания операции перед выходом.", "ZapretManager");
            return;
        }
        _quit = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_switchingToLegacy || _exitConfirmed)
        {
            base.OnClosing(e);
            return;
        }
        if (!_quit && _session.CloseToTray)
        {
            e.Cancel = true;
            RequestRelease("hide");
            return;
        }
        if (HasBlockingNonSaveOperation)
        {
            e.Cancel = true;
            System.Windows.MessageBox.Show("Дождитесь окончания операции перед выходом.", "ZapretManager");
            return;
        }
        if (_ready && _browser?.CoreWebView2 is not null)
        {
            e.Cancel = true;
            RequestRelease(_shutdownForUpdate ? "shutdown" : "exit");
            return;
        }
        if (_activeOperation is not null)
        {
            e.Cancel = true;
            return;
        }
        _exitConfirmed = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        _poll.Stop();
        _scheduledUpdates.Stop();
        _bootUpdateTimer.Stop();
        _releaseTimer?.Stop();
        _releaseTimer = null;
        Interlocked.Exchange(ref _shutdownPrepTcs, null)?.TrySetResult(false);
        _shutdown.Cancel();
        _shutdown.Dispose();
        foreach (var cancellation in _requests.Values.ToArray()) cancellation.Cancel();
        DisposeBrowser();
        _settingsRequestGate.Dispose();
        _tray.Visible = false;
        _tray.ContextMenuStrip?.Dispose();
        _tray.Dispose();
        _icon?.Dispose();
        base.OnClosed(e);
        if (!_switchingToLegacy)
        {
            System.Windows.Application.Current.Shutdown();
        }
    }

    private void DisposeBrowser()
    {
        _connected = false;
        _ready = false;
        _releasePending = false;
        _releaseTimer?.Stop();
        _releaseTimer = null;
        _browserInitCts?.Cancel();
        _browserInitCts?.Dispose();
        _browserInitCts = null;
        var cleanup = _browserCleanup;
        _browserCleanup = null;
        if (_browser is not { } view) return;
        _browser = null;
        if (view.CoreWebView2 is { } web)
        {
            try { cleanup?.Invoke(); } catch { }
            _browserExit = WaitForBrowserExitAsync(web.Environment, web.BrowserProcessId);
        }
        BrowserHost.Children.Remove(view);
        view.Dispose();
    }

    private static async Task WaitForBrowserExitAsync(CoreWebView2Environment environment, uint id)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExited(object? sender, CoreWebView2BrowserProcessExitedEventArgs args)
        {
            if (args.BrowserProcessId == id) exited.TrySetResult();
        }
        environment.BrowserProcessExited += OnExited;
        try { await exited.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { }
        finally { environment.BrowserProcessExited -= OnExited; }
    }

    private void ShowBrowserError(string message, bool needsRuntime = false)
    {
        // Transactional updates MUST receive a "failed" readiness ack on WebView2 failure (never masked by WPF fallback).
        WriteUpdateAckOnce("failed", "visible-react", message);
        DisposeBrowser();
        _needsRuntime = needsRuntime;
        StartupMessage.Text = message;
        StartupPanel.Visibility = Visibility.Visible;
        ReopenButton.Content = needsRuntime ? "Установить WebView2 Runtime" : "Повторить запуск";
        ReopenButton.Visibility = Visibility.Visible;
        FallbackWpfButton.Visibility = _updateAck is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenClassicInterfaceClick(object sender, RoutedEventArgs args)
    {
        SwitchToClassicInterface();
    }

    internal void SwitchToClassicInterface()
    {
        if (_switchingToLegacy || _closing || _updateAck is not null) return;
        _switchingToLegacy = true;
        _poll.Stop();
        _bootUpdateTimer.Stop();
        _scheduledUpdates.Stop();
        DisposeBrowser();
        _tray.Visible = false;
        if (System.Windows.Application.Current is App app)
        {
            app.SwitchToClassicWindow(startHidden: false);
        }
        Close();
    }

    private async void RetryBrowser(object sender, RoutedEventArgs args)
    {
        if (_needsRuntime)
        {
            try { Process.Start(new ProcessStartInfo(RuntimeDownload) { UseShellExecute = true })?.Dispose(); }
            catch (Win32Exception) { }
            _needsRuntime = false;
            ReopenButton.Content = "Повторить запуск";
            return;
        }
        await InitializeBrowserAsync();
    }

    private void SetTheme(bool light)
    {
        _light = light;
        Background = ColorBrush(light ? "#F8F8F6" : "#171819");
        Foreground = ColorBrush(light ? "#30312E" : "#DAD9D6");
        TitleBar.Background = ColorBrush(light ? "#EFEEEA" : "#1C1D1F");
        TitleBar.BorderBrush = ColorBrush(light ? "#DADAD5" : "#303133");
        if (_browser is not null) _browser.DefaultBackgroundColor = BrowserBackground;
    }

    private System.Drawing.Color BrowserBackground => _light
        ? System.Drawing.Color.FromArgb(248, 248, 246)
        : System.Drawing.Color.FromArgb(23, 24, 25);

    private static System.Drawing.Icon? LoadTrayIcon()
    {
        try
        {
            var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/zapret-manager.ico"));
            if (resource is not null)
            {
                using var stream = resource.Stream;
                return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
            }
        }
        catch
        {
        }

        return string.IsNullOrWhiteSpace(Environment.ProcessPath)
            ? null
            : System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
    }

    private static System.Windows.Media.Brush ColorBrush(string hex)
        => (System.Windows.Media.Brush)new BrushConverter().ConvertFromString(hex)!;

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void ToggleMaximized(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private sealed record RequestMessage([property: JsonRequired] string Type, [property: JsonRequired] Guid Id,
        [property: JsonRequired] Request Request);
    private sealed record Request([property: JsonRequired] string Operation, [property: JsonRequired] JsonElement Payload);
    private sealed record Response(string Type, Guid Id, bool Ok, object? Data, string? Error);
}
