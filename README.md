# VoxaSquad

Мини-приложение для общения между игроками/друзьями (аналог TeamSpeak/Discord, мини-версия):
**общие голосовые и текстовые каналы + авторизация**.
Сервер — Python (Debian для прода, Windows для теста), клиент — C# (Windows).

![Клиент VoxaSquad](docs/voxa-main.png)

## Статус
- ✅ Сервер: регистрация/логин (scrypt из stdlib + JWT), роли (guest/member/admin),
  3 канала (admin переименовывает), текстовый чат (хранит до 500 на канал, в клиент отдают последние 50), голосовой relay (opus, только member/admin)
- ✅ Клиент (C#): WinForms, голос (RNNoise + opus), текст, авто-реконнект, один exe

## Документация
- `server/README.md` — установка, деплой на Debian (systemd), протокол WS
- `server/README_WINDOWS.md` — запуск сервера на Windows для теста (без изменений кода)
- `src/client/VoxaSquad.Client/README.md` — сборка exe
- `deploy/tls.md` — HTTPS/WSS через Caddy/nginx
- `deploy/openwrt-install.md` — установка на роутер OpenWrt

## Запуск сервера на Windows (бат-файл)
```bat
server\start-windows.bat
```
Первый запуск создаст `.venv` и поставит зависимости. Можно передать порт аргументом:
```bat
server\start-windows.bat 60000
```
Файл сохранён в кодировке **CP866** (кириллица в консоли Windows без `chcp`).

## Аккаунты и вход
- **Пароль нужен всем**: регистрация («Регистрация») или вход («Войти»). Первый
  зарегистрированный пользователь автоматически становится **admin**.
- **Гость → член**: новые регистрации — гости (только текст); админ повышает их
  в member (текст + голос) через панель админа. Роль хранится в БД (`users.role`),
  клиент всегда берёт её с сервера.
- **Защищённый аккаунт `Admin`**: root-админ с флагом `protected` в БД. Его нельзя
  понизить/изменить через API (promotion отказывает protected-юзерам), имя занято
  без учёта регистра (`admin`/`ADMIN` зарегистрировать отдельно нельзя).
- **Пароль вводить один раз**: после входа клиент сохраняет refresh-токен (JWT, 90 дней) в `%APPDATA%\VoxaSquad\settings.json`
  и при следующем запуске молча продлевает сессию через `/auth/refresh`. Пароль в
  настройках НЕ хранится; access-токен живёт 24 ч, refresh-токен одноразовый и ротируется при каждом
  обновлении (старый сразу отзывается), при выходе клиент отзывает его через `/auth/logout`
  (и сервер сразу гасит выданные ранее access-токены). Токены на диске шифруются DPAPI
  (текущий пользователь Windows). Смена роли применяется на сервере сразу (роль читается из БД,
  не из токена) и приходит клиенту по WS. WS подключается по одноразовому короткому тикету
  (`/ws-ticket`), сам JWT в URL не попадает. Если refresh-токен протух — клиент просит пароль один раз;
  если сервер временно недоступен на старте — повторяет вход каждые 15 с.
- **Шифрование**: сервер слушает HTTP/WS; для прода ставится за TLS-прокси (Caddy/nginx —
  см. `deploy/tls.md`), клиент сам переходит на `https://`/`wss://` по адресу сервера.
  Клиент предупреждает в статусбаре, если адрес задан как `http://` не на localhost.


## Быстрый старт (Windows, для теста)
```powershell
cd server
python -m venv .venv
.venv\Scripts\pip install -r requirements.txt
.venv\Scripts\python -m app
# другой терминал:
cd src\client\VoxaSquad.Client
dotnet run    # или собранный dist\VoxaSquad.Client.exe
```
Первый зарегистрированный пользователь — автоматически `admin`.
В клиенте: адрес сервера по умолчанию `https://mhz.crabdance.com` (DDNS на WAN IP роутера, TLS от Let's Encrypt через Caddy; в LAN тоже работает). Можно выбрать другой адрес из комбобокса истории → зарегистрируйтесь/войдите.

## Сборка клиентского exe (Windows, один файл)
```powershell
cd src\client\VoxaSquad.Client
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -o dist
# dist\VoxaSquad.Client.exe — единственный файл для клиента
```

Лёгкий вариант **без bundle .NET runtime** (exe несколько МБ вместо ~52 МБ, но на целевом ПК
должна быть установлена .NET 10 Desktop Runtime) — `build-client.bat` в корне репо:
→ `dist-lite\VoxaSquad.Client.exe`.

Тяжёлый вариант (self-contained, ~52 МБ, runtime на целевом ПК **не** нужен) —
`build-client-full.bat` в корне репо: → `dist\VoxaSquad.Client.exe`.

## Разработка: LSP (подсветка/типы)

**Python-сервер** — pyright:
- Установлен в `server/.venv` (`pip install pyright`); конфиг в корне репо (`pyrightconfig.json`)
- Запуск из корня репо: `server/.venv/Scripts/pyright` (Windows) или `server/.venv/bin/pyright` (Linux)
- VS Code: расширение `ms-python.pyright` (см. `.vscode/extensions.json`) — pyright подхватывает
  `pyrightconfig.json` автоматически

**C# клиент** — OmniSharp (идёт с расширением `ms-dotnettools.csharp`):
- Подсветка/автодополнение/переход по определению в VS Code
- Для строгих проверок перед коммитом: `dotnet build src/client/VoxaSquad.Client`

**VS Code**: `File → Reopen Folder` или `Ctrl+Shift+P → "Extensions: Show Recommended Extensions"` —
рекомендованные расширения появятся автоматически.

## Тесты сервера:
```bash
cd server
.venv/bin/python tests/test_server.py
```

## Self-check клиента (без внешних зависимостей):
```bash
dotnet run --project tests/ClientSelfCheck/ClientSelfCheck.csproj
# проверяет: URL/ws/wss, сборку фрагментированных WS-сообщений (40 КБ),
# битые JSON-кадры, параллельные отправки (50 шт.)
```

## Почему WinForms и почему не планируем rewrite

Решение зафиксировано после обсуждения «веса» и вида клиента.

- **Вес не в коде.** exe ~52 МБ — это self-contained bundle .NET runtime; само приложение — десятки килобайт. Тяжёлое в голосе делают нативные C-библиотеки (libopus, RNNoise, WASAPI), managed-часть тонкая.
- **Native AOT** (нативный exe без runtime): WinForms, WPF и WinUI его не поддерживают; официально — только Avalonia. Значит «лёгкий клиент на C#» = rewrite UI-слоя на Avalonia с умеренной экономией размера (~15–30 МБ) и современным видом.
- **C++/Rust** рассматривались: exe действительно маленький (2–15 МБ), но это полный rewrite протокола + аудио + UI ради проекта на ~10 человек — не оправдано.
- **WinUI отклонён**: нет AOT, требует Windows App SDK runtime на «голой» Windows (противоречит «один exe без установки»), экосистема замедляется.
- **Итог: оставляем как есть.** Клиент работает, голосовой пайплайн проверен живьём; 52 МБ — разовая цена на каждый ПК.
- **Lock-in нет**: `ServerApi`, `WsClient`, `AudioPipeline`, `Rnnoise` не зависят от UI — если красота/размер станут приоритетом, Avalonia-порт переиспользует всё кроме слоя интерфейса. Решение можно откладывать на любой срок.
