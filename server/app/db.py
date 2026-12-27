"""SQLite persistence (aiosqlite)."""

import time

import aiosqlite

from . import config

SCHEMA = """
CREATE TABLE IF NOT EXISTS users (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    username TEXT NOT NULL UNIQUE COLLATE NOCASE,
    password_hash TEXT NOT NULL,
    role TEXT NOT NULL DEFAULT 'guest',
    created_at REAL NOT NULL
);
CREATE TABLE IF NOT EXISTS channels (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL,
    created_at REAL NOT NULL
);
CREATE TABLE IF NOT EXISTS messages (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    channel_id INTEGER NOT NULL REFERENCES channels(id),
    sender_id INTEGER NOT NULL REFERENCES users(id),
    text TEXT NOT NULL,
    created_at REAL NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_messages_channel ON messages(channel_id, id);
CREATE TABLE IF NOT EXISTS refresh_tokens (
    jti TEXT PRIMARY KEY,
    user_id INTEGER NOT NULL,
    expires_at REAL NOT NULL
);
"""


class Database:
    def __init__(self):
        self._conn: aiosqlite.Connection | None = None

    @property
    def conn(self) -> aiosqlite.Connection:
        """Active connection, or RuntimeError if not connected."""
        if self._conn is None:
            raise RuntimeError("Database is not connected")
        return self._conn

    async def connect(self):
        self._conn = await aiosqlite.connect(str(config.DB_PATH))
        conn = self._conn
        assert conn is not None
        conn.row_factory = aiosqlite.Row
        await conn.executescript(SCHEMA)
        await self._migrate()
        await self._seed_default_channels()
        await self.conn.commit()

    async def close(self):
        if self._conn is not None:
            await self._conn.close()
            self._conn = None

    async def _migrate(self):
        """Add columns introduced after the initial schema."""
        cur = await self.conn.execute("PRAGMA table_info(users)")
        cols = {row["name"] for row in await cur.fetchall()}
        if "protected" not in cols:
            await self.conn.execute(
                "ALTER TABLE users ADD COLUMN protected INTEGER NOT NULL DEFAULT 0"
            )
        if "tokens_valid_after" not in cols:
            await self.conn.execute(
                "ALTER TABLE users ADD COLUMN tokens_valid_after REAL NOT NULL DEFAULT 0"
            )

    async def _seed_default_channels(self):
        cur = await self.conn.execute("SELECT COUNT(*) AS c FROM channels")
        row = await cur.fetchone()
        assert row is not None
        if row["c"] == 0:
            for name in config.DEFAULT_CHANNELS:
                await self.conn.execute(
                    "INSERT INTO channels(name, created_at) VALUES (?, ?)",
                    (name, time.time()),
                )

    # -- users --
    async def register_user(self, username, password_hash):
        """Create a user in one IMMEDIATE transaction.

        The first registered user becomes the admin AND protected owner; doing the
        count and insert atomically means two concurrent first registrations
        cannot both become admin. Raises sqlite3.IntegrityError on duplicate name.
        """
        await self.conn.execute("BEGIN IMMEDIATE")
        try:
            cur = await self.conn.execute("SELECT COUNT(*) AS c FROM users")
            row = await cur.fetchone()
            assert row is not None
            is_first = row["c"] == 0
            cur = await self.conn.execute(
                "INSERT INTO users(username, password_hash, role, created_at, protected)"
                " VALUES (?, ?, ?, ?, ?)",
                (
                    username,
                    password_hash,
                    "admin" if is_first else "guest",
                    time.time(),
                    int(is_first),
                ),
            )
            await self.conn.commit()
        except Exception:
            await self.conn.rollback()
            raise
        row = await self.get_user_by_id(cur.lastrowid)
        if row is None:
            raise RuntimeError("Failed to load newly created user")
        return row

    async def bump_tokens_valid_after(self, user_id):
        """Invalidate every access token issued for the user before now."""
        await self.conn.execute(
            "UPDATE users SET tokens_valid_after = ? WHERE id = ?",
            (time.time(), user_id),
        )
        await self.conn.commit()

    async def get_user_by_username(self, username):
        cur = await self.conn.execute(
            "SELECT * FROM users WHERE username = ?", (username,)
        )
        return await cur.fetchone()

    async def get_user_by_id(self, user_id):
        cur = await self.conn.execute("SELECT * FROM users WHERE id = ?", (user_id,))
        return await cur.fetchone()

    async def add_refresh_token(self, jti, user_id, expires_at):
        await self.conn.execute(
            "DELETE FROM refresh_tokens WHERE expires_at < ?", (time.time(),)
        )
        await self.conn.execute(
            "INSERT INTO refresh_tokens(jti, user_id, expires_at) VALUES (?, ?, ?)",
            (jti, user_id, expires_at),
        )
        await self.conn.commit()

    async def consume_refresh_token(self, jti):
        """Delete a refresh token; False if unknown or already used (revoked/rotated)."""
        cur = await self.conn.execute(
            "DELETE FROM refresh_tokens WHERE jti = ?", (jti,)
        )
        await self.conn.commit()
        return cur.rowcount > 0

    async def set_role(self, username, role):
        """Change a user's role. Protected accounts (owner) are immune."""
        if role not in ("guest", "member", "admin"):
            return None
        row = await self.get_user_by_username(username)
        if row is None or row["protected"]:
            return None
        await self.conn.execute(
            "UPDATE users SET role = ? WHERE id = ?", (role, row["id"])
        )
        await self.conn.commit()
        return await self.get_user_by_id(row["id"])

    async def update_password_hash(self, user_id, password_hash):
        """Store a new password hash (legacy-format upgrade on login)."""
        await self.conn.execute(
            "UPDATE users SET password_hash = ? WHERE id = ?", (password_hash, user_id)
        )
        await self.conn.commit()

    async def count_channels(self):
        async with self.conn.execute("SELECT COUNT(*) FROM channels") as cur:
            row = await cur.fetchone()
        assert row is not None
        return int(row[0])

    async def delete_channel(self, channel_id):
        """Delete a channel with its messages. First and last channels are undeletable."""
        if channel_id == 1:
            return False
        if await self.count_channels() <= 1:
            return False
        await self.conn.execute(
            "DELETE FROM messages WHERE channel_id = ?", (channel_id,)
        )
        await self.conn.execute("DELETE FROM channels WHERE id = ?", (channel_id,))
        await self.conn.commit()
        return True

    async def create_channel(self, name):
        """Create a new channel; returns the fresh row."""
        cur = await self.conn.execute(
            "INSERT INTO channels(name, created_at) VALUES (?, ?)", (name, time.time())
        )
        await self.conn.commit()
        return await self.get_channel(cur.lastrowid)

    # -- channels --
    async def list_channels(self):
        cur = await self.conn.execute("SELECT id, name FROM channels ORDER BY id")
        return [dict(r) for r in await cur.fetchall()]

    async def get_channel(self, channel_id):
        cur = await self.conn.execute(
            "SELECT * FROM channels WHERE id = ?", (channel_id,)
        )
        row = await cur.fetchone()
        return dict(row) if row else None

    async def rename_channel(self, channel_id, name):
        cur = await self.conn.execute(
            "UPDATE channels SET name = ? WHERE id = ?", (name, channel_id)
        )
        if cur.rowcount == 0:
            return None
        await self.conn.commit()
        return await self.get_channel(channel_id)

    # -- messages --
    async def save_message(self, channel_id, sender_id, text):
        ts = time.time()
        cur = await self.conn.execute(
            "INSERT INTO messages(channel_id, sender_id, text, created_at) VALUES (?, ?, ?, ?)",
            (channel_id, sender_id, text, ts),
        )
        await self._trim_messages(channel_id)
        await self.conn.commit()
        return {
            "id": cur.lastrowid,
            "channel_id": channel_id,
            "sender_id": sender_id,
            "text": text,
            "created_at": ts,
        }

    async def _trim_messages(self, channel_id):
        cur = await self.conn.execute(
            "SELECT COUNT(*) AS c FROM messages WHERE channel_id = ?", (channel_id,)
        )
        row = await cur.fetchone()
        assert row is not None
        excess = row["c"] - config.MAX_MESSAGES_PER_CHANNEL
        if excess > 0:
            await self.conn.execute(
                "DELETE FROM messages WHERE id IN (SELECT id FROM messages WHERE channel_id = ? ORDER BY id ASC LIMIT ?)",
                (channel_id, excess),
            )

    async def recent_messages(self, channel_id, limit=None):
        limit = limit or config.HISTORY_LIMIT
        cur = await self.conn.execute(
            "SELECT m.id, m.channel_id, m.sender_id, m.text, m.created_at, u.username FROM messages m "
            "JOIN users u ON u.id = m.sender_id WHERE m.channel_id = ? ORDER BY m.id DESC LIMIT ?",
            (channel_id, limit),
        )
        rows = await cur.fetchall()
        return [dict(r) for r in reversed(list(rows))]


db = Database()
