"""Reusable component views.

Ticket, honeypot and giveaway views are persistent: they are registered once at
start-up so their buttons keep working across restarts.  Result, upload and
engine-selection views are per-message (their custom IDs embed a one-off key)
and live only as long as the process, exactly like the Rust bot's in-memory
jobs.
"""

from __future__ import annotations

from collections.abc import Sequence
from typing import TYPE_CHECKING

import discord

from .config import Deobfuscator

if TYPE_CHECKING:  # pragma: no cover
    from .cogs.tickets import TicketsCog

__all__ = [
    "DeobfuscatorSelectView",
    "GiveawayView",
    "HoneypotPanelView",
    "ResultView",
    "TicketControlsView",
    "TicketPanelView",
    "UploadProviderView",
]


class ResultView(discord.ui.View):
    """``Download`` / ``Upload`` buttons attached to a finished result."""

    def __init__(self, owner, key: str) -> None:
        super().__init__(timeout=None)
        self.add_item(_DownloadButton(owner, key))
        self.add_item(_UploadButton(owner, key))


class _DownloadButton(discord.ui.Button):
    def __init__(self, owner, key: str) -> None:
        super().__init__(
            label="Download", style=discord.ButtonStyle.primary, custom_id=f"download:{key}"
        )
        self._owner = owner
        self._key = key

    async def callback(self, interaction: discord.Interaction) -> None:
        await self._owner.handle_download(interaction, self._key)


class _UploadButton(discord.ui.Button):
    def __init__(self, owner, key: str) -> None:
        super().__init__(
            label="Upload", style=discord.ButtonStyle.secondary, custom_id=f"upload:{key}"
        )
        self._owner = owner
        self._key = key

    async def callback(self, interaction: discord.Interaction) -> None:
        await self._owner.handle_upload_menu(interaction, self._key)


class UploadProviderView(discord.ui.View):
    """Paste-provider picker shown after pressing ``Upload``."""

    def __init__(self, owner, key: str) -> None:
        super().__init__(timeout=None)
        self.add_item(_ProviderButton(owner, key, "upload_rubis", "Rubis"))
        self.add_item(_ProviderButton(owner, key, "upload_pastefy", "Pastefy"))


class _ProviderButton(discord.ui.Button):
    def __init__(self, owner, key: str, prefix: str, label: str) -> None:
        super().__init__(
            label=label, style=discord.ButtonStyle.primary, custom_id=f"{prefix}:{key}"
        )
        self._owner = owner
        self._key = key
        self._provider = "rubis" if prefix.endswith("rubis") else "pastefy"

    async def callback(self, interaction: discord.Interaction) -> None:
        await self._owner.handle_upload(interaction, self._key, self._provider)


class DeobfuscatorSelectView(discord.ui.View):
    """Engine picker for a queued ``.deobf`` input."""

    def __init__(self, owner, key: str, deobfuscators: Sequence[Deobfuscator]) -> None:
        super().__init__(timeout=None)
        select = _DeobfuscatorSelect(owner, key, deobfuscators)
        self.add_item(select)


class _DeobfuscatorSelect(discord.ui.Select):
    def __init__(self, owner, key: str, deobfuscators: Sequence[Deobfuscator]) -> None:
        super().__init__(
            placeholder="Select from the following deobfuscators",
            custom_id=f"deobf_select:{key}",
            options=[
                discord.SelectOption(label=engine.name[:100], value=str(index))
                for index, engine in enumerate(deobfuscators[:25])
            ],
        )
        self._owner = owner
        self._key = key

    async def callback(self, interaction: discord.Interaction) -> None:
        await self._owner.handle_deobfuscator_select(interaction, self._key, self.values[0])


class TicketPanelView(discord.ui.View):
    """Persistent "Create a ticket" panel."""

    def __init__(self, cog: TicketsCog) -> None:
        super().__init__(timeout=None)
        self.add_item(_CreateTicketButton(cog))


class _CreateTicketButton(discord.ui.Button):
    def __init__(self, cog: TicketsCog) -> None:
        super().__init__(
            label="Create a ticket",
            style=discord.ButtonStyle.primary,
            custom_id="ticket:create",
        )
        self._cog = cog

    async def callback(self, interaction: discord.Interaction) -> None:
        await self._cog.create_ticket(interaction)


class TicketControlsView(discord.ui.View):
    """Persistent ``Claim`` / ``Close`` controls inside a ticket channel."""

    def __init__(self, cog: TicketsCog, *, claimed: bool = False) -> None:
        super().__init__(timeout=None)
        self.add_item(_ClaimButton(cog, claimed=claimed))
        self.add_item(_CloseButton(cog))


class _ClaimButton(discord.ui.Button):
    def __init__(self, cog: TicketsCog, *, claimed: bool) -> None:
        super().__init__(
            label="Claimed" if claimed else "Claim",
            style=discord.ButtonStyle.secondary,
            custom_id="ticket:claim",
            disabled=claimed,
        )
        self._cog = cog

    async def callback(self, interaction: discord.Interaction) -> None:
        await self._cog.claim_ticket(interaction)


class _CloseButton(discord.ui.Button):
    def __init__(self, cog: TicketsCog) -> None:
        super().__init__(label="Close", style=discord.ButtonStyle.danger, custom_id="ticket:close")
        self._cog = cog

    async def callback(self, interaction: discord.Interaction) -> None:
        await self._cog.close_ticket(interaction)


class HoneypotPanelView(discord.ui.View):
    """Warning panel with a disabled, purely cosmetic counter button."""

    def __init__(self, caught: int = 0) -> None:
        super().__init__(timeout=None)
        self.add_item(
            discord.ui.Button(
                label=f"Caught: {caught}",
                style=discord.ButtonStyle.secondary,
                custom_id="honeypot:counter",
                disabled=True,
            )
        )


class GiveawayView(discord.ui.View):
    """Persistent ``Enter Giveaway`` button."""

    def __init__(self, cog, entries: int = 0) -> None:
        super().__init__(timeout=None)
        self.add_item(_EnterGiveawayButton(cog, entries))


class _EnterGiveawayButton(discord.ui.Button):
    def __init__(self, cog, entries: int) -> None:
        super().__init__(
            label=f"Enter Giveaway ({entries})",
            style=discord.ButtonStyle.success,
            custom_id="giveaway:enter",
        )
        self._cog = cog

    async def callback(self, interaction: discord.Interaction) -> None:
        await self._cog.enter_giveaway(interaction)
