# Windows — запуск сервера для теста

Сервер напишан на чистом Python — для Windows всё работает без изменений с кодом.

## Запуск (Windows)
```powershell
cd server
python -m venv .venv
.venv\Scripts\pip install -r requirements.txt
.venv\Scripts\python -m app
```
Первая проверка:
```powershell
curl.exe -X POST http://127.0.0.1:56921/register -H "Content-Type: application/json" -d '{"username":"testadmin","password":"password123"}'
```
или в клиентский экшен: запустите `dist\VoxaSquad.Client.exe`, адрес сервера `127.0.0.1:56921`.

## Файрвол Windows
Для **тестирования на одной машине** (клиент + сервер на одном ПК) firewall не мешает,
так как всё идёт по `127.0.0.1`.
Для **второго клиента на другом ПК** нужно разрешить Inbound TCP 56921
(Настройка:
  Пуск → Панель управления → Брандмауэр Windows → Правила для входящих соединений →
  Создать правило → Порт → TCP 56921 → Разрешить подключение).

## Linux для прода
Остальная инструкция в `server/README.md` (systemd, порт 56921).
