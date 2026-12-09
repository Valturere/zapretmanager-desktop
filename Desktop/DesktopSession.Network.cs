using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using ZapretManager.Models;
using ZapretManager.Services;

namespace ZapretManager.Desktop;

internal sealed partial class DesktopSession
{
    internal const int MaxInlineEditorBytes = 8 * 1024 * 1024;
    internal const int ListChunkChars = 128 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly object _listSessionGate = new();
    private ListReadCache? _activeListRead;
    private ListSaveBuffer? _activeListSave;

    private readonly DnsService _dns = new();
    private readonly GameModeService _gameFilter = new();
    private readonly IpSetService _ipSet = new();
    private readonly YouTubeWsService _youtube = new();
    private readonly ActiveFakesService _fakes = new();
    private readonly RepositoryMaintenanceService _maintenance = new();
    private string[] _fakeCandidates = [];
    private string _discordFake = "";
    private string _gameFake = "";

    private NetworkSettings ReadNetwork()
    {
        var installation = _installation;
        var game = installation is null
            ? new GameModeService.Settings("disabled", GameModeService.DefaultPorts, GameModeService.DefaultPorts)
            : _gameFilter.Read(installation);
        var youtube = installation is null ? null : _youtube.GetMode(installation);
        var ipset = installation is null ? null : _ipSet.GetModeValue(installation);
        return new NetworkSettings(
            _settings.PreferredDnsProfileKey,
            _settings.CustomDnsPrimary ?? "",
            _settings.CustomDnsSecondary ?? "",
            _settings.DnsOverHttpsEnabled,
            _settings.CustomDnsDohTemplate ?? "",
            ipset switch { "loaded" => "loaded", "any" => "all", _ => "off" },
            _settings.AutoUpdateIpSetOnStartupEnabled,
            game.Mode == "disabled" ? "off" : game.Mode,
            game.Tcp,
            game.Udp,
            youtube is null or "disabled" ? "off" : youtube[3..],
            _discordFake,
            _gameFake);
    }

