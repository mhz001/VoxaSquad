# TLS для VoxaSquad (HTTPS + WSS)

Сервер сам слушает обычный HTTP/WS — TLS терминируется реверс-прокси перед ним.
Клиент сам переключается на `https://` → `wss://`: достаточно указать в поле сервера
`https://chat.example.com` (без порта или с портом прокси). Адрес вида `http://` не на
localhost клиент помечает предупреждением в статусбаре — пароль и токены идут открыто.

Сервер за прокси должен слушать только loopback:

```ini
Environment=VOXA_HOST=127.0.0.1
Environment=VOXA_PORT=56921
```

## Caddy (автоматический Let's Encrypt)

`/etc/caddy/Caddyfile` (порт 80/443 должны быть открыты на роутере/сервере, домен — на этот IP):

```
chat.example.com {
    reverse_proxy 127.0.0.1:56921
}
```

Caddy сам проксирует WebSocket Upgrades (`/ws`) без отдельных директив.

## nginx

```nginx
server {
    listen 443 ssl http2;
    server_name chat.example.com;

    ssl_certificate     /etc/letsencrypt/live/chat.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/chat.example.com/privkey.pem;

    location / {
        proxy_pass http://127.0.0.1:56921;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
    }

    location /ws {
        proxy_pass http://127.0.0.1:56921;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_read_timeout 3600s;   # голосовые сессии долгие
        proxy_send_timeout 3600s;
    }
}
```

Сертификат: `certbot --nginx -d chat.example.com` (или `acme.sh`).

### VPS: nginx уже на 443 (VLESS/XHTTP)

Caddy на VPS ставить некуда — 443 занят nginx. Его и используем: nginx выбирает
виртуальный хост по SNI, поэтому отдельный поддомен `chat.example.com` спокойно
живёт рядом с VLESS на другом имени. Порт 80 свободен — через него выпускаем
сертификат без остановки nginx и VLESS.

1. Добавить только HTTP-блок (положить в `sites-enabled`/`conf.d` и перезагрузить):

```nginx
server {
    listen 80;
    listen [::]:80;
    server_name chat.example.com;

    location /.well-known/acme-challenge/ {
        root /var/www/html;
    }
    location / {
        return 301 https://$host$request_uri;
    }
}
```

```sh
mkdir -p /var/www/html/.well-known/acme-challenge
nginx -t && systemctl reload nginx
certbot certonly --webroot -w /var/www/html -d chat.example.com
```

`--webroot` не трогает конфиги nginx и не останавливает его (в отличие от
`--standalone`, который занял бы 80 при каждом продлении).

2. Дописать в тот же файл 443-блок (для сервера на этом же VPS — `127.0.0.1`):

```nginx
server {
    listen 443 ssl;
    listen [::]:443 ssl;
    server_name chat.example.com;

    ssl_certificate     /etc/letsencrypt/live/chat.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/chat.example.com/privkey.pem;

    location /ws {
        proxy_pass http://127.0.0.1:56921;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_read_timeout 3600s;
        proxy_send_timeout 3600s;
    }

    location / {
        proxy_pass http://127.0.0.1:56921;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

```sh
nginx -t && systemctl reload nginx
curl -i https://chat.example.com/channels     # 401 без токена = ок
```

- **Voxa на роутере, доступ только через VPS** (скрыть домашний IP или серый IP):
  поднять WireGuard между VPS и роутером и в `proxy_pass` указать WG-адрес роутера
  (например `http://10.8.0.2:56921`). Voxa на роутере слушает WG-интерфейс или
  `0.0.0.0`, firewall — только с WG. Caddy на OpenWrt тогда не нужен.
- **Домен на домашний белый IP**: VPS не участвует, ставим Caddy на OpenWrt (ниже).
- Убедиться, что продление существующего сертификата VLESS не использует
  `--standalone` на 80 — иначе при renew он столкнётся с нашим 80-блоком;
  перевести и его на `--webroot`/DNS-01.
- A-запись `chat.example.com` → IP VPS; на firewall VPS открыть tcp 80 (для ACME)
  и 443 (уже открыт).

## Caddy на OpenWrt (Flint 2 / GL-MT6000, aarch64)

В фидах OpenWrt готового пакета `caddy` нет — ставим официальный статический
бинарник (Go, работает на musl) и procd-сервис. Бинарник ~16 МБ в архиве.

### 1. Домен и порты

A-запись домена (`chat.example.com`) → белый IP роутера. На роутере порты 80/443
должны быть свободны — их обычно занимает LuCI (`uhttpd`). Уводим LuCI на 8080:

```sh
uci -q delete uhttpd.main.listen_http
uci add_list uhttpd.main.listen_http='192.168.1.1:8080'   # IP роутера в LAN
uci -q delete uhttpd.main.listen_https
uci commit uhttpd
/etc/init.d/uhttpd restart
netstat -lntp | grep -E ':(80|443) '                      # должно быть пусто
```

LuCI теперь на `http://192.168.1.1:8080`. Если IP меняется — подставить свой.

### 2. Бинарник

Версия на момент написания — v2.11.9 (проверить актуальную: GitHub releases).

```sh
apk add ca-bundle
cd /tmp
wget https://github.com/caddyserver/caddy/releases/download/v2.11.9/caddy_2.11.9_linux_arm64.tar.gz
wget https://github.com/caddyserver/caddy/releases/download/v2.11.9/caddy_2.11.9_checksums.txt
grep 'linux_arm64.tar.gz' caddy_2.11.9_checksums.txt | sha512sum -c -
tar -xzf caddy_2.11.9_linux_arm64.tar.gz caddy
install -m 0755 caddy /usr/bin/caddy
caddy version
```

