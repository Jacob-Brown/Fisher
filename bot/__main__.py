"""Entry point: ``python -m bot`` (or ``python run.py``)."""

from __future__ import annotations

import asyncio
import contextlib
import logging
import sys

import discord

from .app import FischerBot
from .config import ConfigError, load_settings

__all__ = ["main"]

log = logging.getLogger("bot")


def configure_logging(level: str = "INFO") -> None:
    logging.basicConfig(
        level=getattr(logging, level.upper(), logging.INFO),
        format="%(asctime)s %(levelname)-7s %(name)s: %(message)s",
        datefmt="%Y-%m-%d %H:%M:%S",
        stream=sys.stdout,
        force=True,
    )
    logging.getLogger("discord.http").setLevel(logging.WARNING)


def _install_uvloop() -> bool:
    """Use uvloop when it is installed; it is a drop-in speed-up on Linux."""

    try:
        import uvloop  # type: ignore[import-not-found]
    except ImportError:
        return False
    asyncio.set_event_loop_policy(uvloop.EventLoopPolicy())
    return True


def main() -> int:
    configure_logging()

    try:
        settings = load_settings()
    except ConfigError as error:
        log.critical("configuration error: %s", error)
        return 2

    if _install_uvloop():
        log.info("uvloop event loop enabled")

    bot = FischerBot(settings)
    try:
        bot.run(settings.token, log_handler=None)
    except discord.LoginFailure:
        log.critical("Discord rejected the bot token")
        return 1
    except KeyboardInterrupt:
        log.info("interrupted, shutting down")
    finally:
        if not bot.is_closed():
            with contextlib.suppress(Exception):  # best effort shutdown
                asyncio.run(bot.close())
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
