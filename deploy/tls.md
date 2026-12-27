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

## Проверка

```sh
curl -i https://chat.example.com/channels          # 401 без токена = прокси и сервер живы
```

В клиенте: адрес `https://chat.example.com`, регистрация/вход обычные.
WS подключается по `wss://` с одноразовым тикетом из `/ws-ticket` — JWT в URL не попадает,
поэтому не оседает в access-логах прокси.