`/usr/bin/caddy` на overlay — переживает перезагрузки.

### 2b. Rate limit Let's Encrypt (важно, проверено живьём на Flint 2)
LE лимит: **50 сертификатов на зарегистрированный домен за 168ч**. Если квоту выжгли
другие поддомены `crabdance.com` — Caddy получит `HTTP 429 rateLimited` и будет ретраить
каждые 1–2 мин до сброса скользящего окна (часы). Сертификат появится **автоматически**;
проверка: `logread | grep caddy | grep -i obtained`. До этого `https://` не работает —
клиент ходит по `http://<домен>:56921` (предупреждение в статусбаре).

Запасной CA ZeroSSL (`acme_ca https://acme.zerossl.com/v2/DV90` в глобальном блоке
Caddyfile) без EAB-ключей из дашборда падает на account pre-registration
(`invalid character 'A'`) — ZeroSSL теперь требует внешнюю авторизацию. Проще ждать сброса LE.

### 3. Конфиг

`/etc/caddy/Caddyfile`:

```
chat.example.com {
    reverse_proxy 127.0.0.1:56921
}
```

WebSocket (`/ws`) Caddy проксирует сам, отдельных директив не нужно.
Все данные (сертификаты, ключи) держим в `/etc/caddy/data` — `/var` в OpenWrt
это tmpfs, туда сертификаты класть нельзя (иначе перевыпуск после ребута и
упор в лимиты Let's Encrypt).

### 4. Сервис procd

`/etc/init.d/caddy`:

```sh
#!/bin/sh /etc/rc.common

START=95
STOP=10
USE_PROCD=1

start_service() {
    procd_open_instance
    procd_set_param command /usr/bin/caddy run --config /etc/caddy/Caddyfile --adapter caddyfile
    procd_set_param env XDG_DATA_HOME=/etc/caddy/data XDG_CONFIG_HOME=/etc/caddy
    procd_set_param respawn
    procd_set_param file /etc/caddy/Caddyfile
    procd_set_param stdout 1
    procd_set_param stderr 1
    procd_close_instance
}

reload_service() {
    caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile
}
```

```sh
chmod +x /etc/init.d/caddy
/etc/init.d/caddy enable
/etc/init.d/caddy start
logread -e caddy          # ACME: "certificate obtained successfully"
```

При изменении Caddyfile достаточно `/etc/init.d/caddy reload` (без разрыва
сессий; admin API Caddy слушает только на 127.0.0.1:2019).

### 5. Firewall: открыть 80 и 443 на WAN

```sh
uci add firewall rule
uci set firewall.@rule[-1].name='Allow-Caddy'
uci set firewall.@rule[-1].src='wan'
uci set firewall.@rule[-1].proto='tcp'
uci set firewall.@rule[-1].dest_port='80 443'
uci set firewall.@rule[-1].target='ACCEPT'
uci commit firewall
/etc/init.d/firewall restart
```

Порт 80 нужен для ACME (HTTP-01) и редиректа на HTTPS; 443 — для HTTPS/WSS.

### 6. Voxa слушает только loopback

В `/etc/init.d/voxa` поменять `VOXA_HOST=0.0.0.0` на `VOXA_HOST=127.0.0.1`
(или `VOXA_HOST=127.0.0.1 VOXA_PORT=56921` в `procd_set_param env`) и
`/etc/init.d/voxa restart`. Правило firewall на 56921 из `openwrt-install.md`
больше не нужно — удалить (найти: `uci show firewall | grep -n 56921`).

### 7. Проверка

```sh
# с ПК/телефона, в т.ч. извне:
curl -i https://chat.example.com/channels        # 401 без токена = TLS + прокси + сервер ок
openssl s_client -connect chat.example.com:443 -servername chat.example.com </dev/null 2>/dev/null \
  | openssl x509 -noout -issuer -dates          # Let's Encrypt, срок 90 дней
```

Клиент VoxaSquad: адрес сервера `https://chat.example.com` (без порта).
Предупреждения про `http://` не будет.

### Типичные проблемы

- **`listen tcp :80: bind: address already in use`** — `uhttpd` всё ещё на 80
  (`netstat -lntp | grep ':80 '`), повторить шаг 1.
- **ACME не выдаёт сертификат** — проверить DNS (`nslookup chat.example.com 8.8.8.8`),
  доступность 80 извне и `logread -e caddy`; порт 80 у провайдера иногда закрыт.
- **Белый IP, но динамический** — поставить DDNS (`ddns-scripts` или ddns-updater),
  чтобы A-запись обновлялась; ACME требует актуальный DNS в момент выпуска.
- **Сертификаты пропали после перезагрузки** — проверить, что `XDG_DATA_HOME=/etc/caddy/data`,
  а не `/var/...` (tmpfs).
- **sysupgrade** — дописать в `/etc/sysupgrade.conf`: `/etc/caddy` и `/etc/init.d/caddy`;
  сам бинарник `/usr/bin/caddy` после прошивки скачать заново.

## Проверка

```sh
curl -i https://chat.example.com/channels          # 401 без токена = прокси и сервер живы
```

В клиенте: адрес `https://chat.example.com`, регистрация/вход обычные.
WS подключается по `wss://` с одноразовым тикетом из `/ws-ticket` — JWT в URL не попадает,
поэтому не оседает в access-логах прокси.
