"""HTTP API: register/login + admin endpoints."""

import re
import secrets
import sqlite3
import time
from collections import deque
from functools import wraps

from aiohttp import web

from . import auth, config, db as db_module
from . import ws as ws_module

NAME_RE = re.compile(r"^[A-Za-z0-9_-]{3,32}$")

# In-memory sliding-window limiter for expensive endpoints (scrypt is 16 MB/CPU each).
_hits = {}
AUTH_RATE_LIMIT = 10
AUTH_RATE_WINDOW = 60.0


def _rate_limited(request, key, limit, window):
    now = time.monotonic()
    ip = request.remote or "?"
    k = f"{key}:{ip}"
    dq = _hits.get(k)
    if dq is None:
        if len(_hits) > 5000:
            for old in [x for x, v in _hits.items() if not v or now - v[-1] > window]:
                _hits.pop(old, None)
        dq = _hits[k] = deque()
    while dq and now - dq[0] > window:
        dq.popleft()
    if len(dq) >= limit:
        return True
    dq.append(now)
    return False


def bearer_user(request):
    """Return decoded token payload or None."""
    header = request.headers.get("Authorization", "")
    parts = header.split(" ", 1)
    if len(parts) != 2 or parts[0].lower() != "bearer":
        return None
    return auth.decode_token(parts[1])


def require_auth(handler):
    @wraps(handler)
    async def wrapper(request):
        payload = bearer_user(request)
        if payload is None or payload.get("typ") != "access":
            return web.json_response({"error": "unauthorized"}, status=401)
        # Role and revocation state come from the DB, not the token: demotions and
        # logout apply immediately to outstanding access tokens.
        row = await db_module.db.get_user_by_id(payload["user_id"])
        if row is None or payload.get("iat", 0) < row["tokens_valid_after"]:
            return web.json_response({"error": "unauthorized"}, status=401)
        request["user"] = {
            "user_id": row["id"],
            "username": row["username"],
            "role": row["role"],
            "protected": int(row["protected"]),
        }
        return await handler(request)

    return wrapper


def require_admin(handler):
    @wraps(handler)
    async def wrapper(request):
        if request["user"]["role"] != "admin":
            return web.json_response({"error": "forbidden"}, status=403)
        return await handler(request)

    return wrapper


async def _issue_tokens(user):
    token = auth.create_token(user["id"], user["username"], user["role"])
    jti = secrets.token_urlsafe(16)
    refresh = auth.create_refresh_token(user["id"], jti)
    await db_module.db.add_refresh_token(
        jti, user["id"], time.time() + config.REFRESH_EXPIRE_HOURS * 3600
    )
    return token, refresh


async def handle_register(request):
    if _rate_limited(request, "register", AUTH_RATE_LIMIT, AUTH_RATE_WINDOW):
        return web.json_response({"error": "too many requests"}, status=429)
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    username = body.get("username", "").strip()
    password = body.get("password", "")

    if not NAME_RE.match(username):
        return web.json_response(
            {"error": "username must be 3-32 chars [A-Za-z0-9_-]"}, status=400
        )
    if len(password) < 8:
        return web.json_response(
            {"error": "password must be at least 8 chars"}, status=400
        )

    # Bootstrap is decided atomically inside the transaction (first user becomes
    # the protected admin), so two concurrent first registrations cannot both win.
    try:
        user = await db_module.db.register_user(username, auth.hash_password(password))
    except sqlite3.IntegrityError:
        return web.json_response({"error": "username already taken"}, status=409)
    return web.json_response(
        {"id": user["id"], "username": user["username"], "role": user["role"]},
        status=201,
    )


async def handle_login(request):
    if _rate_limited(request, "login", AUTH_RATE_LIMIT, AUTH_RATE_WINDOW):
        return web.json_response({"error": "too many requests"}, status=429)
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    username = body.get("username", "").strip()
    password = body.get("password", "")

    user = await db_module.db.get_user_by_username(username)
    if user is None or not auth.verify_password(user["password_hash"], password):
        return web.json_response({"error": "invalid credentials"}, status=401)

    # Upgrade legacy hash format (argon2 -> scrypt) on successful login.
    if auth.needs_rehash(user["password_hash"]):
        await db_module.db.update_password_hash(
            user["id"], auth.hash_password(password)
        )

    token, refresh = await _issue_tokens(user)
    return web.json_response(
        {
            "token": token,
            "refresh_token": refresh,
            "username": user["username"],
            "role": user["role"],
            "protected": int(user["protected"]),
            "id": user["id"],
        }
    )


async def handle_logout(request):
    """Revoke a refresh token (best effort; always succeeds)."""
    try:
        body = await request.json()
    except Exception:
        body = {}
    payload = auth.decode_token(str(body.get("refresh_token", "")))
    if payload and payload["typ"] == "refresh" and payload.get("jti"):
        await db_module.db.consume_refresh_token(payload["jti"])
        # Logout also invalidates outstanding access tokens and live WS sessions.
        await db_module.db.bump_tokens_valid_after(payload["user_id"])
    return web.json_response({"ok": True})


async def handle_ws_ticket(request):
    """Single-use 30s ticket for the WebSocket handshake (keeps the JWT out of URLs)."""
    ticket = ws_module.issue_ticket(request["user"]["user_id"])
    return web.json_response(
        {"ticket": ticket, "expires_in": ws_module.TICKET_TTL_SECONDS}
    )


