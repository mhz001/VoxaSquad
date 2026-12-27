"""Central configuration for the VoxaSquad server."""

import os
from pathlib import Path

BASE_DIR = Path(__file__).resolve().parent.parent

HOST = os.environ.get("VOXA_HOST", "0.0.0.0")
# Unpopular port (49152-65535) to avoid clashes with common services.
PORT = int(os.environ.get("VOXA_PORT", "56921"))

DB_PATH = Path(os.environ.get("VOXA_DB", str(BASE_DIR / "voxa.db")))

DEV_JWT_SECRET = "dev-secret-change-me"
JWT_SECRET = os.environ.get("VOXA_JWT_SECRET", DEV_JWT_SECRET)
JWT_ALGORITHM = "HS256"
JWT_EXPIRE_HOURS = 24  # access token
REFRESH_EXPIRE_HOURS = 2160  # refresh token: 90 days

MAX_TEXT_LEN = 1000
MAX_MESSAGES_PER_CHANNEL = 500
HISTORY_LIMIT = 50

DEFAULT_CHANNELS = ("Общий", "Геймеры", "Разработка")
