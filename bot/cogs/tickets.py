"""Ticket panels, private ticket channels and HTML transcripts."""

from __future__ import annotations

import asyncio
import io
import logging

import discord
from discord.ext import commands

from .. import checks, embeds
from ..config import MAX_TRANSCRIPT_MESSAGES
from ..parsing import channel_slug
from ..responses import defer, edit_original, respond
from ..state import TicketRecord
from ..transcripts import TranscriptTooLarge, build_transcript
from ..views import TicketControlsView, TicketPanelView

__all__ = ["Tickets"]

log = logging.getLogger(__name__)

OWNER_TOPIC_PREFIX = "fischer-ticket-owner="

MEMBER_PERMISSIONS = discord.Permissions(
    view_channel=True,
    send_messages=True,
    read_message_history=True,
    attach_files=True,
)


class Tickets(commands.Cog, name="Tickets"):
    """Support tickets with claim/close controls and transcripts."""

    def __init__(self, bot) -> None:
        self.bot = bot
        self.settings = bot.settings
        self._creation = asyncio.Lock()

    # ------------------------------------------------------------------
    # panel
    # ------------------------------------------------------------------
    @commands.command(name="ticket")
    @checks.command_channel()
    async def ticket(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.ticket — post or refresh the ticket panel."""

        try:
            await self.send_panel()
        except Exception as error:  # noqa: BLE001 - reported to the user
            log.warning("failed to send the ticket panel: %s", error)
            await ctx.reply(
                embed=embeds.error(
                    "Could not send the ticket panel. Check the bot's channel permissions."
                ),
                mention_author=False,
            )
            return
        await ctx.reply(embed=embeds.success("Ticket panel refreshed."), mention_author=False)

    def _panel_embed(self) -> discord.Embed:
        return embeds.base(
            "Press the button below to create a ticket.", title="Create a ticket"
        )

    async def send_panel(self) -> None:
        """Edit the existing panel if possible, otherwise post a new one."""

        channel = self.bot.get_channel(self.settings.ticket_panel_channel_id)
        if channel is None:
            channel = await self.bot.fetch_channel(self.settings.ticket_panel_channel_id)
        if not isinstance(channel, discord.abc.Messageable):
            raise RuntimeError("the ticket panel channel is not messageable")

        store = self.bot.tickets
        async with store.lock:
            message_id = store.data.panel_message_id

        if message_id is not None and isinstance(channel, discord.TextChannel):
            try:
                message = channel.get_partial_message(message_id)
                await message.edit(
                    embed=self._panel_embed(), view=TicketPanelView(self)
                )
                return
            except discord.HTTPException as error:
                log.info("could not refresh the existing panel, posting a new one: %s", error)

        panel = await channel.send(
            embed=self._panel_embed(), view=TicketPanelView(self)
        )
        async with store.lock:
            store.data.panel_message_id = panel.id
            await store.save()

    async def restore_panel(self) -> None:
        store = self.bot.tickets
        async with store.lock:
            has_panel = store.data.panel_message_id is not None
        if has_panel:
            await self.send_panel()

    # ------------------------------------------------------------------
    # interactions
    # ------------------------------------------------------------------
    async def create_ticket(self, interaction: discord.Interaction) -> None:
        guild = interaction.guild
        if guild is None:
            await respond(interaction, embeds.error("Tickets can only be created in a server."))
            return

        if not await defer(interaction):
            return

        async with self._creation:
            existing = await self._find_open_ticket(guild, interaction.user.id)
            if existing is not None:
                await edit_original(
                    interaction,
                    embeds.warning(f"You already have an open ticket: <#{existing}>"),
                )
                return

            display_name = getattr(interaction.user, "display_name", interaction.user.name)
            channel = await self._create_channel(guild, interaction.user, display_name)
            if channel is None:
                return

            opening = await self._post_opening_message(channel, interaction.user, guild)
            if opening is None:
                await self._delete_channel(channel)
                await edit_original(
                    interaction,
                    embeds.error(
                        "Could not finish setting up the ticket channel. "
                        "Please try again or contact staff."
                    ),
                )
                return

            saved = await self._record_ticket(channel, interaction.user, opening)
            if not saved:
                await self._delete_channel(channel)
                await edit_original(
                    interaction,
                    embeds.error(
                        "Could not save this ticket. It was not left open; please try again."
                    ),
                )
                return

        await edit_original(
            interaction,
            embeds.success(f"Ticket created: <#{channel.id}>", title="Ticket created"),
        )

    async def _find_open_ticket(self, guild: discord.Guild, user_id: int) -> int | None:
        topic = f"{OWNER_TOPIC_PREFIX}{user_id}"
        channels = guild.channels
        if not channels:
            try:
                channels = await guild.fetch_channels()
            except discord.HTTPException as error:
                log.warning("could not list channels: %s", error)
                return None
        for channel in channels:
            if (
                channel.category_id == self.settings.ticket_category_id
                and getattr(channel, "topic", None) == topic
            ):
                return channel.id
        return None

    async def _create_channel(
        self, guild: discord.Guild, user: discord.abc.User, display_name: str
    ) -> discord.TextChannel | None:
        overwrites = {
            guild.default_role: discord.PermissionOverwrite(view_channel=False),
            user: discord.PermissionOverwrite.from_pair(
                MEMBER_PERMISSIONS, discord.Permissions.none()
            ),
            discord.Object(id=self.settings.staff_role_id): discord.PermissionOverwrite.from_pair(
                MEMBER_PERMISSIONS, discord.Permissions.none()
            ),
        }
        if guild.me is not None:
            overwrites[guild.me] = discord.PermissionOverwrite.from_pair(
                MEMBER_PERMISSIONS | discord.Permissions(manage_messages=True),
                discord.Permissions.none(),
            )

        category = guild.get_channel(self.settings.ticket_category_id)
        try:
            return await guild.create_text_channel(
                f"{channel_slug(display_name)}-ticket",
                category=category if isinstance(category, discord.CategoryChannel) else None,
                overwrites=overwrites,
                topic=f"{OWNER_TOPIC_PREFIX}{user.id}",
                reason=f"Ticket opened by {user}",
            )
        except discord.HTTPException as error:
            log.warning("could not create the ticket channel: %s", error)
            return None

    async def _post_opening_message(
        self, channel: discord.TextChannel, user: discord.abc.User, guild: discord.Guild
    ) -> discord.Message | None:
        role_mention = f"<@&{self.settings.staff_role_id}>"
        user_mention = user.mention
        embed = embeds.base(
            f"{role_mention}, {user_mention} has created a ticket.\n\n"
            f"{user_mention} Please describe what you need below.",
            title="New ticket",
        )
        embed.set_footer(text="Fischer Deobfuscator Tickets • https://discord.gg/RHnxt66aUh")
        try:
            return await channel.send(
                embed=embed,
                view=TicketControlsView(self),
                allowed_mentions=discord.AllowedMentions(
                    roles=[discord.Object(id=self.settings.staff_role_id)],
                    users=[user],
                ),
            )
        except discord.HTTPException as error:
            log.warning("could not post the ticket controls: %s", error)
            return None

    async def _record_ticket(
        self, channel: discord.TextChannel, user: discord.abc.User, opening: discord.Message
    ) -> bool:
        store = self.bot.tickets
        record = TicketRecord(
            channel_id=channel.id,
            channel_name=channel.name,
            opener_id=user.id,
            opening_message_id=opening.id,
        )
        async with store.lock:
            store.data.open_tickets.append(record)
            try:
                await store.save()
            except Exception as error:  # noqa: BLE001 - roll back and report
                log.warning("failed to persist ticket %s: %s", channel.id, error)
                store.data.open_tickets = [
                    ticket
                    for ticket in store.data.open_tickets
                    if ticket.channel_id != channel.id
                ]
                return False
        return True

    async def _delete_channel(self, channel: discord.TextChannel) -> None:
        try:
            await channel.delete(reason="Ticket setup failed")
        except discord.HTTPException as error:
            log.warning("could not delete ticket channel %s: %s", channel.id, error)

    # ------------------------------------------------------------------
    # claim / close
    # ------------------------------------------------------------------
    async def claim_ticket(self, interaction: discord.Interaction) -> None:
        if not self._has_staff_role(interaction):
            await respond(
                interaction, embeds.error("Only ticket staff can claim tickets.")
            )
            return
        try:
            await interaction.response.edit_message(
                view=TicketControlsView(self, claimed=True)
            )
        except discord.HTTPException as error:
            log.warning("failed to acknowledge ticket claim: %s", error)
            return

        channel = interaction.channel
        if isinstance(channel, discord.abc.Messageable):
            try:
                await channel.send(
                    embed=embeds.success(f"Ticket claimed by <@{interaction.user.id}>.")
                )
            except discord.HTTPException as error:
                log.warning("failed to post the ticket claim notice: %s", error)

    async def close_ticket(self, interaction: discord.Interaction) -> None:
        if not await defer(interaction):
            return

        channel = interaction.channel
        if not isinstance(channel, discord.TextChannel):
            await edit_original(
                interaction, embeds.error("This channel is not an open Fischer ticket.")
            )
            return

        owner_id = self._ticket_owner(channel)
        if owner_id is None:
            await edit_original(
                interaction, embeds.error("This channel is not an open Fischer ticket.")
            )
            return
        if interaction.user.id != owner_id and not self._has_staff_role(interaction):
            await edit_original(
                interaction,
                embeds.error("Only the ticket opener or ticket staff can close it."),
            )
            return

        try:
            messages = await self._fetch_messages(channel)
        except (discord.HTTPException, RuntimeError) as error:
            await edit_original(
                interaction,
                embeds.error(
                    f"Could not build the ticket transcript; the channel was not deleted: {error}"
                ),
            )
            return

        try:
            html = build_transcript(
                channel_name=channel.name,
                owner_id=owner_id,
                closed_by=str(interaction.user),
                messages=messages,
            )
        except TranscriptTooLarge as error:
            await edit_original(interaction, embeds.error(str(error)))
            return

        transcript_channel = self.bot.get_channel(self.settings.transcript_channel_id)
        if not isinstance(transcript_channel, discord.abc.Messageable):
            await edit_original(
                interaction,
                embeds.error("Could not find the transcript channel; the ticket was not deleted."),
            )
            return

        filename = f"ticket-{channel.id}-transcript.html"
        embed = embeds.base(
            f"Transcript for **#{channel.name}**\n"
            f"Opened by <@{owner_id}>\n"
            f"Closed by <@{interaction.user.id}>\n"
            f"Messages: {len(messages)}",
            title="Ticket Transcript",
        )
        embed.set_footer(text="Fischer Deobfuscator Tickets • https://discord.gg/RHnxt66aUh")
        try:
            await transcript_channel.send(
                embed=embed,
                file=discord.File(io.BytesIO(html.encode("utf-8")), filename=filename),
            )
        except discord.HTTPException as error:
            await edit_original(
                interaction,
                embeds.error(
                    f"Could not post the transcript; the ticket was not deleted: {error}"
                ),
            )
            return

        try:
            await channel.delete(reason=f"Ticket closed by {interaction.user}")
        except discord.HTTPException as error:
            await edit_original(
                interaction,
                embeds.error(
                    f"Transcript posted, but the ticket channel could not be deleted: {error}"
                ),
            )
            return

        store = self.bot.tickets
        async with store.lock:
            store.data.open_tickets = [
                ticket
                for ticket in store.data.open_tickets
                if ticket.channel_id != channel.id
            ]
            try:
                await store.save()
            except Exception as error:  # noqa: BLE001
                log.warning("failed to remove the deleted ticket from state: %s", error)

        await edit_original(
            interaction,
            embeds.success("Transcript posted. The ticket channel was deleted."),
        )

    async def _fetch_messages(self, channel: discord.TextChannel) -> list[discord.Message]:
        messages: list[discord.Message] = []
        async for message in channel.history(limit=MAX_TRANSCRIPT_MESSAGES + 1, oldest_first=True):
            messages.append(message)
            if len(messages) > MAX_TRANSCRIPT_MESSAGES:
                raise RuntimeError(
                    f"ticket has more than {MAX_TRANSCRIPT_MESSAGES} messages"
                )
        return messages

    # ------------------------------------------------------------------
    # helpers
    # ------------------------------------------------------------------
    def _ticket_owner(self, channel: discord.TextChannel) -> int | None:
        topic = channel.topic or ""
        if not topic.startswith(OWNER_TOPIC_PREFIX):
            return None
        try:
            return int(topic[len(OWNER_TOPIC_PREFIX) :])
        except ValueError:
            return None

    def _has_staff_role(self, interaction: discord.Interaction) -> bool:
        member = interaction.user
        if not isinstance(member, discord.Member):
            return False
        return any(role.id == self.settings.staff_role_id for role in member.roles)


async def setup(bot) -> None:
    await bot.add_cog(Tickets(bot))
