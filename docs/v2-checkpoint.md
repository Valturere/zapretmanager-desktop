# ZapretManager 2.0 — финальный checkpoint подготовки v2.0.0-rc.2

Обновлено 9 декабря 2026 года в ветке `codex/zapretmanager-v2-ui`. Согласованный Preview сохранён в коммите `fe75981e058b864eb4a33adb5d70f8fa48787128`. Релиз-кандидат `RC.1` зафиксирован в `0949999b0b227db06c0e1e8a43e8322bfdd62938`.

## Подготовка v2.0.0-rc.2 (устранение замечаний ревью и тестирования)

### Принятые решения

- **Прямой переход `v1.1.0 → v2.0.0` без промежуточного `v1.1.1`**: владелец проекта утвердил выпуск стабильного `v2.0.0` напрямую поверх `v1.1.0` без публичного `v1.1.1` (`RC.2` — внутренний кандидат для тестирования). На стороне `v2.0.0` максимально усилена защита миграции (`EnsureLegacySnapshotOnStartup`, усиленная эвристика `ShouldStartServiceOnLegacyInstall`, встроенный аварийный WPF fallback). Неустранимые ограничения неизменяемого updater `v1.1.0` (отсутствие проверки SHA-256, удаление `.old` через 2 с, отсутствие readiness ack, неполный rollback при ошибке после замены) не замалчиваются.
- **Корневой `LICENSE`**: не добавлялся в одностороннем порядке; подготовлено конкретное предложение владельцу (GNU GPL v3.0 ввиду заимствования `Select.tsx` / `ScrollArea.tsx` из FrameFlow под GPL-3.0).

### Реализованные исправления (разделы 3–23)

| Направление | Что изменено |
|---|---|
| Аварийное восстановление Flowseal (разд. 4) | `Models/UpdateStateSnapshots.cs`, `Services/UpdateService.cs`, `Desktop/DesktopSession*.cs`: многофазный атомарный журнал (`FlowsealTransactionJournal`: `Prepared → StoppingRuntime → RuntimeStopped → PreviousRotated → ActiveMovedToBackup → NewInstalled → RestoringRuntime → RuntimeRestored`) в обновлении и откате; строгая проверка границ каталогов и reparse points (`ValidateJournalPaths`); детерминированное восстановление для всех 7 точек прерывания с сохранением фактического режима (служба Running/Stopped, ручной профиль); устранено молчаливое подавление ошибок в `DesktopSession.Initialize`, заблокированное восстановление выводится пользователю и блокирует конфликтующие операции Flowseal. |
| Self-update: rollback до замены, прерывание updater и очистка `.old` (разд. 5–7) | `Services/ManagerUpdateService.cs`, `Services/StorageCleanupService.cs`: именованный mutex (`Local\ZapretManager.SelfUpdate.<hash>`); явная фиксация фаз в `tx-<id>.json` и `Test-ValidPeExecutable`; исправлен rollback до создания `.old` (`OriginalIntact` — повторно запускает остановленную службу и исходный EXE, не переустанавливает и не запускает ранее остановленную службу); маркер подтверждения `tx-<id>.committed.json`; автономный `recover-manager-update.ps1`/`.cmd` и инспекция `InspectInterruptedTransactions`; `StorageCleanupService` не удаляет `.old` вслепую и сохраняет артефакты всех незавершённых/аварийных транзакций, удаляя `.old` только при подтверждённом `tx-<id>.committed.json`. |
| Совместимость `v1.1.0` и автоматический WPF fallback (разд. 3, 8, 9) | `Services/AppSettingsService.cs` (`EnsureLegacySnapshotOnStartup` → `settings.json.v1.1.0.bak` без потери строгого `LoadForMigration`), `Services/AdminTaskDispatcher.cs` (усилена `ShouldStartServiceOnLegacyInstall`: `FileShare.ReadWrite\|Delete`, 10-мин окно, отклонение завершённых логов и устаревших событий SCM, UTC-корреляция и логирование решения). `App.xaml.cs`, `Desktop/DesktopWindow.xaml*`: бесшовное переключение в классический WPF в том же процессе и с единственным значком в трее (`SwitchToClassicWindow`, кнопка «Открыть классический интерфейс», автоматический переход при скрытом старте без WebView2 Runtime), при этом транзакционный `--update-tx` честно возвращает `status=failed`. |
| Поэтапная диагностика и `ServiceController` (разд. 10–11) | `Services/DiagnosticsService.cs`: весь текстовый парсинг `sc.exe` заменён на `System.ServiceProcess.ServiceController` (`QueryService`, `EvaluateBaseFilteringEngine` для `BFE` и `MpsSvc`, точная классификация `Running`/`Stopped`/`StartPending`/`StopPending`/`NotFound`/`AccessDenied`/`UnknownError`), добавлен расчёт `GetPlannedCheckCount` до запуска проверок. `Desktop/DesktopSession.cs`, `Desktop/DesktopWindow.xaml.cs`, `Preview/web/src/pages/Diagnostics.tsx`: потоковая передача `DirectProgress<DiagnosticsProgressUpdate>` (`Проверено X из Y`, `currentCheck`), естественный порядок во время выполнения, группировка после завершения без дублей, сохранение прогресса при закрытии в трей. |
| Сравнение версий TG WS Proxy (разд. 12) | `Models/ReleaseVersion.cs`, `Services/TgWsProxyService.cs`, `Desktop/DesktopSession.cs`, `Preview/web/src/`: нормализация 3- и 4-компонентных версий (`1.11.4.0 < 1.12.0`, `1.12.0.0 == 1.12.0`, `2.0.0-rc.2 < 2.0.0-rc.10 < 2.0.0`); backend стал единым источником истины (`updateAvailable`, `comparisonStatus`, `checkError`) для «Обзора», «Компонентов», счётчика обновлений и трея. |
| Сторонние проекты и офлайн-лицензии (разд. 13–14) | `THIRD-PARTY-NOTICES.md` встроен в single-file EXE (`ZapretManager.csproj`) наряду с `Preview/FrameFlow-LICENSE.txt`; обновлён `README.md`; расширено окно «О программе» (6 allowlisted ссылок на сторонние проекты, уведомление о независимом статусе, офлайн-просмотрщик «Лицензии и уведомления» в `ScrollArea`). |
| Компоновка карточки «Обзор» и удаление XBOX DNS (разд. 22–23) | `Preview/web/src/pages/Overview.tsx`, `styles/pages.css`: версия `Zapret <ver>` перенесена в правый верхний угол левой секции перед разделителем без наложений на узкой ширине (`940×760`), заголовок и кнопки подняты к уровню иконки. `Services/DnsService.cs`, React `Network.tsx`, трей, WPF: профиль `XBOX DNS` полностью удалён из списков и констант; добавлена безопасная обратная совместимость для `PreferredDnsProfileKey = "xbox"` (без изменения DNS Windows и без удаления пользовательских адресов). |

