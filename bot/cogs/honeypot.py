"""The honeypot channel: kick anyone who posts, and count the catches."""

from __future__ import annotations

import logging

import discord
from discord.ext import commands

from .. import checks, embeds
from ..views import HoneypotPanelView

__all__ = ["Honeypot"]

log = logging.getLogger(__name__)

PANEL_TEXT = (
    "DO NOT SEND ANY MESSAGES HERE!\n"
    "This channel is to catch scammers who have been hacked."
)


class Honeypot(commands.Cog, name="Honeypot"):
    """Warning panel plus automatic kicks."""

    def __init__(self, bot) -> None:
        self.bot = bot
        self.settings = bot.settings

    @commands.command(name="honeypot")
    @checks.command_channel()
    async def honeypot(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.honeypot — post or refresh the honeypot panel."""

        try:
            await self.send_panel()
        except Exception as error:  # noqa: BLE001 - reported to the user
            log.warning("failed to send the honeypot panel: %s", error)
            await ctx.reply(
                embed=embeds.error(
                    "Could not send the honeypot panel. Check the bot's channel permissions."
                ),
                mention_author=False,
            )
            return
        await ctx.reply(embed=embeds.success("Honeypot panel refreshed."), mention_author=False)

    def _panel_embed(self) -> discord.Embed:
        return embeds.warning(PANEL_TEXT, title="Honeypot")

    async def send_panel(self) -> None:
        channel = self.bot.get_channel(self.settings.honeypot_channel_id)
        if channel is None:
            channel = await self.bot.fetch_channel(self.settings.honeypot_channel_id)
        if not isinstance(channel, discord.abc.Messageable):
            raise RuntimeError("the honeypot channel is not messageable")

        store = self.bot.honeypot
        async with store.lock:
            caught = store.data.caught
            message_id = store.data.panel_message_id

        if message_id is not None:
            try:
                message = channel.get_partial_message(message_id)
                await message.edit(
                    embed=self._panel_embed(), view=HoneypotPanelView(caught)
                )
                return
            except discord.HTTPException as error:
                log.info(
                    "could not update the existing honeypot panel, posting a new one: %s",
                    error,
                )

        panel = await channel.send(
            embed=self._panel_embed(), view=HoneypotPanelView(caught)
        )
        async with store.lock:
            store.data.panel_message_id = panel.id
            await store.save()

    async def restore_panel(self) -> None:
        store = self.bot.honeypot
        async with store.lock:
            has_panel = store.data.panel_message_id is not None
        if has_panel:
            await self.send_panel()

    @commands.Cog.listener()
    async def on_message(self, message: discord.Message) -> None:
        if message.author.bot:
            return
        if message.channel.id != self.settings.honeypot_channel_id:
            return
        if message.guild is None:
            return

        try:
            await message.guild.kick(
                message.author, reason="Sent a message in the honeypot channel."
            )
        except discord.HTTPException as error:
            log.warning(
                "could not kick %s for posting in the honeypot channel: %s",
                message.author.id,
                error,
            )
            return

        store = self.bot.honeypot
        async with store.lock:
            store.data.caught += 1
            caught = store.data.caught
            message_id = store.data.panel_message_id
            try:
                await store.save()
            except Exception as error:  # noqa: BLE001 - keep counting in memory
                log.warning("failed to persist the honeypot count: %s", error)

        if message_id is None:
            return
        channel = self.bot.get_channel(self.settings.honeypot_channel_id)
        if not isinstance(channel, discord.TextChannel):
            return
        try:
            panel = channel.get_partial_message(message_id)
            await panel.edit(embed=self._panel_embed(), view=HoneypotPanelView(caught))
        except discord.HTTPException as error:
            log.warning("failed to update the honeypot counter panel: %s", error)


async def setup(bot) -> None:
    await bot.add_cog(Honeypot(bot))
