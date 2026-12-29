"""Embed factory.

Every message the bot sends is an embed, so all of them are built here: one
brand colour, one footer, consistent titles.  Nothing in the bot should create
a bare :class:`discord.Embed` or send a plain-text message.
"""

from __future__ import annotations

import discord

__all__ = [
    "BRAND_FOOTER",
    "COLOUR_ERROR",
    "COLOUR_INFO",
    "COLOUR_PRIMARY",
    "COLOUR_SUCCESS",
    "COLOUR_WARNING",
    "base",
    "error",
    "info",
    "success",
    "warning",
]

INVITE = "https://discord.gg/RHnxt66aUh"
BRAND = "Fischer Deobfuscator"
BRAND_FOOTER = f"{BRAND} • {INVITE}"

COLOUR_PRIMARY = discord.Colour.from_rgb(0x58, 0x65, 0xF2)
COLOUR_SUCCESS = discord.Colour.from_rgb(0x57, 0xF2, 0x87)
COLOUR_ERROR = discord.Colour.from_rgb(0xED, 0x42, 0x45)
COLOUR_WARNING = discord.Colour.from_rgb(0xFE, 0xE7, 0x5C)
COLOUR_INFO = discord.Colour.from_rgb(0x9B, 0x9F, 0xE8)
COLOUR_ACCENT = discord.Colour.from_rgb(0xFF, 0x7A, 0x45)


def base(
    description: str | None = None,
    *,
    title: str | None = None,
    colour: discord.Colour = COLOUR_PRIMARY,
    timestamp: bool = False,
) -> discord.Embed:
    """Create a branded embed."""

    embed = discord.Embed(
        title=title,
        description=description,
        colour=colour,
    )
    embed.set_footer(text=BRAND_FOOTER)
    if timestamp:
        embed.timestamp = discord.utils.utcnow()
    return embed


def info(description: str, *, title: str | None = None) -> discord.Embed:
    return base(description, title=title, colour=COLOUR_INFO)


def success(description: str, *, title: str | None = None) -> discord.Embed:
    return base(description, title=title, colour=COLOUR_SUCCESS)


def warning(description: str, *, title: str | None = None) -> discord.Embed:
    return base(description, title=title, colour=COLOUR_WARNING)


def error(description: str, *, title: str | None = None) -> discord.Embed:
    return base(description, title=title, colour=COLOUR_ERROR)
