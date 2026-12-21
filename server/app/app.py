"""Application factory: routes and lifecycle hooks."""
from aiohttp import web

from . import config
from . import db as db_module
from . import routes, ws as ws_module


async def _on_startup(app):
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
    app.router.add_get("/channels", routes.require_auth(routes.handle_channels))
    app.router.add_get("/me", routes.require_auth(routes.handle_me))
    app.router.add_post(
        "/admin/promote",
        routes.require_auth(routes.require_admin(routes.handle_promote)),
    )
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
