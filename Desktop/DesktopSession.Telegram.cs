using System.Globalization;
using System.Net;
using System.Text.Json.Serialization;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using ZapretManager.Services;

namespace ZapretManager.Desktop;

internal sealed partial class DesktopSession
{
    private async Task ChangeComponentAsync(ComponentChange request, CancellationToken token)
    {
        EnsureLiveOperation();
        _ = settingsService.LoadForMigration();
        if (request.Id != "telegram" || request.Path is not null)
            throw new ArgumentException("Недопустимый компонент или путь.");

        var proxy = new TgWsProxyService();
        var executable = proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath);
        if (request.Action == "attach")
        {
            var picker = new OpenFileDialog
            {
                Title = "Выберите установленный TgWsProxy.exe",
                Filter = "TG WS Proxy|TgWsProxy.exe;TgWsProxy_windows.exe;TgWsProxy_windows_arm64.exe",
                CheckFileExists = true
            };
            if (picker.ShowDialog() != true) return;
            var name = Path.GetFileName(picker.FileName);
            if (!new[] { "TgWsProxy.exe", "TgWsProxy_windows.exe", "TgWsProxy_windows_arm64.exe" }.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Выберите исполняемый файл TG WS Proxy.");
            executable = picker.FileName;
        }
        else
        {
            string staged;
            if (request.Action == "rollback")
            {
                if (executable is null || !File.Exists(executable + ".old"))
                    throw new InvalidOperationException("Резервная копия TG WS Proxy отсутствует.");
                staged = Path.Combine(Path.GetTempPath(), $"TgWsProxy-rollback-{Guid.NewGuid():N}.exe");
                File.Copy(executable + ".old", staged);
            }
            else if (request.Action is "install" or "update" or "reinstall")
            {
                var installedVersion = proxy.GetInstalledVersion(executable);
                var release = await proxy.GetReleaseInfoAsync(installedVersion, token);
                if (string.IsNullOrWhiteSpace(release.DownloadUrl))
                    throw new InvalidOperationException("Подходящий релиз TG WS Proxy для Windows не найден.");
                if (request.Action == "update" && (executable is null || !release.IsUpdateAvailable) ||
                    request.Action == "reinstall" && release.LatestVersion != installedVersion)
                    throw new InvalidOperationException("Выбранное действие не соответствует доступной версии TG WS Proxy.");
                staged = await proxy.DownloadReleaseAsync(release.DownloadUrl, release.LatestVersion, token);
                _telegramAvailable = release;
            }
            else
            {
                throw new ArgumentException("Недопустимое действие TG WS Proxy.");
            }
            var target = proxy.GetInstallTargetPath(executable);
            try
            {
                ValidatePortableExecutable(staged);
                if (executable is not null && proxy.IsRunning(executable))
                    throw new InvalidOperationException("Перед заменой файла остановите TG WS Proxy.");
                await proxy.InstallDownloadedReleaseAsync(staged, target, token);
                executable = target;
            }
            finally
            {
                if (File.Exists(staged)) File.Delete(staged);
            }
        }
        ValidatePortableExecutable(executable);
        _settings.LastTgWsProxyExecutablePath = executable;
        settingsService.SaveMigrated(_settings);
        Log("Компонент TG WS Proxy подключён.");
    }

