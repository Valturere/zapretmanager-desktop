using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ZapretManager.UI.Preview;

public partial class PreviewWindow : Window
{
    private const int CornerPreference = 33;
    private const int BorderColor = 34;
    private const int RoundCorners = 2;
    private const string Host = "zapret-preview.local";
    private const string Entry = "https://" + Host + "/index.html";
    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZapretManager.UI.Preview");
    private static readonly IReadOnlyDictionary<string, string> Links = new Dictionary<string, string>
    {
        ["project"] = "https://github.com/Valturere/zapretmanager-desktop",
        ["zapret"] = "https://github.com/Flowseal/zapret-discord-youtube/releases",
        ["telegram"] = "https://github.com/Flowseal/tg-ws-proxy/releases",
        ["manager"] = "https://github.com/Valturere/zapretmanager-desktop/releases",
        ["guide"] = "https://github.com/Flowseal/tg-ws-proxy",
        ["license"] = "https://github.com/Valturere/zapretmanager-desktop/blob/main/LICENSE",
    };

    private readonly Stopwatch startup = Stopwatch.StartNew();
    private readonly bool measure = Environment.GetCommandLineArgs().Contains("--measure");
    private readonly DispatcherTimer releaseTimeout = new() { Interval = TimeSpan.FromSeconds(3) };
    private WebView2? browser;
    private string? savedPreview;
    private Task browserExit = Task.CompletedTask;
    private int generation;
    private int releaseRequest;
    private bool releasePending;
    private bool lightTheme;
    private bool closed;
    private bool ready;
    private nint windowHandle;

