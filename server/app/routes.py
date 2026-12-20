"""HTTP API: register/login + admin endpoints."""
import re
from functools import wraps

from aiohttp import web

from . import auth, config, db as db_module
from . import ws as ws_module

NAME_RE = re.compile(r"^[A-Za-z0-9_-]{3,32}$")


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
        if payload is None:
            return web.json_response({"error": "unauthorized"}, status=401)
        request["user"] = payload
        return await handler(request)

    return wrapper


def require_admin(handler):
    @wraps(handler)
    async def wrapper(request):
        payload = request["user"]
        if payload["role"] != "admin":
            return web.json_response({"error": "forbidden"}, status=403)
        return await handler(request)

    return wrapper


async def handle_register(request):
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
        return web.json_response({"error": "password must be at least 8 chars"}, status=400)
    if await db_module.db.user_exists(username):
        return web.json_response({"error": "username already taken"}, status=409)

    # Bootstrap: the first registered user becomes the admin.
    is_first = await db_module.db.count_users() == 0
    user = await db_module.db.create_user(
        username, auth.hash_password(password), role=("admin" if is_first else "guest")
    )
    return web.json_response(
        {"id": user["id"], "username": user["username"], "role": user["role"]},
        status=201,
    )


async def handle_login(request):
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    username = body.get("username", "").strip()
    password = body.get("password", "")

    user = await db_module.db.get_user_by_username(username)
    if user is None or not auth.verify_password(user["password_hash"], password):
        return web.json_response({"error": "invalid credentials"}, status=401)

    expire_hours = (
        config.ADMIN_JWT_EXPIRE_HOURS if user["role"] == "admin" else None
    )
    token = auth.create_token(user["id"], user["username"], user["role"], expire_hours=expire_hours)
    return web.json_response(
        {"token": token, "username": user["username"], "role": user["role"], "id": user["id"]}
    )


async def handle_join(request):
    """Join the server without a password.

    Guests/members: join freely by name (no password).
    Admin: must use /login with the password.
    """
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    username = body.get("username", "").strip()
    if not NAME_RE.match(username):
        return web.json_response(
            {"error": "username must be 3-32 chars [A-Za-z0-9_-]"}, status=400
        )

    user = await db_module.db.get_user_by_username(username)
    if user is not None and user["role"] == "admin":
        return web.json_response(
            {"error": "admin accounts must use password login"}, status=409
        )
    if user is None:
        user = await db_module.db.create_guest_user(username)
        status = 201
    else:
        status = 200

    token = auth.create_token(user["id"], user["username"], user["role"])
    return web.json_response(
        {"token": token, "username": user["username"], "role": user["role"], "id": user["id"]},
        status=status,
    )


async def handle_me(request):
    payload = request["user"]
    return web.json_response(
        {"id": payload["user_id"], "username": payload["username"], "role": payload["role"]}
    )


async def handle_promote(request):
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    target = body.get("username", "").strip()
    user = await db_module.db.promote_user(target)
    if user is None:
        return web.json_response(
            {"error": "user not found or not a guest"}, status=404
        )
    return web.json_response({"id": user["id"], "username": user["username"], "role": "member"})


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
    try:
        await ws_module.broadcast_global_json({
            "type": "channel_renamed",
            "channel_id": channel["id"],
            "name": channel["name"],
        })
    except Exception:
        pass
    return web.json_response(channel)


async def handle_channels(request):
    return web.json_response({"channels": await db_module.db.list_channels()})
