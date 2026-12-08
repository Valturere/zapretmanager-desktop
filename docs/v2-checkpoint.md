# ZapretManager 2.0 — checkpoint интеграции и переработки обновлений

Обновлено 8 декабря 2026 года в ветке `codex/zapretmanager-v2-ui`. Согласованный Preview сохранён в коммите `fe75981e058b864eb4a33adb5d70f8fa48787128`.

## Завершённые этапы (A–D)

| Этап | Что реализовано |
|---|---|
| A. Контракт состояния и очистка | `Services/AppDataPaths.cs` (поддержка `ZAPRETMANAGER_APPDATA_ROOT`), `Models/UpdateStateSnapshots.cs`, `Services/ComponentStateService.cs` (фиксация фактического режима Zapret/службы/TG WS Proxy/менеджера и восстановление без смешения выделенного и запущенного профиля), `Services/StorageCleanupService.cs` (строгие границы, защита от reparse points, отложенная очистка заблокированных файлов, ротация логов). Безопасно проверена и удалена временная папка теста `%LOCALAPPDATA%\ZapretManager\PreviousVersions\8416507125fe16d0` (`integration-only-v2.example`; рабочая копия пользователя `934a69c87bdecc3d` не затронута). |
| B. Самообновление менеджера и совместимость v1.1.0 | Переработан `Services/ManagerUpdateService.cs`: GitHub API + HTML fallback, `ReleaseVersion`, SHA-256 + PE/arch + `FileVersionInfo` до остановки, транзакционный манифест, handshake готовности `--update-tx`/`--update-ack` (реальный React `ready` для окна и проверка ресурсов/настроек/runtime без создания WebView2 для `--start-hidden`), откат `.old` поверх битого `TargetPath`, сохранение состояния службы без лишней переустановки и изменения TCP timestamps. В `AdminTaskDispatcher.cs` добавлена защита от запуска ранее остановленной службы при переходе со старого `--install-service` в официальном `v1.1.0`. |
| C. Стабильный путь и транзакции Flowseal | Усилена валидация `ZapretDiscoveryService.ValidateInstallation` (различает `Compatible`, `Incomplete`, `MixedGeneration`, `CorruptedProfile`, `UnsupportedHistorical`). `UpdateService.cs` переведён на постоянный активный `rootPath`, проверку владения каталогом (`InspectInstallationOwnership`), staging на том же томе, `transaction.json` + аварийное восстановление, сохранение отложенных возможностей `GameFilter`/`YouTube WS` (`.zapret-manager/preserved-capabilities.json`), бэкап пользовательских BAT, проверку отсутствующего активного профиля до остановки (`MissingActiveProfileException`) и полноценный откат со службой и ручным режимом. |
| D. Транзакционное обновление TG WS Proxy | `TgWsProxyService.cs`: парсинг и проверка SHA-256 digest из GitHub API, загрузка во временную папку `%TEMP%\ZapretManager`, `TransactionalReplaceOrRollbackAsync` с сохранением состояния запуска, автозапуска (`--portable`), конфига/Secret/неизвестных JSON-полей, автоматическим откатом при неудачном старте и очисткой устаревших `tg-ws-proxy-*-<guid>.exe`. |

## Промежуточные проверки

- `dotnet test Tests/ZapretManager.Tests.csproj -c Release`: **51 / 51** тестов прошли без ошибок.
- Исходный интеграционный EXE сохранён без изменений: `Release/Integration-WebView2/ZapretManager.exe` (`SHA-256 = EF77C71B89C7095781B52ED92FFAF28EEA2B984A8710FF018C24F51324BCF018`).

## Следующий шаг

- Этап E: завершение функционального паритета React и `DesktopSession` (авторежимы Zapret и Telegram, независимые проверки обновлений 3 компонентов, самообновление и удаление компонентов/менеджера, откат со службой, диалог замены удалённого профиля, группы целей, транзакционность `SaveNetworkAsync` и перезапуск по запросу, исправление классификации `TcpResult` и счётчиков/истории отчётов, полный системный трей, переключение React по умолчанию с `--legacy-ui` fallback).
- Этапы F–G: расширение регрессионных тестов, реальные интеграционные матрицы (включая официальный `v1.1.0` → `2.0.0-rc.1`), замеры производительности, сборка `Release\RC-2.0.0-rc.1\ZapretManager.exe` и push.
