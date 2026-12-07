using System.Diagnostics;
using System.Text.Json;
using ZapretManager.Models;

namespace ZapretManager.Services;

internal sealed class TcpProbeIpSetScope : IDisposable
{
    private const string MarkerName = "zapretmanager-tcp-ipset.recovery.json";
    private readonly ZapretInstallation _installation;
    private readonly Recovery _recovery;

    private TcpProbeIpSetScope(ZapretInstallation installation, Recovery recovery)
    {
        _installation = installation;
        _recovery = recovery;
    }

    public static TcpProbeIpSetScope? Begin(ZapretInstallation installation)
    {
        Recover(installation);
        var path = ListPath(installation);
        if (!File.Exists(path) || new IpSetService().GetModeValue(installation) == "any") return null;

        using var owner = Process.GetCurrentProcess();
        var recovery = new Recovery(installation.RootPath, installation.Version,
            owner.Id, owner.StartTime.ToUniversalTime().Ticks, File.ReadAllBytes(path));
        var marker = Marker(installation);
        Directory.CreateDirectory(installation.UtilsPath);
        using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, recovery);
            stream.Flush(flushToDisk: true);
        }
        try
        {
            if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(recovery.Content))
            {
                throw new InvalidOperationException("Список IPSet изменился перед тестом. Сохранена резервная копия.");
            }
            AtomicFile.Write(path, []);
            return new TcpProbeIpSetScope(installation, recovery);
        }
        catch
        {
            Restore(installation, recovery);
            throw;
        }
    }

    public static bool HasPending(ZapretInstallation installation) => File.Exists(Marker(installation));

    public static void Recover(ZapretInstallation installation)
    {
        var marker = Marker(installation);
        if (!File.Exists(marker)) return;
        var recovery = JsonSerializer.Deserialize<Recovery>(File.ReadAllBytes(marker))
            ?? throw new InvalidDataException("Файл восстановления IPSet повреждён.");
        if (OwnerAlive(recovery))
            throw new InvalidOperationException("Другой экземпляр менеджера использует временный список IPSet.");
        Restore(installation, recovery);
    }

    private static void Restore(ZapretInstallation installation, Recovery recovery)
    {
        if (!string.Equals(recovery.Root, installation.RootPath, StringComparison.OrdinalIgnoreCase) ||
            recovery.Version != installation.Version || recovery.Content is null)
            throw new InvalidDataException("Резервная копия IPSet относится к другой установке.");

        var path = ListPath(installation);
        if (!File.Exists(path))
            throw new InvalidOperationException("Список IPSet был удалён во время проверки. Резервная копия сохранена.");
        var current = File.ReadAllBytes(path);
        if (current.Length == 0)
        {
            AtomicFile.Write(path, recovery.Content);
        }
        else if (!current.AsSpan().SequenceEqual(recovery.Content))
        {
            throw new InvalidOperationException("Список IPSet изменён другим процессом. Резервная копия сохранена.");
        }
        File.Delete(Marker(installation));
    }

    private static bool OwnerAlive(Recovery recovery)
    {
        try
        {
            using var owner = Process.GetProcessById(recovery.OwnerPid);
            return !owner.HasExited && owner.StartTime.ToUniversalTime().Ticks == recovery.OwnerStartTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static string ListPath(ZapretInstallation installation) => Path.Combine(installation.ListsPath, "ipset-all.txt");
    private static string Marker(ZapretInstallation installation) => Path.Combine(installation.UtilsPath, MarkerName);

    public void Dispose() => Restore(_installation, _recovery);

    private sealed record Recovery(string Root, string Version, int OwnerPid, long OwnerStartTicks, byte[] Content);
}
