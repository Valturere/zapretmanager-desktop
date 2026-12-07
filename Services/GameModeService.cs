using System.Globalization;
using System.Text;
using ZapretManager.Models;

namespace ZapretManager.Services;

public sealed class GameModeService
{
    internal const string RelativePath = @"utils\game_filter.enabled";
    public const string DefaultPorts = "1024-65535";

    public sealed record Settings(string Mode, string Tcp, string Udp);

    public string GetModeLabel(ZapretInstallation installation)
    {
        return GetModeValue(installation) switch
        {
            "all" => "TCP + UDP (обычно)",
            "tcp" => "Только TCP",
            "udp" => "Только UDP",
            _ => "Выключен"
        };
    }

    public string GetModeValue(ZapretInstallation installation) => Read(installation).Mode;

    public Settings Read(ZapretInstallation installation)
    {
        var flag = Path.Combine(installation.RootPath, RelativePath);
        return File.Exists(flag)
            ? Parse(File.ReadLines(flag), installation.Engine.SupportsAdvancedGameFilter)
            : new Settings("disabled", DefaultPorts, DefaultPorts);
    }

    internal static Settings Parse(IEnumerable<string> lines, bool advanced)
    {
        var mode = "disabled";
        var tcp = DefaultPorts;
        var udp = DefaultPorts;
        foreach (var line in lines)
        {
            var fields = line.Trim().ToLowerInvariant().Split('=', 2);
            if (fields.Length == 1 && IsMode(fields[0]))
            {
                mode = fields[0];
            }
            else if (advanced && fields.Length == 2)
            {
                if (fields[0] == "mode") mode = IsMode(fields[1]) ? fields[1] : "disabled";
                if (fields[0] == "tcp" && NormalizePorts(fields[1]) is { } validTcp) tcp = validTcp;
                if (fields[0] == "udp" && NormalizePorts(fields[1]) is { } validUdp) udp = validUdp;
            }
        }
        return new Settings(mode, tcp, udp);
    }

    public void SetMode(ZapretInstallation installation, string modeValue)
        => Save(installation, Read(installation) with { Mode = modeValue });

    public void Save(ZapretInstallation installation, Settings settings)
    {
        if (!IsMode(settings.Mode) || NormalizePorts(settings.Tcp) is not { } tcp || NormalizePorts(settings.Udp) is not { } udp)
            throw new ArgumentException("Введите корректные порты и режим GameFilter.");

        var flag = Path.Combine(installation.RootPath, RelativePath);
        if (!installation.Engine.SupportsAdvancedGameFilter)
        {
            if (tcp != DefaultPorts || udp != DefaultPorts)
                throw new InvalidOperationException("Сборка не поддерживает пользовательские диапазоны GameFilter.");
            if (settings.Mode == "disabled")
            {
                if (File.Exists(flag)) File.Delete(flag);
                return;
            }
            AtomicFile.Write(flag, Encoding.ASCII.GetBytes(settings.Mode + "\r\n"));
            return;
        }

        AtomicFile.Write(flag, Encoding.ASCII.GetBytes($"mode={settings.Mode}\r\ntcp={tcp}\r\nudp={udp}\r\n"));
    }

    internal static string? NormalizePorts(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 1024) return null;
        var items = new List<string>();
        foreach (var part in value.Split(','))
        {
            var bounds = part.Trim().Replace('–', '-').Split('-');
            if (bounds.Length > 2 || !TryPort(bounds[0], out var first)) return null;
            if (bounds.Length == 1)
            {
                items.Add(first.ToString(CultureInfo.InvariantCulture));
                continue;
            }

            if (!TryPort(bounds[1], out var last) || last < first) return null;
            items.Add($"{first}-{last}");
        }
        return string.Join(',', items);
    }

    private static bool TryPort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    private static bool IsMode(string? mode) => mode is "disabled" or "all" or "tcp" or "udp";
}
