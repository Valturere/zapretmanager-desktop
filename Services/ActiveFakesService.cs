namespace ZapretManager.Services;

public sealed class ActiveFakesService
{
    public const string Discord = "ACTIVE_DISCORD_UDP.bin";
    public const string Game = "ACTIVE_GAME_UDP.bin";

    public IReadOnlyList<string> GetCandidates(string root)
    {
        var bin = Path.Combine(root, "bin");
        if (!Directory.Exists(bin)) return [];
        RejectLink(bin);
        return Directory.EnumerateFiles(bin, "*.bin")
            .Where(path => !Path.GetFileName(path).StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase))
            .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            .Select(Path.GetFileName).Cast<string>().Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public string? Detect(string root, string activeName)
    {
        var active = ActivePath(root, activeName);
        if (!File.Exists(active)) return null;
        return GetCandidates(root).FirstOrDefault(name =>
            UpstreamDefaultsService.HashesEqual(active, Path.Combine(root, "bin", name)));
    }

    public void Apply(string root, string activeName, string sourceName)
    {
        if (activeName == Discord) ApplySelection(root, sourceName, null);
        else if (activeName == Game) ApplySelection(root, null, sourceName);
        else throw new ArgumentException("Неизвестный ACTIVE-файл.", nameof(activeName));
    }

    public void ApplySelection(string root, string? discord, string? game)
    {
        var changes = new List<(string Path, byte[] Bytes)>();
        foreach (var (name, sourceName) in new[] { (Discord, discord), (Game, game) })
        {
            if (sourceName is null) continue;
            var target = ActivePath(root, name);
            if (Path.GetFileName(sourceName) != sourceName || !GetCandidates(root).Contains(sourceName, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("Выберите исходный .bin из папки bin установленного zapret.");
            var source = Path.Combine(root, "bin", sourceName);
            RejectLink(source);
            var bytes = File.ReadAllBytes(source);
            if (bytes.Length == 0) throw new InvalidDataException("Выбранный fake-файл пуст.");
            changes.Add((target, bytes));
        }
        WriteChanges(changes);
    }

    public void RestoreDefaults(string root)
    {
        var files = new[] { Discord, Game }.Select(name => (Name: name,
            Default: UpstreamDefaultsService.GetDefaultPath(root, Path.Combine("bin", name)))).ToArray();
        if (files.Any(file => !File.Exists(file.Default)))
            throw new InvalidOperationException("Стандартные фейки этой версии недоступны. Проверьте соединение или обновите zapret.");
        WriteChanges(files.Select(file => (ActivePath(root, file.Name), File.ReadAllBytes(file.Default))).ToList());
    }

    private static void WriteChanges(List<(string Path, byte[] Bytes)> changes)
    {
        var originals = changes.ToDictionary(change => change.Path,
            change => File.Exists(change.Path) ? File.ReadAllBytes(change.Path) : null);
        var written = new List<string>();
        try
        {
            foreach (var change in changes)
            {
                AtomicFile.Write(change.Path, change.Bytes);
                written.Add(change.Path);
            }
        }
        catch (Exception failure)
        {
            foreach (var path in written.AsEnumerable().Reverse())
            {
                try
                {
                    if (originals[path] is { } bytes) AtomicFile.Write(path, bytes);
                    else File.Delete(path);
                }
                catch (Exception recoveryFailure)
                {
                    throw new AggregateException("Не удалось полностью восстановить фейки после ошибки. Проверьте текущие файлы.", failure, recoveryFailure);
                }
            }
            throw;
        }
    }

    private static string ActivePath(string root, string name)
    {
        if (name != Discord && name != Game) throw new ArgumentException("Неизвестный ACTIVE-файл.", nameof(name));
        RejectLink(root);
        var bin = Path.Combine(root, "bin");
        RejectLink(bin);
        var path = Path.Combine(bin, name);
        if (File.Exists(path)) RejectLink(path);
        return path;
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Для изменения фейков используйте обычную папку bin и файлы, без ссылок и junction.");
    }
}
