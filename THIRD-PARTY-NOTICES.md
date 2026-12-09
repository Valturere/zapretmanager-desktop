# Сторонние проекты, лицензии и авторские уведомления (THIRD-PARTY-NOTICES)

**ZapretManager — независимый проект и не является официальной частью Flowseal или Zapret.**

Настоящий документ описывает фактические лицензии:
1. адаптированного исходного кода, включённого в ZapretManager;
2. библиотек, включённых непосредственно в поставку `ZapretManager.exe`;
3. внешних upstream-проектов, которые скачиваются отдельно из официальных источников и не встроены в `ZapretManager.exe`.

---

## Статус лицензирования ZapretManager

- В текущей ветке разработки корневой файл `LICENSE` ожидает окончательного утверждения владельцем проекта перед публикацией стабильного релиза `v2.0.0`.
- В состав нового веб-интерфейса (`Preview/web/src/ui/Select.tsx`, `Preview/web/src/ui/ScrollArea.tsx`) включены адаптированные компоненты интерфейса **FrameFlow**, распространяемые по лицензии **GNU General Public License v3.0 (GPL-3.0)**. Полный текст GPL-3.0 встроен в `ZapretManager.exe` и доступен без подключения к интернету.
- Все остальные включённые в сборку библиотеки (MIT, ISC, 3-clause BSD) совместимы с распространением объединённого произведения на условиях GNU GPL v3.0.

---

## 1. Адаптированный исходный код в составе ZapretManager

### FrameFlow UI Controls (`Select`, `ScrollArea`)
- **Файлы**: `Preview/web/src/ui/Select.tsx`, `Preview/web/src/ui/ScrollArea.tsx`
- **Источник**: адаптировано из `src/app/ui/Controls.tsx` проекта FrameFlow
- **Лицензия**: **GNU General Public License v3.0 (GPL-3.0)**
- **Полный текст**: встроен офлайн в приложении (вкладка «GNU GPL v3.0 (FrameFlow UI)» / `Preview/FrameFlow-LICENSE.txt`).

---

## 2. Библиотеки, включённые непосредственно в ZapretManager.exe

### React и React DOM (`19.2.7`)
- **Лицензия**: MIT License
- **Copyright**: `Copyright (c) Meta Platforms, Inc. and affiliates.`

```text
MIT License

Copyright (c) Meta Platforms, Inc. and affiliates.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### Lucide React (`0.577.0`)
- **Лицензия**: ISC License (отдельные иконки на основе Feather — MIT License)
- **Copyright**: `Copyright (c) Lucide Contributors 2026`; portions `Copyright (c) Cole Bemis 2013-2026`

```text
ISC License

Copyright (c) for portions of Lucide are held by Cole Bemis 2013-2026 as part of Feather (MIT).
All other copyright (c) for Lucide are held by Lucide Contributors 2026.

Permission to use, copy, modify, and/or distribute this software for any
purpose with or without fee is hereby granted, provided that the above
copyright notice and this permission notice appear in all copies.

THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES
WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF
MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR
ANY SPECIAL, DIRECT, INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES
WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN
ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF
OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.
```

### Microsoft Edge WebView2 SDK (`Microsoft.Web.WebView2` `1.0.4370.26`, включая `WebView2Loader.dll`)
- **Лицензия**: Microsoft BSD-3-Clause Redistribution License
- **Copyright**: `Copyright (C) Microsoft Corporation. All rights reserved.`

```text
Copyright (C) Microsoft Corporation. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * The name of Microsoft Corporation, or the names of its
contributors may not be used to endorse or promote products derived from
this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### .NET 10 Runtime и `System.ServiceProcess.ServiceController` (`10.0.5`)
- **Лицензия**: MIT License
- **Copyright**: `Copyright (c) .NET Foundation and Contributors`

```text
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

---

## 3. Внешние проекты (скачиваются отдельно из официального upstream)

Перечисленные ниже проекты **не встроены** в `ZapretManager.exe`. ZapretManager взаимодействует с ними как независимая оболочка управления, загружая релизы и данные по запросу пользователя из официальных репозиториев их авторов:

1. **Flowseal/zapret-discord-youtube** — управляемая сборка Zapret для Windows
   - Репозиторий: https://github.com/Flowseal/zapret-discord-youtube
   - Лицензия (`LICENSE.txt`): **MIT License** (`Copyright (c) 2016-2026 bol-van`, `Copyright (c) 2024-2026 Flowseal`)

2. **Flowseal/tg-ws-proxy** — Telegram Proxy (`TgWsProxy`)
   - Репозиторий: https://github.com/Flowseal/tg-ws-proxy
   - Лицензия (`LICENSE`): **MIT License** (`Copyright (c) 2026 Flowseal`)

3. **bol-van/zapret** — оригинальный проект Zapret (`winws`)
   - Репозиторий: https://github.com/bol-van/zapret
   - Лицензия (`docs/LICENSE.txt`): **MIT License** (`Copyright (c) 2016-2024 bol-van`)

4. **bol-van/zapret2** — ядро второго поколения (`winws2` / Lua)
   - Репозиторий: https://github.com/bol-van/zapret2
   - Лицензия (`docs/LICENSE.txt`): **MIT License** (`Copyright (c) 2016-2026 bol-van`)

5. **basil00/WinDivert** — сетевой драйвер перехвата пакетов (входит в состав внешней сборки Flowseal/Zapret)
   - Репозиторий: https://github.com/basil00/WinDivert
   - Лицензия (`LICENSE`): двойная лицензия **GNU LGPL v3.0** или **GNU GPL v2.0**

6. **hyperion-cs/dpi-checkers** — набор тестовых целей TCP 16–20 (`suite.v2.json`, загружается при проверке TCP 16–20)
   - Репозиторий: https://github.com/hyperion-cs/dpi-checkers
   - Лицензия (`LICENSE`): **Apache License 2.0**
