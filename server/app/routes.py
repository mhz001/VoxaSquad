"""HTTP API: register/login + admin endpoints."""
import re
from functools import wraps

from aiohttp import web

from . import auth, db as db_module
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
        if payload is None or payload.get("typ") != "access":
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

    # Bootstrap: the first registered user becomes the admin AND the protected owner.
    is_first = await db_module.db.count_users() == 0
    user = await db_module.db.create_user(
        username, auth.hash_password(password), role=("admin" if is_first else "guest"), protected=is_first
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

    # Upgrade legacy hash format (argon2 -> scrypt) on successful login.
    if auth.needs_rehash(user["password_hash"]):
        await db_module.db.update_password_hash(user["id"], auth.hash_password(password))

    token = auth.create_token(user["id"], user["username"], user["role"])
    refresh = auth.create_refresh_token(user["id"])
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


async def handle_refresh(request):
    """Exchange a refresh token for a fresh access token (silent re-login)."""
    try:
        body = await request.json()
    except Exception:
        return web.json_response({"error": "invalid JSON"}, status=400)

    payload = auth.decode_token(body.get("refresh_token", ""))
    if payload is None or payload["typ"] != "refresh":
        return web.json_response({"error": "invalid refresh token"}, status=401)

    user = await db_module.db.get_user_by_id(payload["user_id"])
    if user is None:
        return web.json_response({"error": "user not found"}, status=401)

    token = auth.create_token(user["id"], user["username"], user["role"])
    refresh = auth.create_refresh_token(user["id"])  # rotate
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
    payload = request["user"]
    row = await db_module.db.get_user_by_id(payload["user_id"])
    protected = int(row["protected"]) if row else 0
    return web.json_response(
        {
            "id": payload["user_id"],
            "username": payload["username"],
            "role": payload["role"],
            "protected": protected,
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
    actor_row = await db_module.db.get_user_by_id(actor["user_id"])
    if actor_row is None:
        return web.json_response({"error": "actor not found"}, status=401)
    target = str(body.get("username", "")).strip()
    role = body.get("role", "")
    if role not in ("guest", "member", "admin"):
        return web.json_response({"error": "role must be guest/member/admin"}, status=400)

    row = await db_module.db.get_user_by_username(target)
    if row is None:
        return web.json_response({"error": "user not found"}, status=404)
    if row["protected"]:
        return web.json_response({"error": "protected account cannot be modified"}, status=403)

    if role == "admin":
        pass  # any admin may promote
    else:
        # demotion is owner-only (the protected root Admin)
        if not actor_row["protected"]:
            return web.json_response(
                {"error": "only the owner (protected admin) can demote"}, status=403
            )

    user = await db_module.db.set_role(target, role)
    if user is None:
        return web.json_response({"error": "user not found or protected"}, status=404)

    # refresh presence so participant lists show the new role
    cid = ws_module.channel_of_username(target)
    await ws_module.broadcast_presence({cid} if cid is not None else set())
    return web.json_response({"id": user["id"], "username": user["username"], "role": user["role"]})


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
    try:
        await ws_module.broadcast_global_json({
            "type": "channel_created",
            "channel": {"id": channel["id"], "name": channel["name"]},
        })
    except Exception:
        pass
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
    try:
        await ws_module.broadcast_global_json({"type": "channel_deleted", "channel_id": channel_id})
        await ws_module.broadcast_presence({channel_id, 1})
    except Exception:
        pass
    return web.json_response({"deleted": channel_id})
