# AGENTS.md — VoxaSquad

## Процессы: не убивать чужие `python.exe`

На этой машине одновременно могут работать другие Python-процессы, в том числе
локальный сервер Basalt (`serve.server`, порт 8080), который является
`python.exe`. Никогда не останавливай процессы по имени:

- не запускать `taskkill /F /IM python.exe`, `taskkill /F /IM pythonw.exe`;
- не использовать `Stop-Process -Name python`, `Get-Process python | Stop-Process`;
- не убивать все процессы по маске `python*` в PowerShell, Python (`psutil`,
  `os.kill`, `subprocess`) или других оболочках.

Останавливай только свой процесс по PID:

- если сервер запущен из своего кода/скрипта — сохрани `Popen.pid` и заверши
  `proc.terminate()` / `proc.kill()`;
- если PID неизвестен — найди процесс по порту VoxaSquad (по умолчанию `56921`)
  и убей только его:

```powershell
Get-NetTCPConnection -LocalPort 56921 -State Listen |
  ForEach-Object { Stop-Process -Id $_.OwningProcess -Force }
```

```cmd
for /f "tokens=5" %a in ('netstat -ano ^| findstr ":56921 " ^| findstr LISTENING') do taskkill /PID %a /F
```

Перед остановкой по PID проверь, что это действительно процесс VoxaSquad
(`Get-CimInstance Win32_Process -Filter "ProcessId=<pid>"` → командная строка
содержит `-m app` или путь `VoxaSquad`), а не посторонний сервис.

## Запуск сервера для теста

```powershell
cd server
.venv\Scripts\python -m app
```

Порт по умолчанию — `56921`, переопределяется переменной `VOXA_PORT` или
аргументом `server\start-windows.bat 60000`.
