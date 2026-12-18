# VoxaSquad

Мини-приложение для общения между игроками/друзьями (аналог TeamSpeak/Discord, мини-версия):
**общие голосовые и текстовые каналы + авторизация**.
Серверная часть — Python, десктопный клиент — C# (Windows).

## Статус
- ✅ Сервер: регистрация/логин (Argon2id + JWT), роли (guest/member/admin),
  3 канала (admin переименовывает), текстовый чат (история 500), голосовой relay (opus, только member/admin)
- ⬜ Десктопный клиент (C#, RNNoise, opus, один exe) — в разработке

## Документация
- `server/README.md` — установка, деплой на Debian (systemd), протокол WS
- Архитектура дискутируется в плане: relay через WebSocket, SQLite, без Docker

## Быстрый запуск (разработка)
```bash
cd server
python -m venv .venv
.venv/bin/pip install -r requirements.txt
.venv/bin/python -m app
```
Первый зарегистрированный пользователь — автоматически `admin`.

Тесты сервера:
```bash
.venv/bin/python tests/test_server.py
```
