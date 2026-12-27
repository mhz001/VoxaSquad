"""WebSocket: text chat broadcast + voice opus relay."""

import asyncio
import json
import secrets
import struct
import time
from collections import deque

from aiohttp import WSMsgType, web

from . import auth, config, db as db_module

# conn -> {"user": dict, "channel_id": int|None, "queue": asyncio.Queue,
#          "json_queued": int, "binary_queued": int, "task": Task, ...}
connections = {}

# One-time WS tickets: ticket -> (user_id, expires_at). Keeps the access token
# out of the WS URL (and therefore out of proxy/server logs).
_tickets = {}
TICKET_TTL_SECONDS = 30

MAX_JSON_QUEUED = 200  # stuck client: close instead of stalling broadcasts
MAX_BINARY_QUEUED = 50  # voice: drop newest frame rather than queue stale audio
WS_MAX_MSG_SIZE = 16 * 1024  # chat <= 1000 chars, opus frame <= 4000 bytes
MAX_VOICE_FRAME_BYTES = 8192
CHAT_LIMIT = 15  # messages per CHAT_WINDOW seconds per connection
CHAT_WINDOW = 5.0
VOICE_LIMIT = 150  # frames per VOICE_WINDOW seconds per connection
VOICE_WINDOW = 1.0
GUEST_ERROR_INTERVAL = 1.0


def issue_ticket(user_id):
    now = time.time()
    for t, (_, exp) in list(_tickets.items()):
        if exp < now:
            del _tickets[t]
    ticket = secrets.token_urlsafe(24)
    _tickets[ticket] = (user_id, now + TICKET_TTL_SECONDS)
    return ticket


async def consume_ticket(ticket):
    entry = _tickets.pop(ticket, None)
    if entry is None:
        return None
    user_id, exp = entry
    if exp < time.time():
        return None
    row = await db_module.db.get_user_by_id(user_id)
    if row is None:
        return None
    return {
        "id": row["id"],
        "username": row["username"],
        "role": row["role"],
        "protected": int(row["protected"]),
    }


def _allow(times, limit, window):
    now = time.monotonic()
    while times and now - times[0] > window:
        times.popleft()
    if len(times) >= limit:
        return False
    times.append(now)
    return True


async def _close_quietly(ws):
    try:
        await ws.close()
    except Exception:
        pass


def _enqueue(ws, is_binary, payload):
    st = connections.get(ws)
    if st is None or ws.closed:
        return
    if is_binary:
        if st["binary_queued"] >= MAX_BINARY_QUEUED:
            return
        st["binary_queued"] += 1
        st["queue"].put_nowait((True, payload))
        return
    if st["json_queued"] >= MAX_JSON_QUEUED:
        if not st["overflowed"]:
            st["overflowed"] = True
            asyncio.get_running_loop().create_task(_close_quietly(ws))
        return
    st["json_queued"] += 1
    st["queue"].put_nowait((False, payload))


def send_json(ws, obj):
    """Queue a JSON message to one connection; never blocks the caller."""
    _enqueue(ws, False, obj)


async def _writer(ws, st):
    q = st["queue"]
    try:
        while True:
            is_binary, payload = await q.get()
            if is_binary:
                st["binary_queued"] -= 1
            else:
                st["json_queued"] -= 1
            if ws.closed:
                continue
            try:
                if is_binary:
                    await ws.send_bytes(payload)
                else:
                    await ws.send_str(json.dumps(payload, ensure_ascii=False))
            except Exception:
                try:
                    await ws.close()
                except Exception:
                    pass
                return
    except asyncio.CancelledError:
        pass


def broadcast_json(channel_id, sender_ws, message):
    for ws, state in list(connections.items()):
        if ws is sender_ws:
            continue
        if state["channel_id"] == channel_id:
            send_json(ws, message)


def broadcast_global_json(message):
    """Send a JSON message to every connected client (used for channel rename)."""
    for ws in list(connections.keys()):
        send_json(ws, message)


def broadcast_binary(channel_id, sender_ws, payload):
    for ws, state in list(connections.items()):
        if ws is sender_ws:
            continue
        if state["channel_id"] == channel_id:
            _enqueue(ws, True, payload)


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


