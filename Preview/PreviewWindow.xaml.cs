using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Web.WebView2.Core;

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
        ["license"] = "https://www.gnu.org/licenses/gpl-3.0.html",
    };

    private readonly Stopwatch startup = Stopwatch.StartNew();
    private readonly bool measure = Environment.GetCommandLineArgs().Contains("--measure");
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
        Loaded += InitializeBrowser;
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
            AutomationProperties.SetName(MaximizeButton, maximized ? "Восстановить" : "Развернуть");
        };
        Closed += (_, _) =>
        {
            closed = true;
            Browser.Dispose();
        };
    }

    private async void InitializeBrowser(object sender, RoutedEventArgs e)
    {
        Loaded -= InitializeBrowser;
        try
        {
            string assets = Path.Combine(AppContext.BaseDirectory, "ui");
            if (!File.Exists(Path.Combine(assets, "index.html")))
                throw new FileNotFoundException("Рядом с приложением должна находиться папка ui.");

            var options = new CoreWebView2EnvironmentOptions();
            var inspection = Environment.GetCommandLineArgs().FirstOrDefault(arg => arg.StartsWith("--inspect=", StringComparison.Ordinal));
            if (inspection is not null && ushort.TryParse(inspection.AsSpan(10), out ushort port) && port > 1024)
                options.AdditionalBrowserArguments = $"--remote-debugging-port={port} --remote-debugging-address=127.0.0.1";

            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: DataFolder, options: options);
            if (closed) return;
            await Browser.EnsureCoreWebView2Async(environment);
            if (closed) return;

            var web = Browser.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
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
                    Browser.Visibility = Visibility.Visible;
                    StartupMessage.Visibility = Visibility.Collapsed;
                }
                else if (!ready) ShowError("Не удалось открыть интерфейс предпросмотра.");
            };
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
        if (args.Source != Entry) return;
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
                    if (measure) File.WriteAllText(Path.Combine(DataFolder, "startup.json"),
                        JsonSerializer.Serialize(new { pid = Environment.ProcessId, readyMs = startup.ElapsedMilliseconds }));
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
            Browser.CoreWebView2.PostWebMessageAsJson("""{"type":"linkError"}""");
        }
        catch (IOException) { }
    }

    private void ShowError(string message)
    {
        Browser.Visibility = Visibility.Hidden;
        StartupMessage.Text = message;
        StartupMessage.Visibility = Visibility.Visible;
    }

    private void SetTheme(bool light)
    {
        Background = Brush(light ? "#F8F8F6" : "#171819");
        Foreground = Brush(light ? "#30312E" : "#DAD9D6");
        TitleBar.Background = Brush(light ? "#EFEEEA" : "#1C1D1F");
        TitleBar.BorderBrush = Brush(light ? "#DADAD5" : "#303133");
        Browser.DefaultBackgroundColor = light
            ? System.Drawing.Color.FromArgb(248, 248, 246)
            : System.Drawing.Color.FromArgb(23, 24, 25);
        SetFrameColor(light);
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
