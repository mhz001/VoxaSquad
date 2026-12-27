"""Application factory: routes and lifecycle hooks."""

import secrets
from pathlib import Path

from aiohttp import web

from . import config
from . import db as db_module
from . import routes, ws as ws_module


def _ensure_jwt_secret():
    """Never keep the public dev default in production: generate and persist a secret."""
    if config.JWT_SECRET != config.DEV_JWT_SECRET:
        return
    path = Path(config.DB_PATH).parent / ".jwt_secret"
    try:
        secret = path.read_text(encoding="utf-8").strip()
    except OSError:
        secret = secrets.token_urlsafe(48)
        try:
            path.write_text(secret, encoding="utf-8")
            print(f"VOXA_JWT_SECRET is not set — generated a secret in {path}")
        except OSError:
            print(
                "WARNING: VOXA_JWT_SECRET is not set — using a temporary random secret"
            )
    if secret:
        config.JWT_SECRET = secret


async def _on_startup(app):
    _ensure_jwt_secret()
    await db_module.db.connect()


async def _on_cleanup(app):
    await db_module.db.close()


def make_app():
    app = web.Application()
    app.on_startup.append(_on_startup)
    app.on_cleanup.append(_on_cleanup)

    app.router.add_post("/register", routes.handle_register)
    app.router.add_post("/login", routes.handle_login)
    app.router.add_post("/auth/refresh", routes.handle_refresh)
    app.router.add_post("/auth/logout", routes.handle_logout)
    app.router.add_post("/ws-ticket", routes.require_auth(routes.handle_ws_ticket))
    app.router.add_get("/channels", routes.require_auth(routes.handle_channels))
    app.router.add_get("/me", routes.require_auth(routes.handle_me))
    app.router.add_post(
        "/admin/rename-channel",
        routes.require_auth(routes.require_admin(routes.handle_rename_channel)),
    )
    app.router.add_post(
        "/admin/set-role",
        routes.require_auth(routes.require_admin(routes.handle_set_role)),
    )
    app.router.add_post(
        "/admin/delete-channel",
        routes.require_auth(routes.require_admin(routes.handle_delete_channel)),
    )
    app.router.add_post(
        "/admin/create-channel",
        routes.require_auth(routes.require_admin(routes.handle_create_channel)),
    )
    app.router.add_get("/ws", ws_module.ws_handler)
    return app


def run():
    app = make_app()
    web.run_app(app, host=config.HOST, port=config.PORT)


def main():
    run()


if __name__ == "__main__":
    main()
