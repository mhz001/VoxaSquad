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

Тесты сервера:
```bash
cd server
.venv/bin/python tests/test_server.py
```