### Результаты проверок RC.2 (9 декабря 2026)

- **Статический анализ и автотесты**: `Preview/web` `npm run check` (`tsc --noEmit`) и `npm run build` — 0 ошибок; `dotnet test Tests/ZapretManager.Tests.csproj -c Release` — **94 / 94 пройдено** (`71` прежних + `23` новых в `Tests/Rc2RemediationTests.cs`, включая реальное исполнение PowerShell-сценариев rollback и потоковой диагностики).
- **Контролируемые тесты реального `v1.1.0 → RC.2` и pre-swap rollback (изолированный `_tmp_rc2_verify`, оригинальный `v1.1.0` EXE)**:
  - Служба `Running` → `Running`, `ver=2.0.0-rc.2`, создан `settings.json.v1.1.0.bak`.
  - Служба `Stopped` → `Stopped`, `winws=0` (не запустилась самопроизвольно).
  - Ручной `winws.exe` без службы → PID сохранился, служба не создана.
  - Заблокированный `ZapretManager.exe` (`FileShare.Read`) при работающей службе `zapret` → ошибка в фазе `ServiceStopped` до создания `.old`, rollback распознал `OriginalIntact`, восстановил `zapret` (`Running`) + `winws.exe` и перезапустил менеджер (~4 с).
- **Проверка реального GUI на интерактивном рабочем столе `WinSta0\Default` (через `windows-mcp`, изолированный `ZAPRETMANAGER_APPDATA_ROOT`)**:
  - Проверены все 7 страниц, тёмная и светлая темы, компактное окно (`940×760` физ. / `626×506` DIP, без наложений в новой карточке «Обзор»), `Select` DNS (5 профилей, без XBOX DNS), «О программе», офлайн-просмотрщик лицензий, отображение `Доступно: 2` (`Zapret 1.10.4 → 2.0.0`, `TG WS Proxy 1.11.4.0 → 1.12.0`), диагностика `Base Filtering Engine`: зелёный статус `Пройдено` (`BFE` и `MpsSvc` работают).
  - **Замеры производительности на `WinSta0\Default`**:
    - Холодный старт до `visible-react` `ready` ack: **1 101 мс**.
    - Активный GUI (1 `ZapretManager.exe` + **6** `msedgewebview2.exe`): WS **660.2 MiB**, PrivWS **240.3 MiB**, PrivBytes **557.5 MiB**, простой CPU за 3 с — **0.00%** (`0.0 мс`).
    - После закрытия в трей (`×`): `msedgewebview2.exe` **6 → 0** (остаётся 1 процесс), WS **371.7 MiB**, PrivWS **184.9 MiB**, PrivBytes **229.5 MiB**.
    - Повторное открытие из трея (тот же PID): `msedgewebview2.exe` **0 → 6** (~1.1 с до полной отрисовки).
- **Артефакт RC.2**: `Release/RC-2.0.0-rc.2/ZapretManager.exe` (`ProductVersion=2.0.0-rc.2`, `FileVersion=2.0.0.0`, `76 497 167` байт, `SHA-256 = AF6DD971087683764ABCCBA1E4131B8057843F8BC81EBB1677385EB37A172E82`).
- **Сохранённые точки восстановления (без изменений)**:
  - `Release/RC-2.0.0-rc.1/ZapretManager.exe` (`SHA-256 = 948B86AB16C04E39F3EA18E9077AFCA1442CF395ED6D218B889094F933447E71`).
  - `Release/Integration-WebView2/ZapretManager.exe` (`SHA-256 = EF77C71B89C7095781B52ED92FFAF28EEA2B984A8710FF018C24F51324BCF018`).
- **Очистка**: временный каталог `_tmp_rc2_verify`, тестовые службы `zapret` и `WinDivert` полностью удалены; рабочие каталоги пользователя не затронуты.

---

# История: checkpoint подготовки v2.0.0-rc.1

Обновлено 8 декабря 2026 года в ветке `codex/zapretmanager-v2-ui`. Согласованный Preview сохранён в коммите `fe75981e058b864eb4a33adb5d70f8fa48787128`.

## Завершённые этапы (A–G)

