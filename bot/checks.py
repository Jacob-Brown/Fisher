"""Command checks shared by the cogs."""

from __future__ import annotations

import discord
from discord.ext import commands

__all__ = [
    "BotCheckFailure",
    "StatusRequired",
    "command_channel",
    "is_moderator",
    "moderator_only",
    "owner_only",
    "status_required",
]


class BotCheckFailure(commands.CheckFailure):
    """A check failed and the message is safe to show to the user."""


class StatusRequired(BotCheckFailure):
    """The author is missing the required custom status."""


def command_channel():
    """Restrict a command to the configured command channel."""

    async def predicate(ctx: commands.Context) -> bool:
        if ctx.channel is not None and ctx.channel.id == ctx.bot.settings.command_channel_id:
            return True
        raise BotCheckFailure(
            f"Use `.{ctx.invoked_with}` in <#{ctx.bot.settings.command_channel_id}>."
        )

    return commands.check(predicate)


def status_required():
    """Require the invite link in the author's custom status."""

    async def predicate(ctx: commands.Context) -> bool:
        if ctx.author.id in ctx.bot.eligible_users:
            return True
        required = ctx.bot.settings.required_status
        raise StatusRequired(
            f"To use `.deobf`, `.fetch`, and `.get`, add `{required}` to your custom status."
        )

    return commands.check(predicate)


def owner_only():
    """Restrict a command to the bot owner(s)."""

    async def predicate(ctx: commands.Context) -> bool:
        if ctx.bot.settings.is_owner(ctx.author.id):
            return True
        raise BotCheckFailure("Only the bot owner can use this command.")

    return commands.check(predicate)


async def is_moderator(ctx: commands.Context) -> bool:
    """Owner, registered moderator, or holder of a moderator role."""

    settings = ctx.bot.settings
    author = ctx.author
    if settings.is_owner(author.id):
        return True

    store = ctx.bot.moderation
    async with store.lock:
        moderators = set(store.data.moderators)
    if author.id in moderators:
        return True

    if isinstance(author, discord.Member):
        role_ids = {role.id for role in author.roles}
        return bool(role_ids & set(settings.moderator_role_ids))
    return False


def moderator_only():
    """Restrict a command to moderators."""

    async def predicate(ctx: commands.Context) -> bool:
        if await is_moderator(ctx):
            return True
        raise BotCheckFailure("You are not allowed to use moderation commands.")

    return commands.check(predicate)
