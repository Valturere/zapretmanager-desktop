using ZapretManager.Models;

namespace ZapretManager.Services;

public sealed class IpSetService
{
    private const string DisabledSentinel = "203.0.113.113/32";

    public string GetModeValue(ZapretInstallation installation)
    {
        var listFile = GetListFilePath(installation);
        if (!File.Exists(listFile))
        {
            return "any";
        }

        // Stream at most 2 non-empty lines instead of loading a 33,000+ line IPSet into memory on every Snapshot!
        string? first = null;
        var count = 0;
        foreach (var raw in File.ReadLines(listFile))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;
            count++;
            if (count == 1)
            {
                first = trimmed;
            }
            else
            {
                return "loaded";
            }
        }

        if (count == 0)
        {
            return "any";
        }

        return string.Equals(first, DisabledSentinel, StringComparison.OrdinalIgnoreCase)
            ? "none"
            : "loaded";
    }

    public string GetModeLabel(ZapretInstallation installation)
    {
        return GetModeValue(installation) switch
        {
            "loaded" => "IPSet: по списку",
            "none" => "IPSet: выключен",
            _ => "IPSet: все IP"
        };
    }

    public void SetMode(ZapretInstallation installation, string targetMode)
    {
        if (TcpProbeIpSetScope.HasPending(installation))
            throw new InvalidOperationException("Сначала восстановите список IPSet после проверки.");
        var listFile = GetListFilePath(installation);
        var backupFile = listFile + ".backup";
        Directory.CreateDirectory(Path.GetDirectoryName(listFile)!);

        var currentMode = GetModeValue(installation);
        if (string.Equals(currentMode, targetMode, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        switch (targetMode)
        {
            case "loaded":
                SwitchToLoadedMode(listFile, backupFile);
                break;

            case "none":
                SwitchToDisabledMode(listFile, backupFile, currentMode);
                break;

            default:
                SwitchToAnyMode(listFile, backupFile, currentMode);
                break;
        }
    }

    private static string GetListFilePath(ZapretInstallation installation)
    {
        return Path.Combine(installation.ListsPath, "ipset-all.txt");
    }

    private static void SwitchToLoadedMode(string listFile, string backupFile)
    {
        if (!File.Exists(backupFile))
        {
            throw new InvalidOperationException("Нет сохранённого списка IPSet. Сначала обновите список или переключите режим после загрузки списка.");
        }

        if (File.Exists(listFile))
        {
            File.Delete(listFile);
        }

        File.Move(backupFile, listFile);
    }

    private static void SwitchToDisabledMode(string listFile, string backupFile, string currentMode)
    {
        if (string.Equals(currentMode, "loaded", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(backupFile))
            {
                File.Delete(backupFile);
            }

            if (File.Exists(listFile))
            {
                File.Move(listFile, backupFile);
            }
        }

        File.WriteAllText(listFile, DisabledSentinel + Environment.NewLine);
    }

    private static void SwitchToAnyMode(string listFile, string backupFile, string currentMode)
    {
        if (string.Equals(currentMode, "loaded", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(backupFile))
            {
                File.Delete(backupFile);
            }

            if (File.Exists(listFile))
            {
                File.Move(listFile, backupFile);
            }
        }

        File.WriteAllText(listFile, string.Empty);
    }
}