| Этап | Что реализовано |
|---|---|
| A. Контракт состояния и очистка | `Services/AppDataPaths.cs` (поддержка `ZAPRETMANAGER_APPDATA_ROOT`), `Models/UpdateStateSnapshots.cs`, `Services/ComponentStateService.cs` (фиксация фактического режима Zapret/службы/TG WS Proxy/менеджера, сохранение `ExecutablePath` хоста службы при восстановлении), `Services/StorageCleanupService.cs` (строгие границы директорий, защита от reparse points, отложенная очистка, ротация логов 512 КБ). Безопасно проверена и удалена временная папка теста `%LOCALAPPDATA%\ZapretManager\PreviousVersions\8416507125fe16d0` (`integration-only-v2.example`; рабочая копия пользователя `934a69c87bdecc3d` не затронута). |
| B. Самообновление менеджера и совместимость v1.1.0 | `Services/ManagerUpdateService.cs`: GitHub API + HTML fallback, `ReleaseVersion`, SHA-256 + PE/arch + `FileVersionInfo` до остановки, сопоставление владельца службы по `ExecutablePath`, `EnsureWebView2LoaderConfigured()` для single-file `WebView2Loader.dll`, транзакционный скрипт с handshake `--update-tx`/`--update-ack` (`visible-react` и `hidden` с 0 WebView2), экранирование путей в `Build-LaunchArgs`, откат `.old` поверх битого `$TargetPath` + восстановление настроек и службы. В `AdminTaskDispatcher.cs` добавлена защита `ShouldStartServiceOnLegacyInstall`, не позволяющая старому `--install-service` из `v1.1.0` запускать ранее остановленную службу. В `AppSettingsService.cs` и `ProbeHistoryService.cs` добавлено безопасное снятие UTF-8 BOM. |
| C. Стабильный путь и транзакции Flowseal | `ZapretDiscoveryService.ValidateInstallation` классифицирует `Compatible`, `NotFound`, `Incomplete`, `MixedGeneration`, `CorruptedProfile`, `UnsupportedHistorical`. `UpdateService.cs` работает на постоянном активном `rootPath`, проверяет владение каталогом (`InspectInstallationOwnership`), использует staging на том же томе, `transaction.json` + аварийное восстановление, сохранение отложенных возможностей `GameFilter`/`YouTube WS` (`.zapret-manager/preserved-capabilities.json`), архивирование пользовательских `.bat`, проверку отсутствующего активного профиля до остановки (`MissingActiveProfileException`) и полноценный откат со службой и ручным режимом. `ZapretWindowsService.StartCore` усилен повтором при быстром перезапуске (`0xC0000142` `STATUS_DLL_INIT_FAILED`) с захватом `EnableRaisingEvents` до `ExitCode`. |
| D. Транзакционное обновление TG WS Proxy | `TgWsProxyService.cs`: парсинг и проверка SHA-256 digest из GitHub API, загрузка в `%TEMP%\ZapretManager`, `TransactionalReplaceOrRollbackAsync` с сохранением рабочего состояния, автозапуска (`--portable`), конфига/Secret/`h2`/`no_secure`/неизвестных JSON-полей, автоматическим откатом при неудачном старте и очисткой устаревших `tg-ws-proxy-*-<guid>.exe`. |
| E. Функциональный паритет React и UI по умолчанию | `App.xaml.cs` запускает React/WebView2 по умолчанию (`--legacy-ui` — классический WPF, `--web-ui` — алиас совместимости). `StartupRegistrationService.cs` регистрирует `--start-hidden`. `DesktopWindow.xaml.cs` реализует полное динамическое меню трея (Zapret, служба, GameMode, TG WS Proxy, DNS-подменю, проверка обновлений) с 0 процессов WebView2 и отчёт об ошибках браузера в `ack`. `DesktopSession*.cs`, `ProbeHistoryService.cs` и `Preview/web/src/`: авторежимы Zapret (служба только при 100% primary) и Telegram (исправлен префикс `dd` в `tg://proxy`, журнал с редактированием Secret, тест Cloudflare DC), независимые проверки обновлений 3 компонентов, самообновление и удаление компонентов/менеджера, откат со службой, диалог замены удалённого профиля, CRUD групп целей, транзакционный `SaveNetworkAsync` с откатом DNS и запросом перезапуска, исправлена классификация `TcpResult` (сетевые FAIL → `blocked`), 6 точных счётчиков и история отчётов, нативные исправления диагностики. |
| F. Автотесты и реальные матрицы Windows | `Tests/UpdaterAndParityTests.cs`: добавлено 20 новых тестов (**71 / 71** зелёных в Release). На локальном ПК пользователя в изолированном каталоге `_tmp_rc1_verify` (`ZAPRETMANAGER_APPDATA_ROOT`) пройдены все 5 интеграционных матриц Windows (Матрицы 1–5) и замеры Standalone/трея/`--legacy-ui`. |
| G. Сборка RC.1 и аудит | В `ZapretManager.csproj` установлены метаданные `2.0.0-rc.1` / `2.0.0.0`. Собран финальный single-file self-contained `win-x64` бинарник `Release/RC-2.0.0-rc.1/ZapretManager.exe`. Все временные тестовые файлы и службы очищены; SHA-256 пользовательских файлов и `Release/Integration-WebView2/ZapretManager.exe` не изменились. |

## Результаты проверок (8 декабря 2026)

- **Статический анализ и автотесты**: `Preview/web` `tsc --noEmit` и `node build.mjs` — 0 ошибок; `dotnet test Tests/ZapretManager.Tests.csproj -c Release` — **71 / 71 пройдено** (4 с).
- **Матрица 1 (официальный `ZapretManager v1.1.0` `SHA-256 = C8749DD4...` → `v2.0.0-rc.1`, локальное воспроизведение скрипта `v1.1.0` на Flowseal `1.10.4`)**:
  - **1A (служба `Running` + `TgWsProxy` `Running`)**: замена EXE и перерегистрация службы за `5 914 мс`, `2.0.0-rc.1` открыл `DesktopWindow` по умолчанию без `--web-ui`, служба `zapret` работает на `winws.exe` (`1.10.4`), `TgWsProxy` PID не прерывался.
  - **1B (служба `Stopped` + `TgWsProxy` `Stopped`)**: защита `ShouldStartServiceOnLegacyInstall` оставила службу `Stopped`, `DelayedAutostart=1` и `ImagePath` сохранены/обновлены корректно.
  - **1C (служба отсутствует + ручной `winws.exe`)**: служба не создана, ручной `winws.exe` не прерывался.
- **Матрица 2 (новый транзакционный self-updater `v2.0.0-rc.1` на Flowseal `2.0.0`)**:
  - **2A (`--start-hidden` + работающая служба `zapret`)**: простой службы **2 633 мс**, получен `ack` (`mode=hidden`), 0 процессов WebView2, `.old` удалён, служба `Running` на `winws2.exe`.
  - **2B (откат по `status='failed'` UI ack)**: мгновенный откат за **1 734 мс** (при ошибке `0x80070578` в изолированном `WinSta0\exebox`), диагностический `tx-*.failed.json` записан, предыдущий EXE восстановлен поверх `$TargetPath`.
  - **2C (откат нерабочего x64 кандидата поверх `$TargetPath`)**: откат выполнен автоматически, восстановлены EXE (`SHA-256` совпал), `settings.json`, работающая служба `zapret`, запущена предыдущая версия.