    private static void ValidatePortableExecutable(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 64 || reader.ReadUInt16() != 0x5A4D)
            throw new InvalidDataException("Выбранный файл не является Windows EXE.");
        stream.Position = 0x3c;
        var peOffset = reader.ReadInt32();
        if (peOffset < 64 || peOffset > stream.Length - 6)
            throw new InvalidDataException("Заголовок EXE повреждён.");
        stream.Position = peOffset;
        if (reader.ReadUInt32() != 0x00004550)
            throw new InvalidDataException("Заголовок EXE повреждён.");
        var expected = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            ? 0xAA64 : 0x8664;
        if (reader.ReadUInt16() != expected)
            throw new InvalidDataException("Архитектура EXE не соответствует системе.");
    }

    private void SaveTelegram(TelegramSettings update)
    {
        var (proxy, executable) = FindTelegram();
        if (string.IsNullOrWhiteSpace(update.Host) || Uri.CheckHostName(update.Host) == UriHostNameType.Unknown ||
            update.Secret?.Length != 32 || !update.Secret.All(Uri.IsHexDigit))
            throw new ArgumentException("Укажите допустимый хост и 32 шестнадцатеричных символа Secret.");
        var config = proxy.ReadConfig(migrate: false);
        config.Host = update.Host;
        config.Port = ParseInteger(update.Port, 1, 65535);
        config.Secret = update.Secret;
        config.DcIpRules = (update.Datacenters ?? string.Empty).Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (config.DcIpRules.Count > 64 || config.DcIpRules.Any(value => !IsDcRule(value)))
            throw new ArgumentException("Правила датацентров должны иметь формат DC:IP.");
        config.EnableCfProxy = update.Cloudflare;
        config.UserCfProxyDomains = ParseDomainList(update.Domains);
        config.WorkerDomains = ParseDomainList(update.Worker);
        config.UserCfProxyDomainEnabled = update.DomainsEnabled ?? config.UserCfProxyDomainEnabled;
        config.WorkerEnabled = update.WorkerEnabled ?? config.WorkerEnabled;
        config.Http2Enabled = update.Http2;
        config.DisableTls = update.NoSecure;
        config.ForceTestDc = update.ForceTestDc;
        config.VerboseLogging = update.Verbose;
        config.BufferKilobytes = ParseInteger(update.Buffer, 1, 65536);
        config.PoolSize = ParseInteger(update.Pool, 0, 100);
        config.LogMaxMegabytes = ParseInteger(update.LogSize, 1, 1000);
        config.AutoStart = update.Autostart;
        proxy.SaveConfig(config);
        if (proxy.IsAutoStartEnabled(executable) != update.Autostart)
            proxy.SetAutoStartEnabled(executable, update.Autostart);
        _settings.TgWsProxyAutoCheckUpdatesEnabled = update.CheckUpdates;
        settingsService.SaveMigrated(_settings);
        Log("Настройки TG WS Proxy сохранены.");
    }

    private async Task ToggleTelegramAsync(TelegramAction request, CancellationToken token)
    {
        if (request.Action is not ("start" or "stop" or "restart"))
            throw new ArgumentException("Недопустимое действие TG WS Proxy.");
        var (proxy, executable) = FindTelegram();
        if (request.Action is "stop" or "restart")
        {
            if (proxy.IsRunning(executable) && !proxy.Stop(executable))
                throw new InvalidOperationException("TG WS Proxy не остановился.");
        }
        if (request.Action is "start" or "restart")
        {
            if (!proxy.IsRunning(executable)) proxy.Start(executable);
            await Task.Delay(TimeSpan.FromMilliseconds(800), token);
            if (!proxy.IsRunning(executable)) throw new InvalidOperationException("TG WS Proxy не подтвердил запуск.");
        }
        Log(request.Action == "stop" ? "TG WS Proxy остановлен." : "TG WS Proxy запущен.");
    }

    private (TgWsProxyService Proxy, string Executable) FindTelegram()
    {
        EnsureLiveOperation();
        var proxy = new TgWsProxyService();
        var path = proxy.ResolveExecutablePath(_settings.LastTgWsProxyExecutablePath)
            ?? throw new InvalidOperationException("TG WS Proxy не установлен.");
        proxy.SelectedExecutablePath = path;
        return (proxy, path);
    }

    private static List<string> ParseDomainList(string? text)
    {
        var domains = TgWsProxyService.ParseDomains(text);
        if (domains.Count > 64 || domains.Any(domain => Uri.CheckHostName(domain) != UriHostNameType.Dns))
            throw new ArgumentException("Укажите имена доменов без URL и портов.");
        return domains;
    }

    private static int ParseInteger(string? text, int min, int max)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new ArgumentException($"Значение должно быть в диапазоне от {min} до {max}.");
        return value;
    }

    private static bool IsDcRule(string value)
    {
        var colon = value.IndexOf(':');
        return colon > 0 && int.TryParse(value[..colon], out _) && IPAddress.TryParse(value[(colon + 1)..], out _);
    }

    private sealed record TelegramAction([property: JsonRequired] string Action);
    private sealed record ComponentChange([property: JsonRequired] string Id, [property: JsonRequired] string Action, string? Path);
    private sealed record TelegramSettings(
        [property: JsonRequired] string Host, [property: JsonRequired] string Port, [property: JsonRequired] string Secret,
        [property: JsonRequired] string Datacenters, [property: JsonRequired] bool Autostart,
        [property: JsonRequired] bool Cloudflare, [property: JsonRequired] string Domains, [property: JsonRequired] string Worker,
        [property: JsonRequired] bool Http2, [property: JsonRequired] bool NoSecure, [property: JsonRequired] bool Verbose,
        [property: JsonRequired] string Buffer, [property: JsonRequired] string Pool, [property: JsonRequired] string LogSize,
        [property: JsonRequired] bool ForceTestDc, [property: JsonRequired] bool CheckUpdates,
        bool? DomainsEnabled, bool? WorkerEnabled);
}
