"""User-facing error types.

Anything raised as a :class:`BotError` is shown to the user as
``Command failed: <message>`` without a stack trace, mirroring the Rust bot.
"""

from __future__ import annotations

from discord.ext import commands

__all__ = ["BotError", "CommandFailed", "UsageError"]


class BotError(commands.CommandError):
    """Base class for expected, user-facing failures."""


class CommandFailed(BotError):
    """A command could not complete; the message is safe to show."""


class UsageError(CommandFailed):
    """The arguments were wrong; the message usually shows the usage line."""
