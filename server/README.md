# VoxaSquad — сервер

Мини-сервер для голосового и текстового чата (авторизация, роли, каналы, приглашения).
Однопользовательский/маленький прод-сервер: 1 процесс, SQLite, без Docker.

## Требования
- Python 3.12+ (проверен на 3.14)
- Сеть по TCP (порт 56921 по умолчанию)
- Debian для прода / Windows для локального теста

## Быстрый старт (Windows/Linux)
```bash
cd server
python -m venv .venv
.venv/bin/pip install -r requirements.txt          # Windows: .venv\Scripts\pip install -r requirements.txt
.venv/bin/python -m app                            # Windows: .venv\Scripts\python -m app
```
Первый зарегистрированный пользователь автоматически становится `admin`.

## Запуск под systemd (Debian/Linux)
Подготовка (один раз):
```bash
sudo apt update && sudo apt install -y python3 python3-venv python3-pip
sudo useradd --system --home /opt/voxa --shell /usr/sbin/nologin voxa
sudo mkdir -p /opt/voxa/server
# код без __pycache__ (с dev-машины):
#   scp server/app/*.py server/requirements.txt root@<server>:/opt/voxa/server/
#   или tar -c --exclude=__pycache__ -C server app requirements.txt | ssh ... 'tar -x -C /opt/voxa/server'
sudo -u voxa python3 -m venv /opt/voxa/server/.venv
sudo -u voxa /opt/voxa/server/.venv/bin/pip install --no-cache-dir -r /opt/voxa/server/requirements.txt
# секрет JWT (подставить в unit ниже вместо change-me-in-production):
python3 -c "import secrets; print(secrets.token_hex(32))"
sudo ufw allow 56921/tcp   # если ufw активен; на OpenWrt — см. deploy/openwrt-install.md
```
На glibc x86_64 все зависимости ставятся из готовых wheel'ов (gcc не нужен),
хешинг паролей — stdlib scrypt: нативных модулей нет.

```ini
# /etc/systemd/system/voxa.service
[Unit]
Description=VoxaSquad server
After=network.target

[Service]
Type=simple
User=voxa
WorkingDirectory=/opt/voxa/server
Environment=VOXA_HOST=0.0.0.0
Environment=VOXA_PORT=56921
Environment=VOXA_DB=/opt/voxa/server/voxa.db
Environment=VOXA_JWT_SECRET=change-me-in-production
ExecStart=/opt/voxa/server/.venv/bin/python -m app
Restart=always
RestartSec=3

[Install]
WantedBy=multi-user.target
```
```bash
systemctl daemon-reload
systemctl enable --now voxa
journalctl -u voxa -f        # логи сервера
```

## Windows для локального теста
См. `README_WINDOWS.md` — запуск сервера из `server\.venv`, без изменений кода.

## Переменные окружения
| Переменная | По умолчанию | Описание |
|---|---|---|
| `VOXA_HOST` | `0.0.0.0` | Адрес прослушивания |
| `VOXA_PORT` | `56921` | Порт (непопулярная зона 49152–65535) |
| `VOXA_DB` | `./voxa.db` | Путь к SQLite |
| `VOXA_JWT_SECRET` | `dev-secret-change-me` | Секрет подписи JWT (обязательно сменить в проде) |

## HTTP API
| Метод | Путь | Auth | Описание |
|---|---|---|---|
| POST | `/register` | — | `{username, password}` → `201 {id, username, role}` |
| POST | `/login` | — | `{username, password}` → `{token, username, role, id}` |
| GET | `/me` | Bearer JWT | Текущий пользователь |
| GET | `/channels` | Bearer JWT | Список каналов |
| POST | `/admin/promote` | admin | `{username}` → повышает гостя до member |
| POST | `/admin/rename-channel` | admin | `{channel_id, name}` → переименование канала (+ broadcast в WS) |

## WebSocket `/ws?token=<JWT>`
Сначала клиент получает `welcome {user, channels}`.

**Join канала**: `{"type":"join","channel_id":N}`
→ ответ `joined {channel_id, name, history:[...]}` (последние 50 сообщений)

**Текст**: `{"type":"chat","text":"..."}`
→ broadcast всем в канале, хранится в SQLite (лимит 500 на канал).
Гостевая учетка имеет доступ к тексту.

**Голос (opus binary)**: бинарный фрейм с opus-аудио.
Только member/admin. Сервер пересылает всем остальным в том же канале.

**События от сервера**:
- `channel_renamed {channel_id, name}` — после успешного переименования канала админом

**Ошибки**: `{"type":"error","error":"..."}`

## Структура
```
server/
  app/
    config.py     # конфиг
    db.py         # SQLite (aiosqlite): users, channels, messages
    auth.py       # scrypt (stdlib hashlib) + JWT
    routes.py     # HTTP handlers + auth middleware
    ws.py         # WebSocket handlers
    app.py        # app factory + lifecycle
    __main__.py   # python -m app
  tests/
    test_server.py  # E2E: register/login/channels/voice
  requirements.txt
```
## Тесты
```bash
cd server
.venv/bin/python tests/test_server.py    # Windows: .venv\Scripts\python.exe tests/test_server.py
```
