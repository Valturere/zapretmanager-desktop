# Проверки совместимости

```powershell
dotnet test Tests/ZapretManager.Tests.csproj -c Release
dotnet run --project Tests/UiSmoke/UiSmoke.csproj -c Release
dotnet run --project Tests/UiSmoke/UiSmoke.csproj -c Release -- --light
```

Unit tests используют уникальные временные каталоги. Проверка rollback дополнительно использует отдельный ключ хранилища предыдущей версии, вычисленный только для временного каталога; рабочие установки и Windows-службы не запускаются.

UI smoke отображает настоящий скомпилированный MainWindow с синтетическими данными, без запуска MainViewModel, изменения настроек, реестра и сети. Проверять страницы Telegram / Proxy, DNS и инструменты и раскрываемые параметры TG в Настройках. Команды изменения фейков в этом окне ничего не записывают.

Upstream при подготовке v1.1.0: zapret-discord-youtube 1.10.2 и tg-ws-proxy v1.10.1. ACTIVE-файлы release ZIP совпадают с файлами release-тега; targets отличается только CRLF/LF, что учитывается при сравнении. Сетевые обходы и переустановка реальной службы в автоматические тесты не входят.
