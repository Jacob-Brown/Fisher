"""Small wrappers so interaction replies never explode on a double response."""

from __future__ import annotations

import logging
from typing import Any

import discord

__all__ = ["defer", "edit_original", "respond"]

log = logging.getLogger(__name__)


async def defer(interaction: discord.Interaction, *, ephemeral: bool = True) -> bool:
    """Acknowledge an interaction; ``False`` if it was already answered."""

    try:
        await interaction.response.defer(ephemeral=ephemeral, thinking=True)
        return True
    except discord.InteractionResponded:
        return False
    except discord.HTTPException as error:  # pragma: no cover - network dependent
        log.warning("failed to acknowledge interaction %s: %s", interaction.id, error)
        return False


async def respond(
    interaction: discord.Interaction,
    embed: discord.Embed | None = None,
    *,
    view: discord.ui.View | None = None,
    ephemeral: bool = True,
    file: discord.File | None = None,
) -> bool:
    """Reply to an interaction; ``False`` if nothing could be delivered."""

    kwargs: dict[str, Any] = {"ephemeral": ephemeral}
    if embed is not None:
        kwargs["embed"] = embed
    if view is not None:
        kwargs["view"] = view
    if file is not None:
        kwargs["file"] = file

    try:
        await interaction.response.send_message(**kwargs)
        return True
    except discord.InteractionResponded:
        kwargs.pop("ephemeral", None)
        try:
            await interaction.followup.send(**kwargs)
            return True
        except discord.HTTPException as error:  # pragma: no cover - network dependent
            log.warning("failed to send follow-up: %s", error)
    except discord.HTTPException as error:  # pragma: no cover - network dependent
        log.warning("failed to respond to interaction: %s", error)
    return False


async def edit_original(
    interaction: discord.Interaction,
    embed: discord.Embed | None = None,
    *,
    view: discord.ui.View | None = discord.utils.MISSING,
    file: discord.File | None = None,
    attachments: list[discord.Attachment] | None = None,
) -> None:
    """Edit the interaction's original response."""

    kwargs: dict[str, Any] = {}
    if embed is not None:
        kwargs["embed"] = embed
    if view is not discord.utils.MISSING:
        kwargs["view"] = view
    if file is not None:
        kwargs["file"] = file
    if attachments is not None:
        kwargs["attachments"] = attachments

    try:
        await interaction.edit_original_response(**kwargs)
    except discord.HTTPException as error:  # pragma: no cover - network dependent
        log.warning("failed to edit interaction response: %s", error)
