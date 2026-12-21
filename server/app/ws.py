"""WebSocket: text chat broadcast + voice opus relay."""
import json

from aiohttp import WSMsgType, web

from . import auth, config, db as db_module

# conn -> {"user": dict, "channel_id": int|None}
connections = {}


async def _user_for_token(token):
    payload = auth.decode_token(token)
    if payload is None or payload.get("typ") != "access":
        return None
    row = await db_module.db.get_user_by_id(payload["user_id"])
    if row is None:
        return None
    # Refresh role from DB (may have been promoted since token issue).
    return {
        "id": row["id"],
        "username": row["username"],
        "role": row["role"],
        "protected": int(row["protected"]),
    }


async def send_json(ws, obj):
    await ws.send_str(json.dumps(obj, ensure_ascii=False))


async def broadcast_json(channel_id, sender_ws, message):
    for ws, state in list(connections.items()):
        if ws is sender_ws:
            continue
        if state["channel_id"] == channel_id and ws.closed is False:
            try:
                await send_json(ws, message)
            except Exception:
                await ws.close()


async def broadcast_global_json(message):
    """Send a JSON message to every connected client (used for channel rename)."""
    for ws in list(connections.keys()):
        if ws.closed:
            continue
        try:
            await send_json(ws, message)
        except Exception:
            pass


async def broadcast_binary(channel_id, sender_ws, payload):
    for ws, state in list(connections.items()):
        if ws is sender_ws:
            continue
        if state["channel_id"] == channel_id and ws.closed is False:
            try:
                await ws.send_bytes(payload)
            except Exception:
                await ws.close()


def _channel_users(channel_id):
    """Participants currently in a channel (text+voice share the same WS)."""
    return [
        {
            "username": st["user"]["username"],
            "role": st["user"]["role"],
            "protected": st["user"].get("protected", 0),
        }
        for st in connections.values()
        if st["channel_id"] == channel_id
    ]


def _all_online():
    return [
        {
            "username": st["user"]["username"],
            "role": st["user"]["role"],
            "protected": st["user"].get("protected", 0),
            "channel_id": st["channel_id"],
        }
        for st in connections.values()
    ]


def channel_of_username(username):
    """Channel id of a connected user, or None if not connected / no channel."""
    for st in connections.values():
        if st["user"]["username"] == username:
            return st["channel_id"]
    return None


async def broadcast_presence(channel_ids):
    """Push updated participant lists: per-channel to members, full online list to admins."""
    for cid in channel_ids:
        if cid is None:
            continue
        msg = {"type": "presence", "channel_id": cid, "users": _channel_users(cid)}
        for ws, st in list(connections.items()):
            if st["channel_id"] == cid and not ws.closed:
                try:
                    await send_json(ws, msg)
                except Exception:
                    pass
    all_msg = {"type": "presence_all", "users": _all_online()}
    for ws, st in list(connections.items()):
        if st["user"]["role"] == "admin" and not ws.closed:
            try:
                await send_json(ws, all_msg)
            except Exception:
                pass


async def ws_handler(request):
    token = request.query.get("token", "")
    user = await _user_for_token(token)
    if user is None:
        return web.Response(status=401, text="unauthorized")

    ws = web.WebSocketResponse()
    await ws.prepare(request)

    channels = await db_module.db.list_channels()
    connections[ws] = {"user": user, "channel_id": None}
    await send_json(ws, {"type": "welcome", "user": user, "channels": channels})

    try:
        async for msg in ws:
            if msg.type == WSMsgType.TEXT:
                await _handle_text_message(ws, user, msg.data)
            elif msg.type == WSMsgType.BINARY:
                await _handle_binary_message(ws, user, msg.data)
            elif msg.type == WSMsgType.CLOSE or msg.type == WSMsgType.CLOSED:
                break
    finally:
        state = connections.pop(ws, None)
        cid = state["channel_id"] if state else None
        if cid is not None:
            await broadcast_presence({cid})

    return ws


async def _handle_text_message(ws, user, data):
    try:
        obj = json.loads(data)
    except json.JSONDecodeError:
        await send_json(ws, {"type": "error", "error": "invalid JSON"})
        return

    mtype = obj.get("type")

    if mtype == "join":
        channel_id = obj.get("channel_id")
        channel = await db_module.db.get_channel(channel_id)
        if channel is None:
            await send_json(ws, {"type": "error", "error": "channel not found"})
            return
        old_channel_id = connections[ws]["channel_id"]
        connections[ws]["channel_id"] = channel_id
        history = await db_module.db.recent_messages(channel_id)
        await send_json(ws, {
            "type": "joined",
            "channel_id": channel_id,
            "name": channel["name"],
            "history": history,
            "users": _channel_users(channel_id),
        })
        affected = {old_channel_id, channel_id} - {None}
        await broadcast_presence(affected)
        return

    if mtype == "chat":
        channel_id = connections[ws].get("channel_id")
        if channel_id is None:
            await send_json(ws, {"type": "error", "error": "not joined to a channel"})
            return
        text = str(obj.get("text", "")).strip()
        if not text:
            return
        if len(text) > config.MAX_TEXT_LEN:
            text = text[: config.MAX_TEXT_LEN]
        message = await db_module.db.save_message(channel_id, user["id"], text)
        broadcast = {
            "type": "chat",
            "id": message["id"],
            "channel_id": channel_id,
            "sender_id": message["sender_id"],
            "username": user["username"],
            "text": text,
            "created_at": message["created_at"],
        }
        # self echo (sender needs their message too)
        await send_json(ws, broadcast)
        await broadcast_json(channel_id, ws, broadcast)
        return

    await send_json(ws, {"type": "error", "error": "unknown message type"})


async def _handle_binary_message(ws, user, payload):
    channel_id = connections[ws].get("channel_id")
    if channel_id is None:
        return
    if user["role"] == "guest":
        # Guests cannot voice.
        try:
            await send_json(ws, {"type": "error", "error": "voice requires a member account"})
        except Exception:
            pass
        return
    await broadcast_binary(channel_id, ws, payload)
