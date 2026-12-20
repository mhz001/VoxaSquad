# VoxaSquad

Мини-приложение для общения между игроками/друзьями (аналог TeamSpeak/Discord, мини-версия):
**общие голосовые и текстовые каналы + авторизация**.
Сервер — Python (Debian для прода, Windows для теста), клиент — C# (Windows).

## Статус
- ✅ Сервер: регистрация/логин (Argon2id + JWT), роли (guest/member/admin),
  3 канала (admin переименовывает), текстовый чат (история 500), голосовой relay (opus, только member/admin)
- ✅ Клиент (C#): WinForms, голос (RNNoise + opus), текст, авто-реконнект, один exe

## Документация
- `server/README.md` — установка, деплой на Debian (systemd), протокол WS
- `server/README_WINDOWS.md` — запуск сервера на Windows для теста (без изменений кода)
- `src/client/VoxaSquad.Client/README.md` — сборка exe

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
- **Гостевая регистрация без пароля**: «Присоединиться» — любой вводит имя и попадает в
  гостевую группу (пишет в чат, не голосит). Гостя повышает админ в панели админа.
- **Админ**: первый зарегистрированный через «Регистрация» пользователь — admin (пароль).
  Вход для админа — «Войти (админ)»; токен живёт **7 дней**, сессия восстанавливается
  автоматически при запуске клиента — пароль вводить больше не нужно.
- **Член (member)**: гостя повысил админ → входит с тем же именем (без пароля).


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
В клиенте: адрес сервера `127.0.0.1:56921` → зарегистрируйтесь/войдите.

## Сборка клиентского exe (Windows, один файл)
```powershell
cd src\client\VoxaSquad.Client
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -o dist
# dist\VoxaSquad.Client.exe — единственный файл для клиента
```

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
