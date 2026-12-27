"""Password hashing and JWT helpers."""

import hashlib
import hmac
import os
import time

import jwt

from . import config

# Memory-hard KDF из стандартной библиотеки (hashlib.scrypt) — без нативных
# зависимостей: сервер ставится на musl/OpenWrt без компиляции C-расширений
# для хешинга паролей. Параметры ~ эквивалентны прежнему argon2id по стойкости,
# но память 16 МБ на верификацию (легче дефолтного argon2 с его 64 МБ).
_SCRYPT_N = 2**14
_SCRYPT_R = 8
_SCRYPT_P = 1
_SCRYPT_DKLEN = 32
_SCRYPT_MAXMEM = 64 * 1024 * 1024


def hash_password(password: str) -> str:
    salt = os.urandom(16)
    dk = hashlib.scrypt(
        password.encode(),
        salt=salt,
        n=_SCRYPT_N,
        r=_SCRYPT_R,
        p=_SCRYPT_P,
        dklen=_SCRYPT_DKLEN,
        maxmem=_SCRYPT_MAXMEM,
    )
    return f"scrypt${_SCRYPT_N}${_SCRYPT_R}${_SCRYPT_P}${salt.hex()}${dk.hex()}"


def _verify_scrypt(password_hash: str, password: str) -> bool:
    try:
        _, n, r, p, salt_hex, dk_hex = password_hash.split("$")
        if (int(n), int(r), int(p)) != (_SCRYPT_N, _SCRYPT_R, _SCRYPT_P):
            return False
        expected = bytes.fromhex(dk_hex)
        dk = hashlib.scrypt(
            password.encode(),
            salt=bytes.fromhex(salt_hex),
            n=int(n),
            r=int(r),
            p=int(p),
            dklen=len(expected),
            maxmem=_SCRYPT_MAXMEM,
        )
        return hmac.compare_digest(dk, expected)
    except (ValueError, TypeError):
        return False


def _verify_argon2(password_hash: str, password: str) -> bool:
    """Legacy-хэши старого сервера (argon2id). Проверяются только если модуль
    установлен на машине сервера; при успешном логине хэш рехашится в scrypt."""
    try:
        from argon2 import PasswordHasher
        from argon2.exceptions import InvalidHash, VerificationError
    except ImportError:
        return False
    try:
        PasswordHasher().verify(password_hash, password)
        return True
    except (VerificationError, InvalidHash):
        return False


def verify_password(password_hash: str, password: str) -> bool:
    if password_hash.startswith("scrypt$"):
        return _verify_scrypt(password_hash, password)
    if password_hash.startswith("$argon2"):
        return _verify_argon2(password_hash, password)
    return False


def needs_rehash(password_hash: str) -> bool:
    """True для хэшей в устаревшем формате (argon2) — апгрейд при следующем логине."""
    return not password_hash.startswith("scrypt$")


def create_token(
    user_id: int,
    username: str,
    role: str,
    token_type: str = "access",
    jti: str = "",
) -> str:
    # Float iat so tokens issued after a logout/revocation bump (tokens_valid_after)
    # compare correctly without a same-second race.
    now = time.time()
    expire_hours = (
        config.REFRESH_EXPIRE_HOURS
        if token_type == "refresh"
        else config.JWT_EXPIRE_HOURS
    )
    claims = {
        "sub": str(user_id),
        "username": username,
        "role": role,
        "typ": token_type,
        "iat": now,
        "exp": now + expire_hours * 3600,
    }
    if jti:
        claims["jti"] = jti
    return jwt.encode(claims, config.JWT_SECRET, algorithm=config.JWT_ALGORITHM)


def create_refresh_token(user_id: int, jti: str) -> str:
    # Refresh tokens carry no role/username — those are re-read from the DB.
    # jti is stored in refresh_tokens so the token is single-use and revocable.
    return create_token(user_id, "", "", token_type="refresh", jti=jti)


def decode_token(token: str):
    try:
        payload = jwt.decode(
            token, config.JWT_SECRET, algorithms=[config.JWT_ALGORITHM]
        )
    except jwt.PyJWTError:
        return None
    try:
        return {
            "user_id": int(payload["sub"]),
            "username": payload.get("username", ""),
            "role": payload.get("role", ""),
            "typ": payload.get("typ", "access"),
            "jti": payload.get("jti", ""),
            "iat": payload.get("iat", 0),
            "exp": payload.get("exp", 0),
        }
    except (KeyError, TypeError, ValueError):
        return None