    private async Task<object?> SaveNetworkAsync(NetworkSettings update, CancellationToken token)
    {
        EnsureLiveOperation();
        _ = settingsService.LoadForMigration();
        var current = ReadNetwork();
        if (current == update) return new { restartRequired = false };

        var dnsChanged = (current.Dns, current.Primary, current.Secondary, current.Doh, current.DohUrl) !=
            (update.Dns, update.Primary, update.Secondary, update.Doh, update.DohUrl);
        if (dnsChanged) ValidateDns(update);

        var mode = update.Game == "off" ? "disabled" : update.Game;
        var youtubeMode = update.Youtube == "off" ? "disabled" : $"ws-{update.Youtube}";
        var gameChanged = (current.Game, current.TcpPorts, current.UdpPorts) != (update.Game, update.TcpPorts, update.UdpPorts);
        var youtubeChanged = current.Youtube != update.Youtube;
        var ipSetChanged = current.Ipset != update.Ipset;
        var discordFakeChanged = current.DiscordFake != update.DiscordFake;
        var gameFakeChanged = current.GameFake != update.GameFake;
        var requiresKernelRestart = gameChanged || youtubeChanged || ipSetChanged || discordFakeChanged || gameFakeChanged;

        var backups = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        if (requiresKernelRestart)
        {
            EnsureNoBlockedFlowsealRecovery();
            var installation = RequireInstallation();
            EnsureNoIpSetTransaction(installation);
            if (youtubeChanged && (!installation.Engine.SupportsYouTubeWs || !YouTubeWsService.IsValid(youtubeMode)))
                throw new ArgumentException("Выбранный режим YouTube WS не поддерживается.");
            if (ipSetChanged && update.Ipset is not ("all" or "loaded" or "off"))
                throw new ArgumentException("Недопустимый режим IPSet.");
            if (gameChanged) SaveOriginal(backups, Path.Combine(installation.RootPath, GameModeService.RelativePath));
            if (youtubeChanged) SaveOriginal(backups, Path.Combine(installation.RootPath, YouTubeWsService.RelativePath));
            if (discordFakeChanged) SaveOriginal(backups, Path.Combine(installation.BinPath, ActiveFakesService.Discord));
            if (gameFakeChanged) SaveOriginal(backups, Path.Combine(installation.BinPath, ActiveFakesService.Game));
            if (ipSetChanged)
            {
                var path = Path.Combine(installation.ListsPath, "ipset-all.txt");
                SaveOriginal(backups, path);
                SaveOriginal(backups, path + ".backup");
            }
        }

        var dnsApplied = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (_installation is { } installation)
            {
                if (gameChanged) _gameFilter.Save(installation, new GameModeService.Settings(mode, update.TcpPorts, update.UdpPorts));
                if (youtubeChanged) _youtube.SetMode(installation, youtubeMode);
                if (ipSetChanged) _ipSet.SetMode(installation, update.Ipset switch { "off" => "none", "all" => "any", _ => "loaded" });
                if (discordFakeChanged || gameFakeChanged)
                    _fakes.ApplySelection(installation.RootPath, discordFakeChanged ? update.DiscordFake : null,
                        gameFakeChanged ? update.GameFake : null);
            }

            if (dnsChanged)
            {
                await _dns.ApplyProfileAsync(update.Dns, update.Primary, update.Secondary, update.Doh, update.DohUrl);
                dnsApplied = true;
            }

            UpdateSettings(saved =>
            {
                saved.PreferredDnsProfileKey = update.Dns;
                saved.CustomDnsPrimary = update.Primary;
                saved.CustomDnsSecondary = update.Secondary;
                saved.DnsOverHttpsEnabled = update.Doh && update.Dns != DnsService.SystemProfileKey;
                saved.CustomDnsDohTemplate = update.DohUrl;
                saved.AutoUpdateIpSetOnStartupEnabled = update.AutoIpSet;
            });
        }
        catch (Exception ex)
        {
            foreach (var (path, original) in backups)
            {
                try
                {
                    if (original is not null) AtomicFile.Write(path, original);
                    else if (File.Exists(path)) File.Delete(path);
                }
                catch
                {
                }
            }

            if (dnsApplied && !DnsService.IsRemovedLegacyProfileKey(current.Dns))
            {
                try
                {
                    await _dns.ApplyProfileAsync(current.Dns, current.Primary, current.Secondary, current.Doh, current.DohUrl);
                }
                catch (Exception dnsRollbackEx)
                {
                    throw new InvalidOperationException(
                        "Настройки не сохранились, и не удалось автоматически вернуть прежний системный DNS. Проверьте DNS вручную.",
                        new AggregateException(ex, dnsRollbackEx));
                }
            }

            throw;
        }

