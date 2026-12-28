# Установка сервера VoxaSquad на OpenWrt (Flint 2 / GL-MT6000 и подобные)

Проверено на Flint 2 (GL-MT6000): OpenWrt 25.12.6, aarch64_cortex-a53, пакетный менеджер `apk`,
RAM ~1 ГБ, overlay ~7 ГБ. Серверу хватает ~50 МБ RAM и ~40 МБ диска — железо избыточно, запас огромный.

## Почему gcc-вариант

В репозитории OpenWrt **нет пакета aiohttp** (`apk search aiohttp` пуст), а он тянет C-расширения
(multidict/yarl/frozenlist). Поэтому aiohttp ставится pip'ом из sdist и один раз компилируется на
устройстве (quad-core A53 @2 GHz — пара минут, единоразово). Остальные зависимости
(aiosqlite, PyJWT) — чистый Python, ставятся без компиляции. Хешинг паролей —
hashlib.scrypt из stdlib: нативных модулей для auth нет вообще.

## 1. Пакеты и venv

```sh
apk update
apk add python3 python3-dev gcc python3-venv python3-pip

python3 -m venv /opt/voxa
/opt/voxa/bin/pip install --no-cache-dir aiohttp aiosqlite pyjwt
# состав совпадает с server/requirements.txt; argon2-cffi больше НЕ нужен —
# хешинг паролей на hashlib.scrypt из stdlib (ноль нативных модулей для auth)
```

Нюансы OpenWrt:
- `No module named venv` → не установлен пакет `python3-venv` (в репо есть, ставится apk)
- если venv ругнётся на ensurepip: `python3 -m venv --without-pip /opt/voxa` +
  `wget -O /tmp/get-pip.py https://bootstrap.pypa.io/get-pip.py && /opt/voxa/bin/python /tmp/get-pip.py`
- совсем без venv (роутер выделенный): системный `pip install ...` и запуск
  `python3 -m app` из `/opt/voxa/server` — тогда в init.d command = `python3` + cd

Компиляция C-расширений aiohttp — единоразовая, несколько минут. Повторные установки не нужны.

## 2. Код сервера

С ПК (адрес роутера свой). **`__pycache__` не копируем** — это .pyc от dev-машины
(другая версия Python и архитектура); на роутере они игнорируются, но тащить их незачем:

```sh
ssh root@<router> 'mkdir -p /opt/voxa/server/app'
scp server/app/*.py root@<router>:/opt/voxa/server/app/
```

Альтернатива одним махом с исключением кеша:
`tar -c --exclude=__pycache__ -C server app | ssh root@<router> 'tar -x -C /opt/voxa/server'`

Копируется только код `server/app` (~100 КБ); venv с dev-машины, тесты и кеш на роутер не нужны.

## 3. Секрет JWT — ОБЯЗАТЕЛЬНО заменить плейсхолдер

Если `VOXA_JWT_SECRET` не задан, сервер при первом старте сам генерирует случайный секрет
и сохраняет его в `.jwt_secret` рядом с БД (`VOXA_DB`) — подделать токены нельзя.
На роутере можно либо ничего не задавать (файл останется на persistent overlay),
либо сгенерировать секрет явно и вписать в init.d, чтобы не зависеть от файла:

```sh
python3 -c "import secrets; print(secrets.token_hex(32))"
```

Полученную строку вписать в init.d-скрипт ниже. **Не менять при обновлениях**: смена секрета
инвалидирует все access/refresh-токены — все пользователи один раз перелогинятся.

## 4. Обёртка запуска

`/opt/voxa/start.sh`:

```sh
#!/bin/sh
cd /opt/voxa/server || exit 1
exec /opt/voxa/bin/python -m app
```

## 5. Сервис procd (init.d)

`/etc/init.d/voxa`:

```sh
#!/bin/sh /etc/rc.common
START=90
STOP=10
USE_PROCD=1
start_service() {
    procd_open_instance
    procd_set_param command /opt/voxa/start.sh
    # 0.0.0.0: LAN ходит на http://<router>:56921, WAN закрыт firewall (правила на 56921 нет).
    # 127.0.0.1: только loopback — ставить, если перед сервером Caddy на этом же роутере (tls.md).
    procd_set_param env VOXA_HOST=0.0.0.0 VOXA_PORT=56921 \
        VOXA_DB=/opt/voxa/voxa.db VOXA_JWT_SECRET=<ВСТАВИТЬ_СГЕНЕРИРОВАННЫЙ_СЕКРЕТ> 
    procd_set_param respawn 3600 5 0
    procd_set_param stdout 1
    procd_set_param stderr 1
    procd_close_instance
}
```

```sh
chmod +x /opt/voxa/start.sh /etc/init.d/voxa
/etc/init.d/voxa enable
/etc/init.d/voxa start
logread | tail        # баннер сервера и порт 56921
```

## 6. Доступ извне

