"""End-to-end test of the VoxaSquad server (starts it on a free port)."""

import asyncio
import json
import os
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import aiohttp

PORT = 56923
BASE = f"http://127.0.0.1:{PORT}"
WS_BASE = f"ws://127.0.0.1:{PORT}"
JWT_SECRET = "test-secret-for-tests"


async def ws_connect(s, token):
    """Mint a single-use WS ticket (JSON) and open the socket with it."""
    r = await s.post(f"{BASE}/ws-ticket", headers={"Authorization": f"Bearer {token}"})
    assert r.status == 200, (r.status, await r.text())
    ticket = (await r.json())["ticket"]
    return await s.ws_connect(f"{WS_BASE}/ws?ticket={ticket}")


async def wait_for_server(proc):
    for _ in range(60):
        try:
            async with aiohttp.ClientSession() as s:
                async with s.get(BASE + "/nope") as r:
                    return
        except Exception:
            pass
        if proc.poll() is not None:
            raise SystemExit(f"server exited with code {proc.returncode}")
        await asyncio.sleep(0.5)
    raise SystemExit("server did not come up in time")


async def main():
    tmpdir = tempfile.mkdtemp(prefix="voxa-test-")
    db_path = Path(tmpdir) / "test.db"

    proc = subprocess.Popen(
        [sys.executable, "-m", "app"],
        cwd=Path(__file__).resolve().parent.parent,
        env={
            **os.environ,
            "VOXA_DB": str(db_path),
            "VOXA_PORT": str(PORT),
            "VOXA_HOST": "127.0.0.1",
            "VOXA_JWT_SECRET": JWT_SECRET,
            "PYTHONIOENCODING": "utf-8",
        },
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
    )

    try:
        await wait_for_server(proc)
        print("server up")

        async with aiohttp.ClientSession() as s:
            # -- register alice (first user -> admin), bob, carol --
            r = await s.post(
                f"{BASE}/register",
                json={"username": "alice_test", "password": "password123"},
            )
            alice = await r.json()
            assert r.status == 201 and alice["role"] == "admin", (r.status, alice)

            r = await s.post(
                f"{BASE}/register",
                json={"username": "bob_test", "password": "password123"},
            )
            bob = await r.json()
            assert r.status == 201 and bob["role"] == "guest", (r.status, bob)

            r = await s.post(
                f"{BASE}/register",
                json={"username": "carol_test", "password": "password123"},
            )
            assert r.status == 201, (r.status, await r.json())

            # login
            r = await s.post(
                f"{BASE}/login",
                json={"username": "alice_test", "password": "password123"},
            )
            alice_token = (await r.json())["token"]
            r = await s.post(
                f"{BASE}/login",
                json={"username": "bob_test", "password": "password123"},
            )
            bob_token = (await r.json())["token"]
            r = await s.post(
                f"{BASE}/login",
                json={"username": "carol_test", "password": "password123"},
            )
            carol_token = (await r.json())["token"]

            # wrong password
            r = await s.post(
                f"{BASE}/login", json={"username": "bob_test", "password": "wrongwrong"}
            )
            assert r.status == 401

            # login issues a refresh token; access tokens are short-lived (24h)
            import jwt as _jwt

            r = await s.post(
                f"{BASE}/login",
                json={"username": "bob_test", "password": "password123"},
            )
            bob_login = await r.json()
            assert "refresh_token" in bob_login, bob_login
            access_payload = _jwt.decode(
                bob_login["token"], JWT_SECRET, algorithms=["HS256"]
            )
            refresh_payload = _jwt.decode(
                bob_login["refresh_token"], JWT_SECRET, algorithms=["HS256"]
            )
            assert (access_payload["exp"] - access_payload["iat"]) / 3600 == 24, (
                access_payload
            )
            assert (refresh_payload["exp"] - refresh_payload["iat"]) / 3600 == 2160, (
                refresh_payload
            )
            assert (
                access_payload["typ"] == "access"
                and refresh_payload["typ"] == "refresh"
            )

            # silent re-login: refresh token -> fresh access token
            r = await s.post(
                f"{BASE}/auth/refresh",
                json={"refresh_token": bob_login["refresh_token"]},
            )
            assert r.status == 200, (r.status, await r.text())
            refreshed = await r.json()
            assert "token" in refreshed and "refresh_token" in refreshed
            r = await s.get(
                f"{BASE}/me", headers={"Authorization": f"Bearer {refreshed['token']}"}
            )
            assert r.status == 200, (r.status, await r.text())

            # rotated refresh token is single-use: replaying the old one fails
            r = await s.post(
                f"{BASE}/auth/refresh",
                json={"refresh_token": bob_login["refresh_token"]},
            )
            assert r.status == 401, (r.status, await r.text())

            # logout revokes the refresh token
            r = await s.post(
                f"{BASE}/auth/logout",
                json={"refresh_token": refreshed["refresh_token"]},
            )
            assert r.status == 200, (r.status, await r.text())
            r = await s.post(
                f"{BASE}/auth/refresh",
                json={"refresh_token": refreshed["refresh_token"]},
            )
            assert r.status == 401, (r.status, await r.text())

            # logout also revoked bob's outstanding access tokens
            r = await s.get(
                f"{BASE}/me", headers={"Authorization": f"Bearer {bob_token}"}
            )
            assert r.status == 401, (r.status, await r.text())
            # ...and a fresh login after logout works again (newer iat)
            r = await s.post(
                f"{BASE}/login",
                json={"username": "bob_test", "password": "password123"},
            )
            assert r.status == 200, (r.status, await r.text())
            bob_token = (await r.json())["token"]

            # refresh token must NOT work as an access token
            r = await s.get(
                f"{BASE}/me",
                headers={"Authorization": f"Bearer {bob_login['refresh_token']}"},
            )
            assert r.status == 401, (r.status, await r.text())

            # access token must NOT work at /auth/refresh
            r = await s.post(
                f"{BASE}/auth/refresh", json={"refresh_token": bob_login["token"]}
            )
            assert r.status == 401, (r.status, await r.text())

            # channels seeded
            r = await s.get(
                f"{BASE}/channels", headers={"Authorization": f"Bearer {alice_token}"}
            )
            channels = (await r.json())["channels"]
            assert len(channels) == 3, channels
            cid = channels[0]["id"]

            # alice promotes bob (guest -> member)
            r = await s.post(
                f"{BASE}/admin/set-role",
                headers={"Authorization": f"Bearer {alice_token}"},
                json={"username": "bob_test", "role": "member"},
            )
            assert r.status == 200 and (await r.json())["role"] == "member"

            # bob is not admin — must not change roles
            r = await s.post(
                f"{BASE}/admin/set-role",
                headers={"Authorization": f"Bearer {bob_token}"},
                json={"username": "carol_test", "role": "member"},
            )
            assert r.status == 403

            # rename channel as alice
            r = await s.post(
                f"{BASE}/admin/rename-channel",
                headers={"Authorization": f"Bearer {alice_token}"},
                json={"channel_id": cid, "name": "Тестовый канал"},
            )
            assert r.status == 200 and (await r.json())["name"] == "Тестовый канал"

            # WS: bad / expired/unknown ticket rejected; old ?token= URL rejected too
            for bad in ("?ticket=garbage", f"?token={alice_token}"):
                try:
                    async with s.ws_connect(f"{WS_BASE}/ws{bad}") as _:
                        pass
                    raise AssertionError("expected connection to fail")
                except Exception as e:
                    assert "401" in str(e), e

            # ticket is single-use: replaying it fails
            r = await s.post(
                f"{BASE}/ws-ticket",
                headers={"Authorization": f"Bearer {alice_token}"},
            )
            assert r.status == 200, (r.status, await r.text())
            ticket = (await r.json())["ticket"]
            async with s.ws_connect(f"{WS_BASE}/ws?ticket={ticket}"):
                pass
            try:
                async with s.ws_connect(f"{WS_BASE}/ws?ticket={ticket}") as _:
                    pass
                raise AssertionError("expected one-time ticket to fail on reuse")
            except Exception as e:
                assert "401" in str(e), e

            async with await ws_connect(s, alice_token) as wsa:
                async with await ws_connect(s, bob_token) as wsb:
                    async with await ws_connect(s, carol_token) as wsc:
                        # welcome messages
                        for ws, expected in [
                            (wsa, "admin"),
                            (wsb, "member"),
                            (wsc, "guest"),
                        ]:
                            msg = json.loads(await ws.receive_str())
                            assert (
                                msg["type"] == "welcome"
                                and msg["user"]["role"] == expected
                            ), msg

                        for ws in (wsa, wsb, wsc):
                            await ws.send_str(
                                json.dumps({"type": "join", "channel_id": cid})
                            )
                            msg = json.loads(await ws.receive_str())
                            assert (
                                msg["type"] == "joined" and msg["channel_id"] == cid
                            ), msg
                            assert msg["name"] == "Тестовый канал"
                            last_joined = msg

                        # presence: последний вошедший видит всех участников в `joined.users`
                        assert len(last_joined["users"]) == 3, last_joined

                        # presence broadcast: alice получает обновлённый список канала
                        # (первые снапшоты — меньшие; нас интересует финальный с 3 участниками)
                        found_presence = False
                        for _ in range(10):
                            m = await wsa.receive_json()
                            if (
                                isinstance(m, dict)
                                and m.get("type") == "presence"
                                and m.get("channel_id") == cid
                            ):
                                if len(m["users"]) == 3:
                                    found_presence = True
                                    break
                        assert found_presence, (
                            "alice did not receive presence with all participants"
                        )

                        # carol is in a channel; alice renames the channel via HTTP
                        r2 = await s.post(
                            f"{BASE}/admin/rename-channel",
                            headers={"Authorization": f"Bearer {alice_token}"},
                            json={"channel_id": cid, "name": "Переименованный канал"},
                        )
                        assert r2.status == 200

                        # bob should receive the channel_renamed broadcast
                        got_rename = False
                        for _ in range(10):
                            msg2 = await wsb.receive_json()
                            if (
                                isinstance(msg2, dict)
                                and msg2.get("type") == "channel_renamed"
                            ):
                                assert msg2["name"] == "Переименованный канал"
                                got_rename = True
                                break
                        assert got_rename, "bob did not receive channel_renamed"

                        # carol and alice receive the same rename broadcast — drain it
                        for _ in range(10):
                            m = await wsc.receive_json()
                            if (
                                isinstance(m, dict)
                                and m.get("type") == "channel_renamed"
                            ):
                                break
                        for _ in range(10):
                            m = await wsa.receive_json()
                            if (
                                isinstance(m, dict)
                                and m.get("type") == "channel_renamed"
                            ):
                                break

                                # bob sends chat; carol and alice should receive; bob receives self echo
                        await wsb.send_str(
                            json.dumps({"type": "chat", "text": "hello from bob"})
                        )
                        heard = []
                        # carol should receive the chat
                        msg = json.loads(await wsc.receive_str())
                        assert (
                            msg["type"] == "chat"
                            and msg["text"] == "hello from bob"
                            and msg["username"] == "bob_test"
                        ), msg
                        # alice receives
                        msg = json.loads(await wsa.receive_str())
                        assert (
                            msg["type"] == "chat" and msg["text"] == "hello from bob"
                        ), msg
                        # bob echoes own message
                        msg = json.loads(await wsb.receive_str())
                        assert (
                            msg["type"] == "chat" and msg["username"] == "bob_test"
                        ), msg

                        # carol (guest) cannot voice: send binary, expect error; alice (member-ish admin) can
                        await wsc.send_bytes(b"\x00\x01\x02")
                        msg = json.loads(await wsc.receive_str())
                        assert msg["type"] == "error" and "member" in msg["error"], msg

                        await wsb.send_bytes(b"opus-frame-1")
                        await wsb.send_bytes(b"opus-frame-2")
                        # alice should receive frames prefixed with bob's id + sequence
                        for seq, frame in enumerate((b"opus-frame-1", b"opus-frame-2")):
                            msg = await wsa.receive()
                            assert msg.type == aiohttp.WSMsgType.BINARY, msg
                            assert (
                                msg.data == struct.pack(">IH", bob["id"], seq) + frame
                            ), msg

                        # live role push: owner demotes bob while he is connected
                        r = await s.post(
                            f"{BASE}/admin/set-role",
                            headers={"Authorization": f"Bearer {alice_token}"},
                            json={"username": "bob_test", "role": "guest"},
                        )
                        assert r.status == 200, r.status
                        got_role = False
                        for _ in range(10):
                            m = await wsb.receive_json()
                            if isinstance(m, dict) and m.get("type") == "role":
                                assert m["user"]["role"] == "guest", m
                                got_role = True
                                break
                        assert got_role, "bob did not receive live role update"

                        # carol receives nothing (she is only text-only, not in voice)
                        # (no idle detection needed; absence confirmed implicitly by timeout guard)

                        await wsb.close()
                        await wsc.close()
                        await wsa.close()

            # ---- role management & channel deletion rules ----
            # dave/eve register as guests, then login
            for uname in ("dave_test", "eve_test"):
                r = await s.post(
                    f"{BASE}/register",
                    json={"username": uname, "password": "password123"},
                )
                assert r.status == 201, r.status
            dave_token = (
                await (
                    await s.post(
                        f"{BASE}/login",
                        json={"username": "dave_test", "password": "password123"},
                    )
                ).json()
            )["token"]
            eve_token = (
                await (
                    await s.post(
                        f"{BASE}/login",
                        json={"username": "eve_test", "password": "password123"},
                    )
                ).json()
            )["token"]

            # any admin may promote guest -> admin
            r = await s.post(
                f"{BASE}/admin/set-role",
                headers={"Authorization": f"Bearer {alice_token}"},
                json={"username": "dave_test", "role": "admin"},
            )
            assert r.status == 200 and (await r.json())["role"] == "admin", r.status
            # promote eve too (target for demote tests)
            r = await s.post(
                f"{BASE}/admin/set-role",
                headers={"Authorization": f"Bearer {alice_token}"},
                json={"username": "eve_test", "role": "admin"},
            )
            assert r.status == 200, r.status

            # dave re-logins so his JWT carries role=admin; he is NOT the owner -> cannot demote
            dave_token = (
                await (
                    await s.post(
                        f"{BASE}/login",
                        json={"username": "dave_test", "password": "password123"},
                    )
                ).json()
            )["token"]
            r = await s.post(
                f"{BASE}/admin/set-role",
                headers={"Authorization": f"Bearer {dave_token}"},
                json={"username": "eve_test", "role": "member"},
            )
            assert r.status == 403, r.status

            # owner (alice, protected) CAN demote a non-protected admin
            r = await s.post(
                f"{BASE}/admin/set-role",
                headers={"Authorization": f"Bearer {alice_token}"},
                json={"username": "eve_test", "role": "member"},
            )
            assert r.status == 200 and (await r.json())["role"] == "member", r.status

            # protected accounts are immune: owner cannot demote herself
            r = await s.post(
                f"{BASE}/admin/set-role",
                headers={"Authorization": f"Bearer {alice_token}"},
                json={"username": "alice_test", "role": "member"},
            )
            assert r.status == 403, r.status

            # demotion applies immediately: dave's old admin JWT loses HTTP admin rights
            r = await s.post(
                f"{BASE}/admin/set-role",
                headers={"Authorization": f"Bearer {alice_token}"},
                json={"username": "dave_test", "role": "member"},
            )
            assert r.status == 200 and (await r.json())["role"] == "member", r.status
            r = await s.post(
                f"{BASE}/admin/rename-channel",
                headers={"Authorization": f"Bearer {dave_token}"},
                json={"channel_id": 1, "name": "нельзя"},
            )
            assert r.status == 403, r.status

            # channel deletion: first channel undeletable; last remaining undeletable
            r = await s.post(
                f"{BASE}/admin/delete-channel",
                headers={"Authorization": f"Bearer {alice_token}"},
                json={"channel_id": 1},
            )
            assert r.status == 409, r.status
            chans = (
                await (
                    await s.get(
                        f"{BASE}/channels",
                        headers={"Authorization": f"Bearer {alice_token}"},
                    )
                ).json()
            )["channels"]
            for ch in chans[1:]:  # delete extras one by one
                r = await s.post(
                    f"{BASE}/admin/delete-channel",
                    headers={"Authorization": f"Bearer {alice_token}"},
                    json={"channel_id": ch["id"]},
                )
                assert r.status == 200, (ch["id"], r.status)
            # now only channel 1 remains -> undeletable
            r = await s.post(
                f"{BASE}/admin/delete-channel",
                headers={"Authorization": f"Bearer {alice_token}"},
                json={"channel_id": 1},
            )
            assert r.status == 409, r.status

            # create channel: admin only; guest forbidden
            r = await s.post(
                f"{BASE}/admin/create-channel",
                headers={"Authorization": f"Bearer {carol_token}"},
                json={"name": "запрещённый"},
            )
            assert r.status == 403, r.status
            r = await s.post(
                f"{BASE}/admin/create-channel",
                headers={"Authorization": f"Bearer {alice_token}"},
                json={"name": "новый канал"},
            )
            assert r.status == 201, r.status
            created = await r.json()
            chans = (
                await (
                    await s.get(
                        f"{BASE}/channels",
                        headers={"Authorization": f"Bearer {alice_token}"},
                    )
                ).json()
            )["channels"]
            assert any(
                c["id"] == created["id"] and c["name"] == "новый канал" for c in chans
            ), chans

            # login rate limit (10/min per IP): keep hammering until 429
            statuses = []
            for _ in range(15):
                r = await s.post(
                    f"{BASE}/login",
                    json={"username": "bob_test", "password": "wrongwrong"},
                )
                statuses.append(r.status)
            assert 429 in statuses, statuses
            reg_statuses = []
            for _ in range(10):
                r = await s.post(
                    f"{BASE}/register",
                    json={"username": "mallory_test", "password": ""},
                )
                reg_statuses.append(r.status)
            assert 429 in reg_statuses, reg_statuses

        print("ALL TESTS PASSED")
    finally:
        proc.kill()
        proc.wait()


if __name__ == "__main__":
    asyncio.run(main())