    public PreviewWindow()
    {
        InitializeComponent();
        SetTheme(false);
        SourceInitialized += (_, _) =>
        {
            windowHandle = new WindowInteropHelper(this).Handle;
            if (DwmSetWindowAttribute(windowHandle, CornerPreference, RoundCorners, sizeof(int)) != 0)
            {
                var chrome = WindowChrome.GetWindowChrome(this);
                chrome.GlassFrameThickness = new Thickness(0);
                chrome.CornerRadius = new CornerRadius(8);
            }
            SetFrameColor(false);
        };
        Loaded += OpenInitialPreview;
        releaseTimeout.Tick += (_, _) => EndReleaseRequest();
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
            AutomationProperties.SetName(MaximizeButton, maximized ? "Восстановить" : "Развернуть");
        };
        Closed += (_, _) =>
        {
            closed = true;
            releaseTimeout.Stop();
            DisposeBrowser();
        };
    }

    private async void OpenInitialPreview(object sender, RoutedEventArgs e)
    {
        Loaded -= OpenInitialPreview;
        await InitializeBrowserAsync();
    }

    private async void ReopenPreview(object sender, RoutedEventArgs e)
    {
        startup.Restart();
        await InitializeBrowserAsync();
    }

    private async Task InitializeBrowserAsync()
    {
        if (closed || browser is not null) return;
        generation++;
        ready = false;
        ReopenButton.Visibility = Visibility.Collapsed;
        StartupMessage.Text = "Открываем предпросмотр…";
        var view = new WebView2 { Visibility = Visibility.Hidden, DefaultBackgroundColor = BrowserBackground };
        browser = view;
        BrowserHost.Children.Add(view);
        try
        {
            string assets = Path.Combine(AppContext.BaseDirectory, "ui");
            if (!File.Exists(Path.Combine(assets, "index.html")))
                throw new FileNotFoundException("Рядом с приложением должна находиться папка ui.");

            var options = new CoreWebView2EnvironmentOptions();
            var inspection = Environment.GetCommandLineArgs().FirstOrDefault(arg => arg.StartsWith("--inspect=", StringComparison.Ordinal));
            if (inspection is not null && ushort.TryParse(inspection.AsSpan(10), out ushort port) && port > 1024)
                options.AdditionalBrowserArguments = $"--remote-debugging-port={port} --remote-debugging-address=127.0.0.1";

            await browserExit;
            if (closed) return;
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: DataFolder, options: options);
            if (closed) return;
            await view.EnsureCoreWebView2Async(environment);
            if (closed) return;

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
            view.PreviewKeyDown += (_, args) =>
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
                        if (ready && ReferenceEquals(view, browser) && view.CoreWebView2 is { } activeWeb)
                        {
                            activeWeb.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "shortcut", action }));
                        }
                    });
                    return;
                }
                if (key is System.Windows.Input.Key.F3 or System.Windows.Input.Key.F5 or System.Windows.Input.Key.F7 or System.Windows.Input.Key.F12 ||
                    (ctrlOnly && key is System.Windows.Input.Key.R or System.Windows.Input.Key.P or System.Windows.Input.Key.G
                        or System.Windows.Input.Key.H or System.Windows.Input.Key.J or System.Windows.Input.Key.D
                        or System.Windows.Input.Key.U or System.Windows.Input.Key.O or System.Windows.Input.Key.N
                        or System.Windows.Input.Key.T or System.Windows.Input.Key.W))
                {
                    args.Handled = true;
                }
            };
            web.SetVirtualHostNameToFolderMapping(Host, assets, CoreWebView2HostResourceAccessKind.Deny);
            web.NavigationStarting += (_, args) => args.Cancel = args.Uri != Entry;
            web.FrameNavigationStarting += (_, args) => args.Cancel = true;
            web.NewWindowRequested += (_, args) => args.Handled = true;
            web.DownloadStarting += (_, args) => args.Cancel = true;
            web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            web.WebResourceRequested += (_, args) =>
            {
                if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) ||
                    uri.Scheme != "https" || uri.Host != Host)
                    args.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
            };
            web.WebMessageReceived += ReceiveMessage;
            web.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess)
                {
                    view.Visibility = Visibility.Visible;
                    StartupPanel.Visibility = Visibility.Collapsed;
                }
                else if (!ready) ShowError("Не удалось открыть интерфейс предпросмотра.");
            };
            if (savedPreview is not null)
            {
                string json = JsonSerializer.Serialize(savedPreview);
                await web.AddScriptToExecuteOnDocumentCreatedAsync(
                    $"if (location.href === '{Entry}') globalThis.previewResume = JSON.parse({json});");
                if (closed) return;
            }
            web.Navigate(Entry);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            if (!closed) ShowError("Для запуска нужен Microsoft Edge WebView2 Runtime.");
        }
        catch (Exception ex)
        {
            if (!closed) ShowError(ex.Message);
        }
    }

    private void ReceiveMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (closed || args.Source != Entry || !ReferenceEquals(sender, browser?.CoreWebView2)) return;
        try
        {
            using var message = JsonDocument.Parse(args.WebMessageAsJson);
            var data = message.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String) return;

            switch (type.GetString())
            {
                case "appearance" when data.TryGetProperty("theme", out var theme) &&
                                       theme.ValueKind == JsonValueKind.String:
                    SetTheme(theme.GetString() == "light");
                    break;
                case "ready" when !ready:
                    ready = true;
                    savedPreview = null;
                    ReleaseItem.IsEnabled = true;
                    if (measure) File.WriteAllText(Path.Combine(DataFolder, "startup.json"),
                        JsonSerializer.Serialize(new { pid = Environment.ProcessId, generation, readyMs = startup.ElapsedMilliseconds }));
                    break;
                case "releaseResponse" when releasePending &&
                                            data.TryGetProperty("request", out var request) &&
                                            request.ValueKind == JsonValueKind.Number &&
                                            request.TryGetInt32(out int requestId) && requestId == releaseRequest:
                    EndReleaseRequest();
                    if (data.TryGetProperty("resume", out var resume) && resume.ValueKind == JsonValueKind.Object)
                    {
                        string snapshot = resume.GetRawText();
                        if (snapshot.Length <= 2_000_000)
                        {
                            savedPreview = snapshot;
                            ReleaseItem.IsEnabled = false;
                            Dispatcher.BeginInvoke(ReleaseBrowser);
                        }
                    }
                    break;
                case "openLink" when data.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                                     Links.TryGetValue(id.GetString()!, out var url):
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    break;
            }
        }
        catch (JsonException) { }
        catch (System.ComponentModel.Win32Exception)
        {
            browser?.CoreWebView2.PostWebMessageAsJson("""{"type":"linkError"}""");
        }
        catch (IOException) { }
    }

    private void ShowError(string message)
    {
        DisposeBrowser();
        StartupMessage.Text = message;
        StartupPanel.Visibility = Visibility.Visible;
        ReopenButton.Visibility = Visibility.Visible;
    }

    private void SetTheme(bool light)
    {
        lightTheme = light;
        Background = Brush(light ? "#F8F8F6" : "#171819");
        Foreground = Brush(light ? "#30312E" : "#DAD9D6");
        TitleBar.Background = Brush(light ? "#EFEEEA" : "#1C1D1F");
        TitleBar.BorderBrush = Brush(light ? "#DADAD5" : "#303133");
        PreviewActions.ContextMenu.Background = Brush(light ? "#FFFFFF" : "#202123");
        PreviewActions.ContextMenu.Foreground = Foreground;
        if (browser is not null) browser.DefaultBackgroundColor = BrowserBackground;
        SetFrameColor(light);
    }

    private System.Drawing.Color BrowserBackground => lightTheme
        ? System.Drawing.Color.FromArgb(248, 248, 246)
        : System.Drawing.Color.FromArgb(23, 24, 25);

    private void OpenPreviewActions(object sender, RoutedEventArgs e)
    {
        PreviewActions.ContextMenu.PlacementTarget = PreviewActions;
        PreviewActions.ContextMenu.IsOpen = true;
    }

    private void RequestRelease(object sender, RoutedEventArgs e)
    {
        if (!ready || releasePending || browser?.CoreWebView2 is not { } web) return;
        releasePending = true;
        releaseTimeout.Start();
        web.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "prepareRelease", request = ++releaseRequest }));
    }

    private void EndReleaseRequest()
    {
        releaseTimeout.Stop();
        releasePending = false;
    }

    private void ReleaseBrowser()
    {
        if (closed || browser?.CoreWebView2 is not { } web) return;
        browserExit = WaitForBrowserExitAsync(web.Environment, web.BrowserProcessId);
        DisposeBrowser();
        ready = false;
        StartupMessage.Text = "Интерфейс освобождён. Данные этого сеанса сохранены.";
        StartupPanel.Visibility = Visibility.Visible;
        ReopenButton.Visibility = Visibility.Visible;
        ReopenButton.Focus();
    }

    private void DisposeBrowser()
    {
        if (browser is not { } view) return;
        browser = null;
        if (view.CoreWebView2 is { } web) web.WebMessageReceived -= ReceiveMessage;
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

    private void SetFrameColor(bool light)
    {
        if (windowHandle != 0)
            DwmSetWindowAttribute(windowHandle, BorderColor, light ? 0xD5D2CF : 0x3D3A38, sizeof(int));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, in int value, int size);

    private static Brush Brush(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void ToggleMaximized(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
