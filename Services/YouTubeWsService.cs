using System.Text;
using ZapretManager.Models;

namespace ZapretManager.Services;

internal sealed class YouTubeWsService
{
    internal const string RelativePath = @"utils\youtube_ws.enabled";
    public const string DefaultMode = "ws-disorder";

    public string? GetMode(ZapretInstallation installation)
    {
        if (!installation.Engine.SupportsYouTubeWs) return null;
        var path = Path.Combine(installation.RootPath, RelativePath);
        return File.Exists(path) ? Parse(File.ReadLines(path)) : DefaultMode;
    }

    public void SetMode(ZapretInstallation installation, string mode)
    {
        if (!installation.Engine.SupportsYouTubeWs)
            throw new InvalidOperationException("Сборка не поддерживает YouTube WS.");
        if (!IsValid(mode))
            throw new ArgumentException("Недопустимый режим YouTube WS.");

        AtomicFile.Write(Path.Combine(installation.RootPath, RelativePath), Encoding.ASCII.GetBytes($"mode={mode}\r\n"));
    }

    internal static string Parse(IEnumerable<string> lines)
    {
        var entry = lines.LastOrDefault(line => line.StartsWith("mode=", StringComparison.OrdinalIgnoreCase));
        var mode = entry?[5..].Trim().ToLowerInvariant();
        return IsValid(mode) ? mode! : "disabled";
    }

    internal static bool IsValid(string? mode) => mode is "disabled" or "ws-fake" or "ws-disorder" or "ws-disorder2";
}