def broadcast_presence(channel_ids):
    """Push updated participant lists: per-channel to members, full online list to admins."""
    for cid in channel_ids:
        if cid is None:
            continue
        msg = {"type": "presence", "channel_id": cid, "users": _channel_users(cid)}
        for ws, st in list(connections.items()):
            if st["channel_id"] == cid:
                send_json(ws, msg)
    all_msg = {"type": "presence_all", "users": _all_online()}
    for ws, st in list(connections.items()):
        if st["user"]["role"] == "admin":
            send_json(ws, all_msg)


async def ws_handler(request):
    user = await consume_ticket(request.query.get("ticket", ""))
    if user is None:
        return web.Response(status=401, text="unauthorized")

    ws = web.WebSocketResponse(max_msg_size=WS_MAX_MSG_SIZE)
    await ws.prepare(request)

    channels = await db_module.db.list_channels()
    st = {
        "user": user,
        "channel_id": None,
        "queue": asyncio.Queue(),
        "json_queued": 0,
        "binary_queued": 0,
        "overflowed": False,
        "chat_times": deque(),
        "voice_times": deque(),
        "voice_errors": deque(),
        "voice_seq": 0,
    }
    st["task"] = asyncio.create_task(_writer(ws, st))
    connections[ws] = st
    send_json(ws, {"type": "welcome", "user": user, "channels": channels})

    try:
        async for msg in ws:
            if msg.type == WSMsgType.TEXT:
                await _handle_text_message(ws, st, msg.data)
            elif msg.type == WSMsgType.BINARY:
                await _handle_binary_message(ws, st, msg.data)
            elif msg.type in (WSMsgType.CLOSE, WSMsgType.CLOSED, WSMsgType.ERROR):
                break
    finally:
        state = connections.pop(ws, None)
        if state is not None:
            state["task"].cancel()
        cid = state["channel_id"] if state else None
        if cid is not None:
            broadcast_presence({cid})

    return ws


async def _handle_text_message(ws, st, data):
    try:
        obj = json.loads(data)
    except json.JSONDecodeError:
        send_json(ws, {"type": "error", "error": "invalid JSON"})
        return

    user = st["user"]
    mtype = obj.get("type") if isinstance(obj, dict) else None

    if mtype == "join":
        channel_id = obj.get("channel_id")
        channel = await db_module.db.get_channel(channel_id)
        if channel is None:
            send_json(ws, {"type": "error", "error": "channel not found"})
            return
        old_channel_id = st["channel_id"]
        st["channel_id"] = channel_id
        history = await db_module.db.recent_messages(channel_id)
        send_json(
            ws,
            {
                "type": "joined",
                "channel_id": channel_id,
                "name": channel["name"],
                "history": history,
                "users": _channel_users(channel_id),
            },
        )
        affected = {old_channel_id, channel_id} - {None}
        broadcast_presence(affected)
        return

    if mtype == "chat":
        channel_id = st["channel_id"]
        if channel_id is None:
            send_json(ws, {"type": "error", "error": "not joined to a channel"})
            return
        text = str(obj.get("text", "")).strip()
        if not text:
            return
        if not _allow(st["chat_times"], CHAT_LIMIT, CHAT_WINDOW):
            return  # flood protection: drop silently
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
        send_json(ws, broadcast)
        broadcast_json(channel_id, ws, broadcast)
        return

    send_json(ws, {"type": "error", "error": "unknown message type"})


async def _handle_binary_message(ws, st, payload):
    user = st["user"]
    channel_id = st["channel_id"]
    if channel_id is None:
        return
    if not _allow(st["voice_times"], VOICE_LIMIT, VOICE_WINDOW):
        return  # flood protection: drop excess frames
    if user["role"] == "guest":
        # Guests cannot voice; throttle the error so a spamming guest cannot amplify traffic.
        if _allow(st["voice_errors"], 1, GUEST_ERROR_INTERVAL):
            send_json(ws, {"type": "error", "error": "voice requires a member account"})
        return
    if len(payload) > MAX_VOICE_FRAME_BYTES:
        return
    # Prefix: sender id (4 bytes) + per-connection frame sequence (2 bytes), big-endian.
    # The client keeps one opus decoder per sender and uses PLC on sequence gaps.
    seq = st["voice_seq"] & 0xFFFF
    st["voice_seq"] += 1
    broadcast_binary(channel_id, ws, struct.pack(">IH", user["id"], seq) + payload)