        if (discordFakeChanged || gameFakeChanged) RefreshFakes();
        ReadRuntime();
        var isRunning = _installation is not null && (_running > 0 || (OwnsService(_installation, _service) && _service.IsRunning));
        var restartNeeded = requiresKernelRestart && isRunning;
        if (restartNeeded) _networkRestartRequired = true;
        Log(restartNeeded
            ? "Настройки сети сохранены. Для применения требуется перезапуск активного профиля."
            : "Настройки сети сохранены.");
        return new { restartRequired = restartNeeded };
    }

    private void ValidateDns(NetworkSettings update)
    {
        if (update.Dns is null || update.Primary is null || update.Secondary is null || update.DohUrl is null ||
            update.Primary.Length > 80 || update.Secondary.Length > 80 || update.DohUrl.Length > 512 ||
            update.Primary.Length != 0 && !ListValidator.IsStrictIpAddress(update.Primary, out _) ||
            update.Secondary.Length != 0 && !ListValidator.IsStrictIpAddress(update.Secondary, out _) ||
            update.DohUrl.Length != 0 && (!Uri.TryCreate(update.DohUrl, UriKind.Absolute, out var doh) || doh.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Проверьте адреса DNS и HTTPS URL для DoH.");
        if (_dns.GetPresetDefinitions(update.Primary, update.Secondary, update.DohUrl)
            .All(profile => profile.Key != update.Dns))
            throw new ArgumentException("Недопустимый профиль DNS.");
    }

    private static void SaveOriginal(Dictionary<string, byte[]?> backups, string path)
    {
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Символьная ссылка не поддерживается для изменяемого списка или файла.");
        backups[path] = File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private async Task<object?> MaintainAsync(string tool, CancellationToken token)
    {
        EnsureLiveOperation();
        var restartCandidate = false;
        switch (tool)
        {
            case "hosts":
                await _maintenance.UpdateHostsFileAsync(token);
                Log("Управляемый блок файла hosts обновлён.");
                break;
            case "discord":
                Log($"Очистка Discord завершена. Удалено каталогов кэша: {new DiscordCacheService().Clear()}.");
                break;
            case "restoreIpSet":
            case "ipset":
            {
                EnsureNoBlockedFlowsealRecovery();
                var installation = RequireInstallation();
                EnsureNoIpSetTransaction(installation);
                await _maintenance.UpdateIpSetListAsync(installation, token);
                Log("Список IPSet обновлён из Flowseal.");
                restartCandidate = true;
                break;
            }
            case "restoreFakes":
            {
                EnsureNoBlockedFlowsealRecovery();
                var root = RequireInstallation();
                EnsureNoIpSetTransaction(root);
                await new UpstreamDefaultsService().EnsureAsync(root.RootPath, root.Version, token);
                _fakes.RestoreDefaults(root.RootPath);
                RefreshFakes();
                Log("Стандартные Active Fakes восстановлены.");
                restartCandidate = true;
                break;
            }
            case "fixTcpTimestamps":
            {
                var ok = await new DiagnosticsService().EnableTcpTimestampsAsync(token);
                if (!ok) throw new InvalidOperationException("Не удалось включить TCP timestamps.");
                Log("TCP timestamps включены.");
                PushNotice("TCP timestamps включены.", "ok");
                await RunDiagnosticsAsync(token);
                break;
            }
            case "removeStaleWinDivert":
            {
                var ok = await new DiagnosticsService().RemoveStaleWinDivertAsync(_installation, token);
                if (!ok) throw new InvalidOperationException("Не удалось удалить остаточный драйвер WinDivert (возможно, он используется другим приложением или не относится к этой сборке).");
                Log("Остаточный драйвер WinDivert удалён.");
                PushNotice("Остаточный драйвер WinDivert удалён.", "ok");
                await RunDiagnosticsAsync(token);
                break;
            }
            case "removeConflictingServices":
            {
                var services = _lastDiagnosticsReport?.ConflictingServices ?? [];
                if (services.Count == 0)
                {
                    PushNotice("Конфликтующие bypass-службы не найдены.", "muted");
                    break;
                }

                var removed = await new DiagnosticsService().RemoveConflictingServicesAsync(services, token);
                if (removed.Count == 0)
                {
                    throw new InvalidOperationException("Не удалось удалить конфликтующие bypass-службы.");
                }

                Log($"Удалены конфликтующие службы: {string.Join(", ", removed)}.");
                PushNotice($"Удалены службы: {string.Join(", ", removed)}.", "ok");
                await RunDiagnosticsAsync(token);
                break;
            }
            case "recoverIpSet":
            {
                var installation = RequireInstallation();
                TcpProbeIpSetScope.Recover(installation);
                Log("Список IPSet восстановлен из резервной копии.");
                PushNotice("Список IPSet успешно восстановлен.", "ok");
                await RunDiagnosticsAsync(token);
                break;
            }
            default:
                throw new ArgumentException("Недопустимая операция обслуживания.");
        }

        ReadRuntime();
        var isRunning = _installation is not null && (_running > 0 || (OwnsService(_installation, _service) && _service.IsRunning));
        var restartRequired = restartCandidate && isRunning;
        if (restartRequired) _networkRestartRequired = true;
        return new { restartRequired };
    }

    private void RefreshFakes()
    {
        var installation = _installation;
        _fakeCandidates = installation is null ? [] : _fakes.GetCandidates(installation.RootPath).ToArray();
        _discordFake = installation is null ? "" : _fakes.Detect(installation.RootPath, ActiveFakesService.Discord) ?? "";
        _gameFake = installation is null ? "" : _fakes.Detect(installation.RootPath, ActiveFakesService.Game) ?? "";
    }

    private static void EnsureNoIpSetTransaction(ZapretInstallation installation)
    {
        if (TcpProbeIpSetScope.HasPending(installation))
            throw new InvalidOperationException("Сначала восстановите список IPSet после предыдущей проверки.");
    }

    private string ReadEditableList(string id)
    {
        var path = ResolveVerifiedListPath(id);
        var file = new FileInfo(path);
        if (!file.Exists) return "";
        if (file.Length > MaxInlineEditorBytes || StorageCleanupService.IsReparsePoint(file.FullName))
            throw new InvalidOperationException("Файл слишком велик для прямой загрузки. Откройте его через встроенный редактор или Блокнот.");
        var rawBytes = File.ReadAllBytes(file.FullName);
        if (!TryDecodeStrictUtf8List(rawBytes, out var text, out _, out _, out var encodingLabel))
        {
            throw new InvalidOperationException($"Кодировка файла ({encodingLabel}) не поддерживается встроенным редактором. Откройте файл в Блокноте.");
        }
        return text;
    }

    internal object OpenEditableList(string id)
    {
        var path = ResolveVerifiedListPath(id);
        if (id == "ipset" && _installation is not null)
        {
            EnsureNoBlockedFlowsealRecovery();
            EnsureNoIpSetTransaction(_installation);
        }

        var file = new FileInfo(path);
        if (!file.Exists)
        {
            const string emptyRevision = "EMPTY";
            lock (_listSessionGate)
            {
                _activeListRead = new ListReadCache(id, path, emptyRevision, "", HasBom: false, LineEnding: "\r\n");
            }

            return new
            {
                supported = true,
                tooLarge = false,
                revision = emptyRevision,
                byteLength = 0L,
                encoding = "UTF-8",
                lineEnding = "CRLF",
                totalChars = 0,
                chunk = "",
                nextOffset = (int?)null,
                maxBytes = MaxInlineEditorBytes
            };
        }

        if (StorageCleanupService.IsReparsePoint(file.FullName))
        {
            throw new InvalidOperationException("Символьные ссылки и junction не допускаются для редактирования списков.");
        }

        if (file.Length > MaxInlineEditorBytes)
        {
            return new
            {
                supported = false,
                tooLarge = true,
                revision = "",
                byteLength = file.Length,
                encoding = DetectFileEncodingLabel(file.FullName),
                lineEnding = "CRLF",
                totalChars = 0,
                chunk = "",
                nextOffset = (int?)null,
                maxBytes = MaxInlineEditorBytes,
                message = $"Файл занимает {FormatByteSize(file.Length)} и превышает предел встроенного редактора ({FormatByteSize(MaxInlineEditorBytes)}). Откройте его в Блокноте."
            };
        }

        var rawBytes = File.ReadAllBytes(file.FullName);
        if (!TryDecodeStrictUtf8List(rawBytes, out var text, out var hasBom, out var lineEnding, out var encodingLabel))
        {
            return new
            {
                supported = false,
                tooLarge = false,
                unsupportedEncoding = true,
                revision = "",
                byteLength = rawBytes.LongLength,
                encoding = encodingLabel,
                lineEnding = "CRLF",
                totalChars = 0,
                chunk = "",
                nextOffset = (int?)null,
                maxBytes = MaxInlineEditorBytes,
                message = $"Кодировка файла ({encodingLabel}) не поддерживается встроенным редактором. Чтобы избежать повреждения символов, откройте файл в Блокноте."
            };
        }

        var revision = ComputeRevisionHex(rawBytes);

        lock (_listSessionGate)
        {
            _activeListRead = new ListReadCache(id, file.FullName, revision, text, hasBom, lineEnding);
        }

        var chunkLen = Math.Min(text.Length, ListChunkChars);
        var nextOffset = chunkLen < text.Length ? chunkLen : (int?)null;

        return new
        {
            supported = true,
            tooLarge = false,
            unsupportedEncoding = false,
            revision,
            byteLength = rawBytes.LongLength,
            encoding = encodingLabel,
            lineEnding = lineEnding == "\r\n" ? "CRLF" : "LF",
            totalChars = text.Length,
            chunk = text[..chunkLen],
            nextOffset,
            maxBytes = MaxInlineEditorBytes
        };
    }

    internal object ReadEditableListChunk(ListChunkReadRequest request)
    {
        if (request.Offset < 0) throw new ArgumentException("Некорректное смещение блока.");
        lock (_listSessionGate)
        {
            var cache = _activeListRead;
            if (cache is null ||
                !string.Equals(cache.Id, request.Id, StringComparison.Ordinal) ||
                !string.Equals(cache.Revision, request.Revision, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Сессия чтения списка устарела. Откройте файл повторно.");
            }

            if (request.Offset >= cache.Text.Length)
            {
                return new { chunk = "", nextOffset = (int?)null };
            }

            var len = Math.Min(cache.Text.Length - request.Offset, ListChunkChars);
            var next = request.Offset + len < cache.Text.Length ? request.Offset + len : (int?)null;
            return new { chunk = cache.Text.Substring(request.Offset, len), nextOffset = next };
        }
    }

    internal object CheckEditableListStatus(ListStatusRequest request)
    {
        var path = ResolveVerifiedListPath(request.Id);
        if (!File.Exists(path))
        {
            return new { externalChanged = !string.Equals(request.Revision, "EMPTY", StringComparison.Ordinal), byteLength = 0L };
        }

        var info = new FileInfo(path);
        if (StorageCleanupService.IsReparsePoint(info.FullName))
        {
            throw new InvalidOperationException("Символьная ссылка не допускается.");
        }

        if (info.Length > MaxInlineEditorBytes)
        {
            return new { externalChanged = true, byteLength = info.Length, tooLarge = true };
        }

        var currentRev = ComputeRevisionHex(File.ReadAllBytes(info.FullName));
        return new
        {
            externalChanged = !string.Equals(currentRev, request.Revision, StringComparison.Ordinal),
            byteLength = info.Length,
            tooLarge = false
        };
    }

    internal void OpenListInNotepad(string id)
    {
        var path = ResolveVerifiedListPath(id);
        if (id == "ipset" && _installation is not null)
        {
            EnsureNoBlockedFlowsealRecovery();
            EnsureNoIpSetTransaction(_installation);
            if (_runs.Values.Any(run => run.Status == "running"))
            {
                throw new InvalidOperationException("Во время активной проверки профилей внешнее редактирование IPSet запрещено.");
            }
        }

        if (!File.Exists(path))
        {
            if (id == "hosts")
            {
                throw new FileNotFoundException("Системный файл hosts не найден.", path);
            }

            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            AtomicFile.Write(path, []);
        }

        var notepadPath = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        var psi = new ProcessStartInfo
        {
            FileName = notepadPath,
            UseShellExecute = false
        };
        psi.ArgumentList.Add(path);
        Process.Start(psi)?.Dispose();
        Log($"Список «{id}» открыт в Блокноте.");
    }

    internal object BeginChunkedSaveList(ListSaveBeginRequest request)
    {
        EnsureLiveOperation();
        _ = ResolveVerifiedListPath(request.Id);
        if (request.TotalChars < 0 || request.TotalChars > MaxInlineEditorBytes)
        {
            throw new ArgumentException($"Размер текста превышает допустимый предел встроенного редактора ({FormatByteSize(MaxInlineEditorBytes)}).");
        }

        var token = Guid.NewGuid().ToString("N");
        lock (_listSessionGate)
        {
            _activeListSave = new ListSaveBuffer(token, request.Id, request.Revision, request.TotalChars, new StringBuilder(Math.Min(request.TotalChars, 256 * 1024)));
        }

        return new { token };
    }

    internal void AppendChunkedSaveList(ListSaveAppendRequest request)
    {
        if (request.Chunk is null || request.Chunk.Length > 256 * 1024)
        {
            throw new ArgumentException("Превышен размер блока передачи редактора.");
        }

        lock (_listSessionGate)
        {
            var buf = _activeListSave;
            if (buf is null || !string.Equals(buf.Token, request.Token, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Сессия сохранения списка не найдена.");
            }

            if (buf.Builder.Length + request.Chunk.Length > MaxInlineEditorBytes)
            {
                _activeListSave = null;
                throw new ArgumentException("Превышен максимальный размер сохраняемого списка.");
            }

            buf.Builder.Append(request.Chunk);
        }
    }

    internal object CommitChunkedSaveList(ListSaveCommitRequest request)
    {
        ListSaveBuffer buf;
        lock (_listSessionGate)
        {
            if (_activeListSave is null || !string.Equals(_activeListSave.Token, request.Token, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Сессия сохранения списка не найдена.");
            }

            buf = _activeListSave;
            _activeListSave = null;
        }

        return CommitVerifiedEditableList(buf.Id, buf.Builder.ToString(), buf.Revision, legacyOriginalText: null);
    }

    private object SaveEditableList(ListChange change)
    {
        EnsureLiveOperation();
        if (change.Value is null)
        {
            throw new ArgumentException("Недопустимое содержимое списка.");
        }

        return CommitVerifiedEditableList(change.Id, change.Value, change.Revision, change.Original);
    }

    private object CommitVerifiedEditableList(string id, string value, string? revision, string? legacyOriginalText)
    {
        EnsureLiveOperation();
        if (value.Contains('\0'))
        {
            throw new ArgumentException("Список содержит недопустимые нулевые символы.");
        }

        var path = ResolveVerifiedListPath(id);
        if (id == "ipset")
        {
            EnsureNoBlockedFlowsealRecovery();
            EnsureNoIpSetTransaction(RequireInstallation());
            if (_runs.Values.Any(run => run.Status == "running"))
            {
                throw new InvalidOperationException("Во время активной проверки профилей сохранение IPSet запрещено.");
            }
        }

        var hasBom = false;
        var lineEnding = "\r\n";
        var currentRevision = "EMPTY";
        string currentText = "";

        if (File.Exists(path))
        {
            if (StorageCleanupService.IsReparsePoint(path))
            {
                throw new InvalidOperationException("Символьная ссылка не допускается.");
            }

            var diskBytes = File.ReadAllBytes(path);
            if (diskBytes.LongLength > MaxInlineEditorBytes)
            {
                throw new InvalidOperationException("Файл на диске превышает предел встроенного редактора.");
            }

            currentRevision = ComputeRevisionHex(diskBytes);
            if (!TryDecodeStrictUtf8List(diskBytes, out currentText, out hasBom, out lineEnding, out var diskEncoding))
            {
                throw new InvalidOperationException($"Файл на диске имеет неподдерживаемую кодировку ({diskEncoding}). Чтобы избежать повреждения символов, редактируйте его в Блокноте.");
            }
        }

        if (!string.IsNullOrWhiteSpace(revision))
        {
            if (!string.Equals(currentRevision, revision, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Список был изменён вне редактора (например, в Блокноте). Перечитайте файл с диска, чтобы не перезаписать внешние правки.");
            }
        }
        else if (legacyOriginalText is not null)
        {
            if (!string.Equals(currentText, legacyOriginalText, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Список изменился после открытия редактора.");
            }
        }

        // Browser <textarea> normalizes CRLF to LF; restore the original file's line ending before validation and encoding.
        var normalizedInput = NormalizeLineEndings(value, lineEnding);
        var validation = ListValidator.Validate(id, normalizedInput, lineEnding);
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage ?? "Недопустимое содержимое списка.");
        }

        var finalText = NormalizeLineEndings(validation.NormalizedTextToWrite ?? normalizedInput, lineEnding);
        var outBytes = EncodeUtf8Bytes(finalText, hasBom);
        if (outBytes.LongLength > MaxInlineEditorBytes)
        {
            throw new ArgumentException($"Размер списка превышает допустимый предел ({FormatByteSize(MaxInlineEditorBytes)}).");
        }

        AtomicFile.Write(path, outBytes);
        var newRevision = ComputeRevisionHex(outBytes);
        lock (_listSessionGate)
        {
            _activeListRead = new ListReadCache(id, path, newRevision, finalText, hasBom, lineEnding);
        }

        Log("Список сохранён.");

        ReadRuntime();
        var requiresRestart = id is "include" or "exclude" or "subnets" or "ipset" &&
            _installation is not null && (_running > 0 || (OwnsService(_installation, _service) && _service.IsRunning));
        if (requiresRestart) _networkRestartRequired = true;
        var uiNormalized = string.Equals(
            NormalizeLineEndings(finalText, "\n"),
            NormalizeLineEndings(value, "\n"),
            StringComparison.Ordinal)
            ? null
            : finalText;
        return new
        {
            restartRequired = requiresRestart,
            revision = newRevision,
            byteLength = outBytes.LongLength,
            normalizedValue = uiNormalized
        };
    }

    private string ResolveVerifiedListPath(string id)
    {
        if (id == "hosts")
        {
            var hostsDir = Path.GetFullPath(Path.Combine(Environment.SystemDirectory, "drivers", "etc"));
            var hostsPath = Path.Combine(hostsDir, "hosts");
            if (StorageCleanupService.IsReparsePoint(hostsDir) || (File.Exists(hostsPath) && StorageCleanupService.IsReparsePoint(hostsPath)))
            {
                throw new InvalidOperationException("Обнаружена символьная ссылка в пути к файлу hosts.");
            }
            return hostsPath;
        }

        var installation = RequireInstallation();
        var root = Path.GetFullPath(installation.RootPath);
        if (StorageCleanupService.IsReparsePoint(root))
        {
            throw new InvalidOperationException("Папка установки Zapret является символьной ссылкой.");
        }

        var path = id switch
        {
            "targets" => Path.Combine(installation.UtilsPath, "targets.txt"),
            "include" => Path.Combine(installation.ListsPath, "list-general-user.txt"),
            "exclude" => Path.Combine(installation.ListsPath, "list-exclude-user.txt"),
            "subnets" => Path.Combine(installation.ListsPath, "ipset-exclude-user.txt"),
            "ipset" => Path.Combine(installation.ListsPath, "ipset-all.txt"),
            _ => throw new ArgumentException("Неизвестный список.")
        };

        var fullPath = Path.GetFullPath(path);
        if (!StorageCleanupService.IsWithinDirectory(fullPath, root))
        {
            throw new InvalidOperationException("Путь списка выходит за границы установленного Zapret.");
        }

        var parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir) && StorageCleanupService.IsReparsePoint(parentDir))
        {
            throw new InvalidOperationException("Каталог списка является символьной ссылкой.");
        }

        if (File.Exists(fullPath) && StorageCleanupService.IsReparsePoint(fullPath))
        {
            throw new InvalidOperationException("Файл списка является символьной ссылкой.");
        }

        return fullPath;
    }

    internal static bool TryDecodeStrictUtf8List(
        byte[] rawBytes,
        out string text,
        out bool hasBom,
        out string lineEnding,
        out string encodingLabel)
    {
        text = string.Empty;
        hasBom = false;
        lineEnding = "\r\n";

        if (rawBytes.Length >= 4 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE && rawBytes[2] == 0x00 && rawBytes[3] == 0x00)
        {
            encodingLabel = "UTF-32 LE";
            return false;
        }
        if (rawBytes.Length >= 4 && rawBytes[0] == 0x00 && rawBytes[1] == 0x00 && rawBytes[2] == 0xFE && rawBytes[3] == 0xFF)
        {
            encodingLabel = "UTF-32 BE";
            return false;
        }
        if (rawBytes.Length >= 2 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE)
        {
            encodingLabel = "UTF-16 LE";
            return false;
        }
        if (rawBytes.Length >= 2 && rawBytes[0] == 0xFE && rawBytes[1] == 0xFF)
        {
            encodingLabel = "UTF-16 BE";
            return false;
        }

        hasBom = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
        var offset = hasBom ? 3 : 0;
        try
        {
            text = StrictUtf8.GetString(rawBytes, offset, rawBytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            encodingLabel = "не UTF-8 (например, Windows-1251)";
            return false;
        }

        if (text.Contains('\0'))
        {
            encodingLabel = "двоичный файл или UTF-16 без BOM";
            return false;
        }

        lineEnding = text.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : (text.Contains('\n') ? "\n" : "\r\n");
        encodingLabel = hasBom ? "UTF-8 с BOM" : "UTF-8";
        return true;
    }

    internal static string NormalizeLineEndings(string input, string targetLineEnding)
    {
        var lfOnly = input.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return targetLineEnding == "\r\n"
            ? lfOnly.Replace("\n", "\r\n", StringComparison.Ordinal)
            : lfOnly;
    }

    internal static byte[] EncodeUtf8Bytes(string text, bool emitBom)
    {
        var body = StrictUtf8.GetBytes(text);
        if (!emitBom) return body;

        var result = new byte[3 + body.Length];
        result[0] = 0xEF;
        result[1] = 0xBB;
        result[2] = 0xBF;
        Buffer.BlockCopy(body, 0, result, 3, body.Length);
        return result;
    }

    private static string ComputeRevisionHex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));

    private static string DetectFileEncodingLabel(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[4];
            var read = stream.Read(header);
            if (read >= 4 && header[0] == 0xFF && header[1] == 0xFE && header[2] == 0x00 && header[3] == 0x00) return "UTF-32 LE";
            if (read >= 4 && header[0] == 0x00 && header[1] == 0x00 && header[2] == 0xFE && header[3] == 0xFF) return "UTF-32 BE";
            if (read >= 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF) return "UTF-8 с BOM";
            if (read >= 2 && header[0] == 0xFF && header[1] == 0xFE) return "UTF-16 LE";
            if (read >= 2 && header[0] == 0xFE && header[1] == 0xFF) return "UTF-16 BE";
            return "UTF-8";
        }
        catch
        {
            return "UTF-8";
        }
    }

    private static string FormatByteSize(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.0} МиБ";
        if (bytes >= 1024) return $"{bytes / 1024.0:0.0} КиБ";
        return $"{bytes} Б";
    }

    private sealed record ListReadCache(string Id, string Path, string Revision, string Text, bool HasBom, string LineEnding);
    private sealed record ListSaveBuffer(string Token, string Id, string Revision, int ExpectedChars, StringBuilder Builder);

    private sealed record NetworkSettings(string Dns, string Primary, string Secondary, bool Doh, string DohUrl,
        string Ipset, bool AutoIpSet, string Game, string TcpPorts, string UdpPorts, string Youtube, string DiscordFake, string GameFake);
    private sealed record MaintenanceRequest([property: JsonRequired] string Tool);
    private sealed record ListRequest([property: JsonRequired] string Id);
    internal sealed record ListChunkReadRequest([property: JsonRequired] string Id, [property: JsonRequired] string Revision, [property: JsonRequired] int Offset);
    internal sealed record ListStatusRequest([property: JsonRequired] string Id, [property: JsonRequired] string Revision);
    internal sealed record ListSaveBeginRequest([property: JsonRequired] string Id, [property: JsonRequired] string Revision, [property: JsonRequired] int TotalChars);
    internal sealed record ListSaveAppendRequest([property: JsonRequired] string Token, [property: JsonRequired] string Chunk);
    internal sealed record ListSaveCommitRequest([property: JsonRequired] string Token);
    private sealed record ListChange([property: JsonRequired] string Id, [property: JsonRequired] string Value,
        string? Original, string? Revision);
}