- **Матрица 3 (реальные Flowseal `1.10.4 ↔ 2.0.0` + служба `zapret`)**: чистая установка на стабильный путь; обновление `1.10.4 → 2.0.0` при работающей службе за **4 476 мс** (`winws=0`, `winws2` запущен, `list-general-user.txt` сохранён); отказ до остановки (`MissingActiveProfileException`) на профиле `general (ALT14).bat` с неизменным PID `winws2.exe`; откат `2.0.0 → 1.10.4` с заменой на `general.bat` и восстановлением пользовательских портов GameFilter (`1024-1934,1936-65535` / `53,1024-65535`); обратный откат `1.10.4 → 2.0.0` при остановленной службе сохранил `Stopped` и восстановил `YouTube WS = disabled`.
- **Матрица 4 (реальный TG WS Proxy `v1.11.0 ↔ v1.12.0`)**: транзакционное обновление на лету с сохранением `Secret`, `h2=false`, `no_secure=true`, неизвестного поля `custom_extra=777`, удалением устаревшего `tg-ws-proxy-1.10.1-*.exe`; откат в остановленном и запущенном состояниях сохранил исходный режим; тест Cloudflare (`nothingthere.co.uk`) — **6 / 6 DC OK**.
- **Матрица 5 (реальные пробы)**:
  - *Категория A (не зависит от Podkop)*: 3 профиля с `broken.bat` (`exit 17`) — 1-й `✓`, 2-й `Ошибка запуска` (код 17), 3-й `✓`, 0 остаточных `winws2.exe`; отмена проверки очищает `winws2.exe`; реальный TCP 16–20 Hyperion (1 профиль) — побайтовое восстановление `lists\ipset-all.txt` (`SHA-256` совпал), `status=partial` (`OK=16, Blocked=0, Fail=92, Unsup=0` — сетевые сбои не классифицированы как ошибка запуска).
  - *Категория B (под влиянием Podkop на роутере)*: Cloudflare `✓ (2/2)`, YouTube `✓ (3/3)`.
- **Standalone / Трей / Производительность (в `WinSta0\exebox`)**:
  - Холодный старт окна по умолчанию (без `--web-ui`): **701–726 мс** (`WorkingSet ~333–336 MB`, `PrivateBytes ~224–226 MB`, `CPU 938 ms`).
  - Закрытие в трей (`WM_CLOSE`): процесс остаётся в трее (`IsWindowVisible=False`), `PrivateBytes` снижается до `~184.7 MB`, `0` WebView2.
  - Холодный старт `--start-hidden`: `ack` за **583 мс** (`WorkingSet 243.7 MB`, `PrivateBytes 127.4 MB`, `0` WebView2).
  - Повторное открытие из трея через single-instance: **424 мс**.
  - `--legacy-ui`: открывает классическое окно WPF без WebView2.
  - *Примечание об окружении*: внутри изолированного десктопа терминала `WinSta0\exebox-*` Windows запрещает cross-desktop parenting `HWND` брокера WebView2 (`0x80070578`), поэтому полный визуальный жизненный цикл WebView2 (`6 → 0 → 6`) опирается на ранее подтверждённый интерактивный прогон на `WinSta0\Default`.

## Артефакты релиза

- **Финальный RC.1**: `Release/RC-2.0.0-rc.1/ZapretManager.exe` (`ProductVersion=2.0.0-rc.1`, `FileVersion=2.0.0.0`, `76 470 232` байт, `SHA-256 = 948B86AB16C04E39F3EA18E9077AFCA1442CF395ED6D218B889094F933447E71`).
- **Точка восстановления (без изменений)**: `Release/Integration-WebView2/ZapretManager.exe` (`SHA-256 = EF77C71B89C7095781B52ED92FFAF28EEA2B984A8710FF018C24F51324BCF018`).

## Вывод о прямом обновлении v1.1.0 → v2.0.0

Прямой выпуск `v2.0.0` поверх `v1.1.0` через штатную кнопку «Обновить» **технически работоспособен** (подтверждено Матрицей 1 для всех трёх режимов: служба `Running`, служба `Stopped` благодаря `ShouldStartServiceOnLegacyInstall`, и ручной режим `winws`), однако в уже выпущенном `v1.1.0` остаются неустранимые ограничения его старого скрипта обновления (нет проверки SHA-256 до перемещения, слепое удаление `.old` через 2 сек без readiness ack, ветка `catch` не затирает битый `$TargetPath`). Для минимального риска массового обновления предпочтительнее промежуточный релиз `v1.1.1` с новым транзакционным updater, либо публикация `v2.0.0` напрямую с явным предупреждением о наличии WebView2 Runtime и проверкой на `v2.0.0-rc.1`.


---

## Этап RC.3 (завершён)

- **Версия сборки**: `2.0.0-rc.3`
- **Путь сборки**: `Release\RC-2.0.0-rc.3\ZapretManager.exe`
- **Размер**: `76,644,844` байт (`73.09 MB`, Single-File Self-Contained win-x64, сжатие включено)
- **SHA-256**: `A1527F28496FB2FFE6336E0FEBC917008BCDF13E49EC66557ECE4D238AD2A59F`

### Сохранённые точки восстановления (SHA-256 без изменений)
- `Release\RC-2.0.0-rc.1\ZapretManager.exe`: `948B86AB16C04E39F3EA18E9077AFCA1442CF395ED6D218B889094F933447E71`
- `Release\RC-2.0.0-rc.2\ZapretManager.exe`: `AF6DD971087683764ABCCBA1E4131B8057843F8BC81EBB1677385EB37A172E82`

### Выполненные доработки RC.3
1. **Аварийное восстановление Flowseal (разделы 4–5)**:
   - В `Models/UpdateStateSnapshots.cs`, `Services/UpdateService.cs`, `Services/ComponentStateService.cs` добавлены write-ahead шаги `PendingStep` (`FlowsealTransactionStep`), маркеры ролей `.zapret-manager\tx-marker.json` (`source` / `target` / `prior-previous`) для переустановки той же версии, маркер завершения межтомного копирования `.zapretmanager-copy-complete`, исправлен порядок ротации при откате (`restore runtime` до переноса `swap-current -> previous`), обеспечена строгая идемпотентность `RestoreZapretRuntimeAsync`.
   - Исправлен выявленный реальным тестом службы Windows deadlock в `UpdateService.RecoverIncompleteTransaction`: при наличии `transaction.json` восстановление выполняется на thread pool (`Task.Run(...)`) без захвата WPF `DispatcherSynchronizationContext`.
