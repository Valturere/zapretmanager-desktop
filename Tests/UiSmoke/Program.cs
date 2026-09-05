using System.Collections.ObjectModel;
using System.Dynamic;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Xml.Linq;
using ZapretManager;
using ZapretManager.Infrastructure;
using ZapretManager.ViewModels;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // Render the actual compiled XAML with synthetic values. No MainViewModel
        // startup, registry writes, installation discovery or network mutations.
        var app = new Application();
        var source = XDocument.Load(System.IO.Path.Combine(AppContext.BaseDirectory, "AppResources.xaml")).Root!;
        var resources = source.Elements().Single();
        resources.Name = source.Name.Namespace + "ResourceDictionary";
        foreach (var attribute in source.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
            resources.SetAttributeValue(attribute.Name, attribute.Value);
        app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString());
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var fixture = (IDictionary<string, object?>)new ExpandoObject();
        foreach (var property in typeof(MainViewModel).GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            var type = property.PropertyType;
            fixture[property.Name] = type == typeof(string) ? string.Empty
                : type == typeof(Visibility) ? Visibility.Collapsed
                : type.IsValueType ? Activator.CreateInstance(type) : null;
        }
        fixture["WindowTitle"] = "ZapretManager UI Smoke";
        fixture["ManagerVersionLabel"] = "v" + typeof(MainViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        fixture["IsTgWsProxyInstalled"] = true;
        fixture["TgWsProxyInstalledVisibility"] = Visibility.Visible;
        fixture["TgWsProxyMissingVisibility"] = Visibility.Collapsed;
        fixture["TgWsProxyHost"] = "127.0.0.1";
        fixture["TgWsProxyPort"] = "1443";
        fixture["TgWsProxySecret"] = "0123456789abcdef0123456789abcdef";
        fixture["TgWsProxyDcMappings"] = "4:149.154.167.220";
        fixture["TgWsProxyCfProxyEnabled"] = true;
        fixture["TgWsProxyCustomDomainEnabled"] = true;
        fixture["TgWsProxyCfProxyDomain"] = "first.example, second.example";
        fixture["TgWsProxyWorkerEnabled"] = false;
        fixture["TgWsProxyWorkerDomains"] = "sample.workers.dev";
        fixture["TgWsProxyBufferKilobytes"] = "256";
        fixture["TgWsProxyPoolSize"] = "4";
        fixture["TgWsProxyLogMaxMegabytes"] = "5";
        fixture["TgWsProxyStatus"] = "TG WS Proxy: готов к запуску (Portable)";
        fixture["TgWsProxyVersionStatus"] = "Версия TG WS Proxy: v1.10.1";
        fixture["TgWsProxyUpdateStatus"] = "Обновления TG WS Proxy: актуально";
        fixture["ActiveFakeCandidates"] = new ObservableCollection<string> { "quic_initial_www_google_com.bin", "quic_initial_www_vk_com.bin" };
        fixture["SelectedDiscordFake"] = "quic_initial_www_google_com.bin";
        fixture["SelectedGameFake"] = "quic_initial_www_vk_com.bin";
        fixture["ActiveFakesStatus"] = "Текущие файлы определены по SHA-256.";
        fixture["ApplyActiveFakesCommand"] = new AsyncRelayCommand(() => Task.CompletedTask);
        fixture["RestoreActiveFakesCommand"] = new AsyncRelayCommand(() => Task.CompletedTask);
        var window = new MainWindow(useLightTheme: args.Contains("--light")) { DataContext = fixture };
        app.MainWindow = window;
        window.Closed += (_, _) => app.Shutdown();
        window.Show();
        Dispatcher.Run();
    }
}
