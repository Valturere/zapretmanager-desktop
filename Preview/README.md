# ZapretManager 2.0 Preview

Отдельное окно Windows с WebView2 и интерфейсом на React. Сценарий в боковой панели подставляет демонстрационные данные. Правки параметров хранятся до завершения процесса Preview или загрузки нового сценария. Цветовая тема сохраняется при переключении сценариев.

## Сборка и запуск

Из корня репозитория в PowerShell. Нужны .NET 10 SDK и Node.js для сборки. Готовая папка запуска требует .NET Desktop Runtime 10 x64 и Microsoft Edge WebView2 Runtime.

```powershell
npm --prefix Preview/web ci
npm --prefix Preview/web run check
dotnet publish Preview/ZapretManager.UI.Preview.csproj -c Release -r win-x64 --self-contained false -o Release/UI-Preview
Start-Process -FilePath 'Release/UI-Preview/ZapretManager.UI.Preview.exe'
```

Файлы из `Release/UI-Preview` образуют одну сборку. WebView2 читает локальные ресурсы из папки `ui`. Его профиль находится в `%LOCALAPPDATA%\ZapretManager.UI.Preview`.

## Подключение backend

`web/src/contract.ts` задаёт операции и интерфейс адаптера. `mock.ts` реализует переходы и проверки по таймерам. Страницы обращаются к адаптеру через контекст React. Хост загружает локальный интерфейс и принимает сообщения об оформлении, готовности, сохранении снимка при выгрузке и открытии ссылок по фиксированным идентификаторам.

Пункт **Preview → Освободить интерфейс** удаляет контрол WebView2. Хост держит снимок демонстрационных данных и текущую страницу только в памяти. Кнопка **Открыть интерфейс** создаёт новый контрол и восстанавливает снимок. Перед выгрузкой завершите активные проверки, закройте диалоги и сохраните или отмените правки. Сворачивание окна оставляет контрол загруженным.

В production приложение может владеть состоянием и операциями независимо от окна. WebView2 можно создавать при открытии окна, а при его закрытии освобождать контрол. Новый экземпляр получит актуальный снимок и подпишется на изменения через типизированный транспорт.

## FrameFlow

Поведение Select, ScrollArea и локальный виртуальный хост адаптированы из [FrameFlow](https://github.com/Valturere/FrameFlow), локальная ветка `local/nr-rc6-integration`, коммит `04efa1b`. Лицензия FrameFlow находится в `FrameFlow-LICENSE.txt`. Иконки интерфейса от [Lucide](https://lucide.dev/license).