2. **Лицензия MIT, `THIRD-PARTY-NOTICES.md`, окно лицензий и `README.md` (разделы 6–9)**:
   - Добавлен корневой `LICENSE` (MIT, `Copyright (c) 2026 Valturere`), удалён `Preview/FrameFlow-LICENSE.txt` и все упоминания FrameFlow/GPL-3.0 из UI, метаданных и уведомлений; переработан `THIRD-PARTY-NOTICES.md`.
   - Создан безопасный чистый React-парсер Markdown (`Preview/web/src/ui/MarkdownView.tsx`, без `dangerouslySetInnerHTML`, только allowlist `openLink`), переработано окно «Лицензии и уведомления» с двумя вкладками («Лицензия MIT», «Сторонние компоненты»), кнопка сокращена до «Лицензии».
   - Обновлён `README.md` с актуальными санитизированными скриншотами в `Assets/README/` (исключены из ресурсов сборки в `ZapretManager.csproj`).
3. **Устойчивое состояние обновлений, автопроверка после загрузки Windows, оранжевая точка и автосохранение (разделы 10–16)**:
   - Создан `Services/UpdateStateCacheService.cs` (`%LOCALAPPDATA%\ZapretManager\update-state.json`): определение первого запуска после загрузки Windows через `BootId` + `TickCount64`, ограниченный backoff (`20s → 60s → 180s`, до 3 повторов), кэш по каналам (`ZapretStable`, `ZapretPreview`, `Telegram`, `Manager`).
   - Устранена рассинхронизация обновлений между «Обзор», «Компоненты» и ReleasePicker: `LoadCatalogAsync` больше не перетирает глобальное состояние обновлений, добавлены `_zapretChannelEpoch`, single-flight `_updateCheckGate`, статус `incompatible` и `isStale`.
   - Добавлена оранжевая точка (`.nav-alert.nav-update-dot`) в боковом меню на «Компоненты».
   - Удалена нижняя панель `Сохранить / Отмена` на `Настройки`, `Сеть`, `Telegram`: реализованы мгновенное попольное автосохранение (`Settings`, `GeneralSettingsPatch`, `_settingsGate`) и групповое автосохранение (`useAutosaveCoordinator`, `650 ms` debounce + blur + валидация после взаимодействия).
4. **Диагностика без ложных зелёных результатов и оптимизация памяти (разделы 17, 25)**:
   - В `Services/DiagnosticsService.cs` введён `ServiceEnumerationResult` (`Success | Partial | AccessDenied | Failed`) и обновлены оценки Killer, Intel Connectivity, Check Point, SmartByte, конфликтующих служб, WinDivert, VPN, TCP timestamps и Adguard.
   - В `Services/IpSetService.cs` чтение `ipset-all.txt` переведено с `File.ReadAllLines` на потоковое `File.ReadLines` (чтение до 2 непустых строк). В `DesktopSession.Snapshot()` закэшированы backup-установка и метаданные TG WS Proxy; в `DesktopWindow.xaml.cs` добавлена отмена `_browserInitCts`, отписка всех обработчиков WebView2 и остановка `_releaseTimer`.
5. **Встроенный редактор больших списков и плавающий поиск `Ctrl+F` (разделы 18–24)**:
   - Создан `Services/ListValidator.cs` (строгий `IsStrictIpAddress`, номера строк, сохранение комментариев и sentinel-записей для пустых пользовательских списков Flowseal).
   - В `Desktop/DesktopSession.Network.cs` реализован chunked-протокол (`128 КиБ` блоки, предел встроенного редактора `8 МиБ`, ревизия `SHA-256`, «Открыть в Блокноте», защита при активной транзакции IPSet/проверке).
   - Созданы `Preview/web/src/ui/VirtualListEditor.tsx`, `EditorFindBar.tsx`, переписан `list-editor.tsx`. В `DesktopWindow.xaml.cs` и `PreviewWindow.xaml.cs` добавлена переадресация `Ctrl+F` / `Ctrl+S` из `WebView2.PreviewKeyDown` через `Dispatcher.BeginInvoke` (`{ type: "shortcut" }`) с подавлением нативных браузерных шорткатов (`F3/F5/F7/F12`, `Ctrl+R/P/G/H/J/D/U/O/N/T/W`).
6. **Единая иконка бренда и нативный заголовок окна (дополнения 32–33)**:
   - Сгенерирована 9-размерная `Assets/zapret-manager.ico` (`16, 20, 24, 32, 40, 48, 64, 128, 256`; `#F3F2EE` скруглённый квадрат + `#18191B` контурная молния Lucide `Zap`), добавлена `Icon="Assets/zapret-manager.ico"` ко всем 13 WPF-окнам, загружается DPI-точная иконка в трей (`LoadTrayIcon()`), убрана старая цветная рамка в `MainWindow.xaml`.
   - Убран бренд-блок из левой панели React; добавлен лаконичный текст `ZapretManager` в левой части нативного `TitleBar` (`35px`) в `DesktopWindow.xaml` и `PreviewWindow.xaml`.