**Белый IP у провайдера** — ставим перед сервером Caddy (HTTPS + WSS, сертификат
Let's Encrypt автоматически) и открываем наружу только 80/443. Пошагово:
[`tls.md` → «Caddy на OpenWrt»](tls.md#caddy-на-openwrt-flint-2--gl-mt6000-aarch64).
Сервер при этом слушает только `127.0.0.1:56921`; правило firewall на 56921 не нужно.

**Есть VPS с nginx на 443 (VLESS/XHTTP)** — Caddy не нужен: добавляем отдельный
SNI-поддомен в существующий nginx VPS и проксируем либо на Voxa на этом же VPS,
либо через WireGuard на роутер. Конфиг и выпуск сертификата через свободный 80:
[`tls.md` → «VPS: nginx уже на 443»](tls.md#vps-nginx-уже-на-443-vlessxhttp).

Коротко, без Caddy (открытый HTTP на WAN — только для проверки, не для постоянной работы):

```sh
uci add firewall rule
uci set firewall.@rule[-1].name='VoxaSquad'
uci set firewall.@rule[-1].src='wan'
uci set firewall.@rule[-1].proto='tcp'
uci set firewall.@rule[-1].dest_port='56921'
uci set firewall.@rule[-1].target='ACCEPT'
uci commit firewall
/etc/init.d/firewall restart
```

При `VOXA_HOST=0.0.0.0` трафик идёт открытым текстом (клиент покажет предупреждение).
LAN-клиентам это правило не нужно: `VOXA_HOST=0.0.0.0` + отсутствие правила на 56921
= доступ только из LAN. С `VOXA_HOST=127.0.0.1` не работает даже LAN — только loopback
(через Caddy или SSH-туннель `ssh -L 56921:127.0.0.1:56921 root@<router>`).

**CGNAT** (белого IP нет) — не пробрасывать ничего: друзья подключаются через встроенный
WireGuard server Flint 2 (туннель в локальную сеть → порт 56921 на роутере).

## 7. База данных

- `VOXA_DB=/opt/voxa/voxa.db` — persistent на overlay (eMMC); износ ничтожен при масштабе «свои»,
  трим истории 500 сообщений на канал ограничивает рост
- вариант без записи во flash: `VOXA_DB=/tmp/voxa.db` (RAM) — история теряется при ребуте

## 8. Проверка

```sh
# с ПК: 401 без токена = сервер живой
curl -i http://127.0.0.1:56921/channels     # на самом роутере
curl -i https://chat.example.com/channels   # через Caddy (после шага 6 из tls.md)
```

Клиент VoxaSquad: адрес сервера = `https://chat.example.com` (через Caddy) либо
`http://<router>:56921` для локальной проверки без TLS.

### Предупреждение `bcp38 ... exit code -9` при firewall restart

Строки «Automatically including … miniupnpd.nft» — информационные (nftables-сниппеты OpenWrt).
`Include '/usr/lib/bcp38/run.sh' failed with exit code -9` — вспомогательный скрипт убит
сигналом SIGKILL во время перезагрузки fw4; это предупреждение, а не отказ правила. Проверить,
что правило VoxaSquad реально в ruleset:

```sh
uci show firewall | grep -B2 -A6 VoxaSquad
fw4 print | grep -n 56921        # или: nft list ruleset | grep 56921
```

Если правила нет — повторить uci add/set/commit + restart. Если bcp38 падает повторно и мешает,
посмотреть причину вручную: `sh -x /usr/lib/bcp38/run.sh`.

Напоминание: клиенты в LAN ходят на router IP:56921 **без** WAN-правила — правило нужен только
для доступа извне (или вместо него — WireGuard-туннель).

### «connection refused» с LAN-ПК (клиент не может подключиться к router IP)

Отказ (а не таймаут) = на роутере **никто не слушает 56921**: сервис не запущен или упал на старте.
Диагностика по порядку:

```sh
ps | grep -i voxa | grep -v grep          # процесс жив?
netstat -lntp | grep 56921                # порт слушается? (busybox netstat)
logread | tail -30                        # что писал procd/сервер
```

Если пусто/упал — запуск вручную и смотреть traceback напрямую:

```sh
cd /opt/voxa/server
/opt/voxa/bin/python -m app               # Ctrl+C для остановки
```

Типичные причины:
- сервис не включён: `/etc/init.d/voxa enable && /etc/init.d/voxa start`
- pip install упал (компиляция C-расширений aiohttp на musl) → ModuleNotFoundError
  при ручном запуске; gcc + python3-dev уже стоят, компиляция единоразовая —
  смотри вывод pip, если упала. Для auth нативных модулей нет вообще (scrypt из stdlib)
- неверный путь python в init.d (command должен быть /opt/voxa/bin/python)
- порт занят чем-то другим на роутере

## 9. Обновления

```sh
scp server/app/*.py root@<router>:/opt/voxa/server/app/   # заменить код (без __pycache__)
/etc/init.d/voxa restart
```

Секрет и venv не трогаются; зависимости при обновлении обычно не меняются (если менялись —
повторить шаг 1 pip install).

## Примечание про Python

Роутер: Python 3.13 из apk. Код сервера использует только стабильные asyncio/sqlite-фичи
и работает на 3.13 без правок (dev-машина может быть на 3.14).