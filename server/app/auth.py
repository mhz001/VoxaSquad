"""Password hashing and JWT helpers."""
import time

import jwt
from argon2 import PasswordHasher
from argon2.exceptions import InvalidHash, VerificationError

from . import config

_hasher = PasswordHasher()


def hash_password(password: str) -> str:
    return _hasher.hash(password)


def verify_password(password_hash: str, password: str) -> bool:
    try:
        _hasher.verify(password_hash, password)
        return True
    except (VerificationError, InvalidHash):
        return False


def create_token(user_id: int, username: str, role: str, token_type: str = "access") -> str:
    now = int(time.time())
    expire_hours = (
        config.REFRESH_EXPIRE_HOURS if token_type == "refresh" else config.JWT_EXPIRE_HOURS
    )
    return jwt.encode(
        {
            "sub": str(user_id),
            "username": username,
            "role": role,
            "typ": token_type,
            "iat": now,
            "exp": now + expire_hours * 3600,
        },
        config.JWT_SECRET,
        algorithm=config.JWT_ALGORITHM,
    )


def create_refresh_token(user_id: int) -> str:
    # Refresh tokens carry no role/username — those are re-read from the DB.
    return create_token(user_id, "", "", token_type="refresh")


def decode_token(token: str):
    try:
        payload = jwt.decode(token, config.JWT_SECRET, algorithms=[config.JWT_ALGORITHM])
    except jwt.PyJWTError:
        return None
    try:
        return {
            "user_id": int(payload["sub"]),
            "username": payload.get("username", ""),
            "role": payload.get("role", ""),
            "typ": payload.get("typ", "access"),
        }
    except (KeyError, TypeError, ValueError):
        return None