async def handle_refresh(request):
    """Exchange a refresh token for a fresh access token (silent re-login)."""
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    payload = auth.decode_token(body.get("refresh_token", ""))
    if payload is None or payload["typ"] != "refresh" or not payload.get("jti"):
        return web.json_response({"error": "invalid refresh token"}, status=401)
    # Single-use rotation: the old token is dead even if a stolen copy is replayed.
    if not await db_module.db.consume_refresh_token(payload["jti"]):
        return web.json_response({"error": "refresh token revoked"}, status=401)

    user = await db_module.db.get_user_by_id(payload["user_id"])
    if user is None:
        return web.json_response({"error": "user not found"}, status=401)

    token, refresh = await _issue_tokens(user)
    return web.json_response(
        {
            "token": token,
            "refresh_token": refresh,
            "username": user["username"],
            "role": user["role"],
            "protected": int(user["protected"]),
            "id": user["id"],
        }
    )


async def handle_me(request):
    user = request["user"]
    return web.json_response(
        {
            "id": user["user_id"],
            "username": user["username"],
            "role": user["role"],
            "protected": user["protected"],
        }
    )


async def handle_set_role(request):
    """Admin role management.

    - promote to admin: any admin (target must not be protected)
    - demote (admin -> member/guest): only the owner (protected admin);
      protected accounts are immune, so the owner can never be demoted.
    """
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    actor = request["user"]
    target = str(body.get("username", "")).strip()
    role = body.get("role", "")
    if role not in ("guest", "member", "admin"):
        return web.json_response(
            {"error": "role must be guest/member/admin"}, status=400
        )

    row = await db_module.db.get_user_by_username(target)
    if row is None:
        return web.json_response({"error": "user not found"}, status=404)
    if row["protected"]:
        return web.json_response(
            {"error": "protected account cannot be modified"}, status=403
        )

    if role == "admin":
        pass  # any admin may promote
    else:
        # demotion is owner-only (the protected root Admin)
        if not actor["protected"]:
            return web.json_response(
                {"error": "only the owner (protected admin) can demote"}, status=403
            )

    user = await db_module.db.set_role(target, role)
    if user is None:
        return web.json_response({"error": "user not found or protected"}, status=404)

    # Push the new role to the target's live connections (UI, voice gate) and
    # refresh presence lists so participant roles update immediately.
    affected = set()
    for conn_ws, st in list(ws_module.connections.items()):
        if st["user"]["id"] != user["id"]:
            continue
        st["user"]["role"] = user["role"]
        if st["channel_id"] is not None:
            affected.add(st["channel_id"])
        ws_module.send_json(
            conn_ws,
            {
                "type": "role",
                "user": {
                    "id": user["id"],
                    "username": user["username"],
                    "role": user["role"],
                    "protected": int(user["protected"]),
                },
            },
        )
    ws_module.broadcast_presence(affected)
    return web.json_response(
        {"id": user["id"], "username": user["username"], "role": user["role"]}
    )


async def handle_rename_channel(request):
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    channel_id = body.get("channel_id")
    name = body.get("name", "").strip()
    if not isinstance(channel_id, int):
        return web.json_response({"error": "channel_id required"}, status=400)
    if not name or len(name) > 64:
        return web.json_response({"error": "name required (max 64 chars)"}, status=400)

    channel = await db_module.db.rename_channel(channel_id, name)
    if channel is None:
        return web.json_response({"error": "channel not found"}, status=404)
    # Notify connected clients so their channel lists stay in sync.
    ws_module.broadcast_global_json(
        {
            "type": "channel_renamed",
            "channel_id": channel["id"],
            "name": channel["name"],
        }
    )
    return web.json_response(channel)


async def handle_channels(request):
    return web.json_response({"channels": await db_module.db.list_channels()})


async def handle_create_channel(request):
    """Admin creates a channel (default name supplied by client). Broadcasts to all."""
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    name = str(body.get("name", "")).strip() or "новый канал"
    if len(name) > 64:
        return web.json_response({"error": "name too long (max 64 chars)"}, status=400)

    channel = await db_module.db.create_channel(name)
    if channel is None:
        return web.json_response({"error": "create failed"}, status=500)
    ws_module.broadcast_global_json(
        {
            "type": "channel_created",
            "channel": {"id": channel["id"], "name": channel["name"]},
        }
    )
    return web.json_response(channel, status=201)


async def handle_delete_channel(request):
    """Admin deletes a channel. First channel and the last remaining one are undeletable."""
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    channel_id = body.get("channel_id")
    if not isinstance(channel_id, int):
        return web.json_response({"error": "channel_id required"}, status=400)

    channel = await db_module.db.get_channel(channel_id)
    if channel is None:
        return web.json_response({"error": "channel not found"}, status=404)

    ok = await db_module.db.delete_channel(channel_id)
    if not ok:
        reason = (
            "first channel cannot be deleted"
            if channel_id == 1
            else "cannot delete the last remaining channel"
        )
        return web.json_response({"error": reason}, status=409)

    # members of the deleted channel: drop them out; clients re-join via EnsureJoined
    for st in list(ws_module.connections.values()):
        if st["channel_id"] == channel_id:
            st["channel_id"] = None
    ws_module.broadcast_global_json(
        {"type": "channel_deleted", "channel_id": channel_id}
    )
    ws_module.broadcast_presence({channel_id, 1})
    return web.json_response({"deleted": channel_id})
