# VoxaSquad — десктопный клиент (Windows)

WinForms-приложение. Один файл `.exe`, без внешних зависимостей для пользователя
(зависимость runtime: .NET Windows Desktop Runtime — либо self-contained build).

## Стек
- **UI**: C# / WinForms (отложенная версия — «современный» дизайн)
- **Звук захвата**: NAudio (WASAPI, shared share)
- **Шумоподавление**: RNNoise (официальная библиотека) через `YellowDogMan.RRNoise.NET` —
  поставляется prebuilt `rnnoise.dll` в package (win-x64, win-x86)
- **Кодек**: opus (OpusSharp — native opus binaries)
- **Сеть**: `System.Net.WebSockets.ClientWebSocket` + JSON/binary
- **Хост**: клиент присоединяется по IP сервера `http://host:56921`

## Структура
```
src/client/VoxaSquad.Client/
  Program.cs          — точка входа
  MainForm.cs         — UI: вход/регистрация, каналы, чат, голос, админ-панель
  Settings.cs         — сохранение настроек (%APPDATA%\VoxaSquad\settings.json; токены — DPAPI)
  ServerApi.cs        — HTTP: register/login/refresh/logout/ws-ticket/channels/admin
  WsClient.cs         — WebSocket: connect, JSON + binary frames
  AudioPipeline.cs    — mic → RNNoise → opus → WS; inbound: decode → speakers
  Rnnoise.cs          — P/Invoke-обёртка над rnnoise.dll (graceful fallback)
```

## Сборка (разработка)
```bash
dotnet build
```

## Self-contained exe «один файл» (для пользователя)
```bash
dotnet publish -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o dist
```
Результат: `dist/VoxaSquad.Client.exe` (~90–120 Мб, включает .NET + аудио/кодек/rnnoise).

## Протокол (клиент → сервер)
- **WS handshake**: `POST /ws-ticket` (Bearer) → одноразовый тикет → `/ws?ticket=...`
- **JOIN**: `{"type":"join","channel_id":N}` (после входа, выбирая канал)
- **CHAT**: `{"type":"chat","text":"..."}`
- **VOICE**: бинарный opus-фрейм (только member/admin); сервер пересылает его с 6-байтным
  big-endian префиксом `sender_id:uint32 + seq:uint16` — клиент декодирует per-sender
  декодером и при пропуске `seq` вызывает opus PLC (до 200 мс)
- **welcome/joined**: ответ сервера с историей сообщений (последние 50)
- **role**: `{"type":"role","user":{...}}` — сервер уведомляет о смене роли пользователя

## Тестовые данные
Логин: первый созданный пользователь становится `admin` (тот же server bootstrap).
Остальные — гости; админ повышает их в member (для доступа к голосу).

## Что НЕ покрыто в первой итерации
- Пер-кабельный UI настройки (гейн, устройство ввода/вывода)
- Список «кто в голосе»
- Поддержка macOS/Linux (это Windows-клиент)
