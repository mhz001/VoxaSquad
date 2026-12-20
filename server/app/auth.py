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


def create_token(user_id: int, username: str, role: str, expire_hours: int | None = None) -> str:
    now = int(time.time())
    return jwt.encode(
        {
            "sub": str(user_id),
            "username": username,
            "role": role,
            "iat": now,
            "exp": now + (expire_hours if expire_hours is not None else config.JWT_EXPIRE_HOURS) * 3600,
        },
        config.JWT_SECRET,
        algorithm=config.JWT_ALGORITHM,
    )


def decode_token(token: str):
    try:
        payload = jwt.decode(token, config.JWT_SECRET, algorithms=[config.JWT_ALGORITHM])
    except jwt.PyJWTError:
        return None
    try:
        return {
            "user_id": int(payload["sub"]),
            "username": payload["username"],
            "role": payload["role"],
        }
    except (KeyError, TypeError, ValueError):
        return None