### Результаты проверок RC.3
- **Автотесты C#**: `120 / 120` пройдено (`0` ошибок, включая 26 новых тестов в `Tests/Rc3RemediationTests.cs`).
- **Реальная служба Windows (`zapret`)**: проверено восстановление после смоделированного сбоя на фазе `PreviousRotated` + `PendingStep = MovingActiveToBackup` (папка и служба восстановлены в `Running`, повторный запуск идемпотентен с тем же `PID = 29912`, тестовая служба и папка полностью удалены).
- **8-шаговый замер памяти и выгрузки WebView2 (на копии реального `ipset-all.txt` 543,905 байт / 33,336 строк)**:
  - Шаг 1 (`--start-hidden`): `ZM Private 129.66 MiB`, `ZM WS 252.08 MiB`, `WebView2: 0` (`0 MiB`).
  - Шаг 2 (первое открытие): `ZM Private 186.55 MiB`, `ZM WS 321.03 MiB`, `WebView2: 6` (`323.74 MiB WS`).
  - Шаг 3 (обход всех 7 страниц): `ZM Private 194.32 MiB`, `ZM WS 261.07 MiB`, `WebView2: 6` (`386.24 MiB WS`).
  - Шаг 4 (после открытия и закрытия редактора `531.2 KiB` IPSet + `Ctrl+F` + Блокнот): `ZM Private 190.56 MiB`, `ZM WS 325.98 MiB`, `WebView2: 6` (`528.52 MiB WS`).
  - Шаг 5 (после диагностики, 16 проверок): `ZM Private 195.91 MiB`, `ZM WS 334.23 MiB`, `WebView2: 6` (`508.60 MiB WS`).
  - Шаг 6 (закрытие в трей #1): `ZM Private 203.18 MiB`, `ZM WS 335.99 MiB`, `WebView2: 0` (`0 MiB`).
  - Шаг 7 (повторное открытие из трея): **`977 мс`**, `ZM Private 210.25 MiB`, `ZM WS 343.51 MiB`, `WebView2: 6` (`331.44 MiB WS`).
  - Шаг 8 (закрытие в трей #2): `ZM Private 203.34 MiB`, `ZM WS 334.44 MiB`, `WebView2: 0` (`0 MiB`).
- **Интерактивная проверка на рабочем столе Windows**: подтверждены заголовок, меню без бренд-блока, оранжевая точка на «Компоненты», синхронизация обновлений (`Zapret 1.10.4 → 2.0.0`, `TG WS Proxy 1.11.4.0 → 1.12.0`), автосохранение без нижней панели, форматированное окно лицензий MIT/Сторонние компоненты, `531.2 KiB` редактор IPSet с `Ctrl+F` (`3/972`), Блокнот + баннер внешнего изменения, диагностика (`BFE` пройден), светлая тема и компактное окно `940×760`.


---

## Финальный этап ZapretManager 2.0.0 (завершён, готов к приёмке)

- **Версия сборки**: `2.0.0` (`ProductVersion: 2.0.0`, `FileVersion: 2.0.0.0`, `AssemblyVersion: 2.0.0.0`)
- **Путь сборки**: `Release\2.0.0\ZapretManager.exe`
- **Размер**: `76,670,732` байт (`73.12 MB`, Single-File Self-Contained win-x64, сжатие включено, внешних файлов не требует)
- **SHA-256**: `7FB2260983C86B7F558FA18C9E2181C68315F43F0E8A2D23FCE240E0C5BE1DCE`

### Сохранённые точки восстановления (SHA-256 не изменялись)
- `Release\RC-2.0.0-rc.1\ZapretManager.exe`: `948B86AB16C04E39F3EA18E9077AFCA1442CF395ED6D218B889094F933447E71`
- `Release\RC-2.0.0-rc.2\ZapretManager.exe`: `AF6DD971087683764ABCCBA1E4131B8057843F8BC81EBB1677385EB37A172E82`
- `Release\RC-2.0.0-rc.3\ZapretManager.exe`: `A1527F28496FB2FFE6336E0FEBC917008BCDF13E49EC66557ECE4D238AD2A59F`

### Выполненные финальные исправления v2.0.0
1. **Автосохранение, защита от устаревших snapshot и жизненный цикл окна (разделы 3–6)**:
   - Реализовано чистое ядро очереди `Preview/web/src/autosave-core.ts` (`AutosaveQueue<TItem>`, `FlushResult`, `FlushController`) и переведены `Preview/web/src/autosave.ts`, `Settings.tsx`, `Network.tsx`, `Telegram.tsx`:
     - единый persistent `drainPromise` (повторные изменения во время активного сохранения больше не перезаписывают `activePromise` завершённым Promise);
     - `flush()` ожидает завершения всех debounce-таймеров, активных и поставленных в очередь запросов, а также снятия состояния `busy` (с ограниченным timeout и явным возвратом `{ ok: false, reason: 'busy' | 'error' | 'invalid' }`);
     - в `Network.tsx` устранена ложная самоблокировка очереди собственной меткой `Сохранение сетевых параметров` между `Response` и финальным `SendSnapshot()`;
     - монотонная версия правок (`localRev` / `confirmedRev`) защищает локальный draft от перезаписи устаревшим snapshot (изменение A не затирает более свежее изменение B), при этом внешние обновления из трея в состоянии покоя по-прежнему синхронизируются;
     - при размонтировании компонента активный валидный debounce немедленно переводится в очередь сохранения, а не отбрасывается;
     - статусы «требуется перезапуск» (`networkRestartRequired`, `telegramRestartRequired`) сохраняются в `DesktopSession.Snapshot()` и не пропадают при переключении страниц или выгрузке/пересоздании WebView2 (сбрасываются при остановке/перезапуске компонента или кнопке «Позже» через `dismissRestart`).
   - В `Desktop/DesktopWindow.xaml.cs` и `Preview/web/src/App.tsx` унифицирован протокол `prepareRelease` (`mode: 'hide' | 'exit' | 'shutdown'`), `releaseAwaitUser` и `releaseResponse`:
     - полный выход (обычное закрытие без трея, «Выход» из контекстного меню трея, завершение при самообновлении) теперь запрашивает `flush()` до закрытия окна и выгрузки WebView2;
     - ошибки сохранения не проглатываются ни при смене страницы, ни при скрытии в трей, ни при полном выходе — пользователю предлагаются «Остаться», «Повторить» или «Перейти / Выйти без сохранения»;
     - несохранённые правки в открытом редакторе списков помечаются `data-unsaved="true"` и защищены подтверждением при выходе.
   - Добавлен реальный набор frontend-тестов `Preview/web/tests/autosave.test.mjs` (`npm test` через `esbuild` + `node --test`, без тяжёлых зависимостей): **10 / 10 тестов пройдено**.
2. **Диагностика WinDivert (разделы 7–9)**:
   - В `Services/DiagnosticsService.cs` реализованы нормализация NT-путей (`\??\`, `\GLOBAL??\`, `\SystemRoot\`, кавычки), каноническое сравнение пути каталога `bin` (без наивного `StartsWith`), быстрое чтение `dwWin32ExitCode` через `advapi32.dll` `QueryServiceStatus` без `sc.exe`, проверка PE-целостности `WinDivert.dll` + `WinDivert64.sys`/`WinDivert32.sys` и трёхуровневая оценка `EvaluateWinDivert`:
     - **Пройдено (`Success`)**: драйвер отсутствует в SCM при наличии файлов сборки; остановлен в текущей сборке; загружен из текущей сборки (включая сценарий владельца: `Running`, `StartMode: Disabled`, `winws` остановлен → *«Драйвер WinDivert загружен из текущей сборки Zapret. Признаков конфликта не обнаружено.»*, кнопка удаления не показывается);
     - **Внимание (`Warning`)**: драйвер из другой папки/сборки (без ложного утверждения о бинарной несовместимости), неопределённая принадлежность, переходное состояние, ошибка доступа/запроса SCM;
     - **Ошибка (`Error`)**: отсутствующие/повреждённые обязательные файлы или подтверждённый ненулевой код ошибки загрузки драйвера текущей сборки (исключая `0`, `1062`, `1077`).
   - Кнопка безопасного удаления показывается только для остановленной осиротевшей регистрации драйвера удалённой папки Zapret; активный драйвер, `StartMode` и драйверы сторонних программ никогда не изменяются и не удаляются.
3. **Редактор списков: кодировка, BOM, переносы строк и лимит поиска `100 000+` (разделы 10–11)**:
   - В `Desktop/DesktopSession.Network.cs` реализовано строгое UTF-8 декодирование (`throwOnInvalidBytes: true`) с детекцией UTF-16/UTF-32 и не-UTF-8 (например, Windows-1251) без тихой порчи символов через `U+FFFD` — для неподдерживаемых кодировок предлагается открыть файл в Блокноте.
   - Исправлено сохранение UTF-8 BOM (`0xEF, 0xBB, 0xBF` явно дописывается к `outBytes` при `hasBom == true`), сохранение исходных `CRLF`/`LF` (с обратным восстановлением `CRLF` после `<textarea>`), а `byteLength` и `SHA-256` `revision` вычисляются строго по фактически записанным байтам.
   - В `Preview/web/src/search-core.ts`, `VirtualListEditor.tsx` и `EditorFindBar.tsx` добавлено O(1)-обнаружение превышения лимита `100 000` совпадений: при >100 000 совпадений счётчик отображает `1/100 000+` с подсказкой об ограничении поиска.
4. **Лицензии, README и черновик release notes (разделы 12–13)**:
   - В `THIRD-PARTY-NOTICES.md` (встроен офлайн в EXE) уточнены версии (`React 19.2.7`, `React DOM 19.2.7`, `Scheduler 0.27.0`, `Lucide React 0.577.0`, `Microsoft.Web.WebView2 1.0.4370.26`, `System.ServiceProcess.ServiceController 10.0.5`, `.NET 10 Self-Contained Windows Runtime 10.0.10`), добавлены полные тексты `MICROSOFT .NET LIBRARY` и `THIRD-PARTY-NOTICES.TXT` из поставляемых пакетов `.NET 10.0.10` (без опоры только на внешнюю ссылку GitHub `main`).
   - В `README.md` скорректирован раздел «Важно про Защитник Windows» (проверка истории защиты и карантина, проверка официального источника, проверка целостности в «Диагностике», восстановление повреждённой установки через «Компоненты», без универсального совета добавлять всю папку в исключения и без отключения антивируса).
   - Подготовлен пользовательский черновик описания релиза: `docs/release-notes-v2.0.0-draft.md`.

### Результаты финальных проверок v2.0.0
- `npm run check` (`tsc --noEmit`): **0 ошибок**.
- `npm test` (`Preview/web/tests/autosave.test.mjs`): **10 / 10 тестов пройдено** (очередь автосохранения, busy-ожидание, stale snapshot, ошибка/retry, close-to-tray/full-exit, merge патчей Settings, unmount debounce, `100 000+` поиск).
- `dotnet test Tests\ZapretManager.Tests.csproj -c Release`: **131 / 131 тест пройден** (все 120 прежних + 11 новых в `Tests/Final200ReleaseTests.cs`).
- `git diff --check`: **0 замечаний**.
- **Финальные проверки на реальной Windows (изолированные копии + read-only проверки)**:
  - Прямое обновление с официального `Release\ZapretManager v1.1.0\ZapretManager.exe` → `Release\2.0.0\ZapretManager.exe`: скрытый readiness ack `status="ready", version="2.0.0", mode="hidden"` (`0` процессов WebView2); видимый React readiness ack на `WinSta0\Default` `status="ready", version="2.0.0", mode="visible-react"`; пользовательские файлы и настройки сохранены, служба в ручном режиме не создавалась.
  - Проверка обновлений `2.0.0` против актуального GitHub Release (`v1.1.0`): `IsUpdateAvailable = False` (`comparisonStatus = "ahead"`, понижение версии не предлагается).
  - Реальная read-only диагностика на системе владельца (`D:\Program Files\zapret-discord-youtube-1.10.4`, загруженный `WinDivert64.sys` с `StartMode: Disabled` без `winws.exe`): `Severity = Success`, `HasStaleWinDivert = False`, *«Драйвер WinDivert загружен из текущей сборки Zapret. Признаков конфликта не обнаружено.»*.
  - Реальное обновление и откат Flowseal на изолированной копии: `1.10.4 (Gen 1) → 2.0.0 (Gen 2) → 1.10.4 (Gen 1)`, пользовательский UTF-8 BOM список сохранён побайтово.
  - Реальная загрузка и транзакционная замена TG WS Proxy `1.12.0` на изолированной папке: `InstalledVer = 1.12.0.0`, резервная копия `.old` создана корректно.
  - Запуск `Release\2.0.0\ZapretManager.exe` из пустой папки в классическом WPF fallback (`--legacy-ui`): окно открылось без внешних зависимостей.
  - Целостность живой системы: `WinDivert` `ImagePath`, `D:\Program Files\zapret-discord-youtube-1.10.4\lists\ipset-all.txt` (`543,905` байт), `%LOCALAPPDATA%\ZapretManager\settings.json` не изменялись.

### Оставшиеся известные ограничения (зафиксированы честно)
- Неизменяемый updater уже выпущенной `ZapretManager v1.1.0` не проверяет SHA-256, удаляет `.old` через фиксированные 2 секунды, не ждёт readiness ack и не гарантирует полный откат на стороне `v1.1.0`; новая транзакционная схема начинает действовать со всех обновлений начиная с `v2.0.0`.
- Восстановление состояния службы при прямом переходе с `v1.1.0` опирается на журнал старого updater и события SCM (эвристика без изменения бинарника `v1.1.0`).
- Полноценное интерактивное прокликивание всех экранов `2.0.0` на рабочем столе было приостановлено, так как владелец активно вводил текст в другом окне; управление `windows-mcp` немедленно освобождено, при этом сам запуск `Release\2.0.0\ZapretManager.exe` с `visible-react` ack на `WinSta0\Default` и все 141 автоматический тест (131 C# + 10 frontend) подтверждены.

---

## План развития ZapretManager 2.1 (Roadmap — не входит в 2.0.0)

Зафиксированы согласованные направления развития следующей минорной версии `2.1` (в `2.0.0` сознательно не включались):
- быстрая фоновая диагностика;
- расширенная диагностика DNS и IPv6;
- обнаружение Fake IP;
- обнаружение конфликтующих установок и менеджеров;
- проверка конфликтующего автозапуска;
- контекстное восстановление повреждённых компонентов;
- безопасные и обратимые исправления;
- красная или жёлтая точка возле вкладки «Диагностика»;
- обезличенный отчёт для поддержки;
- обнаружение запуска из временного каталога архива.

Явные ограничения дизайна (сохраняются и для `2.1`):
- не добавлять блок проблем на главной странице («Обзор»);
- не проверять папку «Загрузки»;
- не копировать исходники сторонних конкурирующих проектов.


---

## Последнее исправление перед публикацией 2.0.0 (самообновление и удаление через GUI)

- **Актуальная финальная сборка**: `Release\2.0.0\ZapretManager.exe`
- **Версия PE**: `ProductVersion = 2.0.0`, `FileVersion = 2.0.0.0`, `AssemblyVersion = 2.0.0.0`
- **Размер**: `76,671,869` байт (`73.12 MB`, Single-File Self-Contained `win-x64`)
- **SHA-256**: `70296C22D626D0826AB7D46EDC05D5BCAA4C3626BEAEB1DE28EB5EF1CB2E880C`
- **Предыдущая сборка 2.0.0 (сохранена как техническая точка восстановления)**: `Release\2.0.0-pre-selfupdate-fix\ZapretManager.exe` (`SHA-256: 7FB2260983C86B7F558FA18C9E2181C68315F43F0E8A2D23FCE240E0C5BE1DCE`)

### Причина проблемы и исправление
- При нажатии «Обновить» / «Удалить программу» в React-интерфейсе выполнялась блокирующая операция `component` (`_activeOperation != null`), внутри которой синхронно вызывался `ShutdownRequested?.Invoke()` → `Dispatcher.Invoke(Close)` до выхода из `ExecuteRequestAsync`; `OnClosing` видел `HasBlockingNonSaveOperation == true`, отменял закрытие окна и показывал предупреждение, из-за чего внешний updater продолжал ждать завершения процесса, а по истечении цикла ожидания не проверял, действительно ли процесс завершился.
- Исправлено:
  1. В `Desktop/DesktopSession.cs`, `Desktop/DesktopSession.Telegram.cs` и `Desktop/DesktopWindow.xaml.cs` добавлен предварительный handshake `PrepareForShutdownAsync` (`PrepareForShutdownFromHostAsync`) до фиксации состояния (`CaptureManagerState`) и до запуска внешнего updater (`LaunchTransactionalUpdateAsync`) или `ProgramRemovalService`: сначала скачивается и проверяется новый EXE, затем завершается очередь автосохранения React (`prepareRelease` `mode="shutdown"`) и C# `_settingsRequestGate`, при отказе/ошибке сохранения операция безопасно отменяется с очисткой staging без запуска updater.
  2. Во время `PrepareForShutdownFromHostAsync` допускается завершение ожидающего `saveNetwork` без взаимной блокировки с внешней операцией `component`.
  3. После запуска updater/удаления `ShutdownRequested` планирует подтверждённое штатное завершение (`CompleteConfirmedShutdown` с `_exitConfirmed = true`) после выхода из `ExecuteRequestAsync` без отключения защиты `HasBlockingNonSaveOperation` для остальных операций и без принудительного `Kill`.
  4. В `Services/ManagerUpdateService.cs` и `Services/ProgramRemovalService.cs` добавлена явная проверка завершения основного процесса по таймауту (`ProcessExitTimeoutSeconds`, по умолчанию 60 с): если основной процесс не завершился, updater безопасно отменяет транзакцию (`AbortedProcessRunning`) **до** остановки службы и **до** любых изменений файлов, не запуская дублирующий экземпляр и не убивая работающий процесс.

### Проверки
- **Реальное самообновление через кнопку «Обновить» нового React-интерфейса** на изолированной копии (`ZAPRETMANAGER_APPDATA_ROOT`, локальный loopback HTTP-сервер с тестовым кандидатом `2.0.1`):
  - на странице «Настройки» включено «Сворачивание в трей» → автосохранено в `settings.json`;
  - на странице «Компоненты» нажато «Обновить» → подтверждено «Обновить ZapretManager до 2.0.1?»;
  - исходный процесс `2.0.0` (`PID 25072`) штатно завершился за `< 100 мс` без зависания и блокировок;
  - updater заменил EXE на `2.0.1` (`SHA-256: 0F1D9290E2E5965312B3C1D17725F7D97CD542C3AB3C20E1F31C1F763894A0D3`), запустил `2.0.1` (`PID 37384`), получил readiness ack (`version=2.0.1; mode=visible-react`), подтвердил транзакцию и удалил временный `.old` и staging за `1.46 с`;
  - настройка `MinimizeToTrayEnabled = true` сохранилась, `ZapretManager.exe.old` удалён;
  - живая установка, `WinDivert`, `ipset-all.txt` (`543,905` байт) и `%LOCALAPPDATA%\ZapretManager\settings.json` (`SHA-256: E0B4DFD4...`) не изменялись.
- **Автоматические тесты**: `134 / 134` C# (`dotnet test -c Release`, включая 3 новых теста в `Tests/Final200ReleaseTests.cs`: отмена самообновления при отказе `PrepareForShutdownAsync`, отмена удаления при отказе `PrepareForShutdownAsync`, безопасная отмена updater при незавершившемся основном процессе) + `10 / 10` frontend (`npm test`) + `tsc --noEmit` (`0` ошибок).
