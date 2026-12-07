namespace ZapretManager.Models;

public sealed record ZapretEngine(string ExecutablePath, string? LuaPath, bool SupportsAdvancedGameFilter, bool SupportsYouTubeWs)
{
    public const string FirstGenerationExecutable = "winws.exe";
    public const string SecondGenerationExecutable = "winws2.exe";

    public string ExecutableName => Path.GetFileName(ExecutablePath);
    public string ProcessName => Path.GetFileNameWithoutExtension(ExecutablePath);
    public int Generation => LuaPath is null ? 1 : 2;
}
