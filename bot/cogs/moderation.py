"""Moderation commands, automatic roles, welcome/goodbye and giveaways.

Scheduling is event driven: each temporary action and each giveaway gets its own
sleeping task that wakes exactly when it is due.  The Rust bot polled every 15
seconds, so expiries could be late by up to 15s and the loop ran forever.
"""

from __future__ import annotations

import asyncio
import contextlib
import datetime
import logging
import random
import time
from collections.abc import Iterable

import discord
from discord.ext import commands

from .. import checks, embeds
from ..errors import CommandFailed, UsageError
from ..parsing import (
    ParseError,
    ordinal,
    parse_duration,
    parse_quoted_fields,
    parse_user_id,
    reason_or_default,
)
from ..responses import respond
from ..state import Giveaway, TemporaryAction, Warning
from ..views import GiveawayView

__all__ = ["Moderation"]

log = logging.getLogger(__name__)

MODERATION_COMMANDS = (
    "mute",
    "unmute",
    "kick",
    "ban",
    "unban",
    "warn",
    "warns",
    "remove-warn",
    "timeout",
    "purge",
    "setup",
    "mod",
    "unmod",
    "roleapply",
    "giveaway",
)

RETRY_DELAY = 60.0
ROLE_CONCURRENCY = 5


def _parse(function, value: str):
    """Run a parser and convert its error into a user-facing failure."""

    try:
        return function(value)
    except ParseError as error:
        raise CommandFailed(str(error)) from None


class Moderation(commands.Cog, name="Moderation"):
    """Everything under ``.mute`` … ``.giveaway``."""

    def __init__(self, bot) -> None:
        self.bot = bot
        self.settings = bot.settings
        self._action_tasks: dict[tuple[int, int, str], asyncio.Task] = {}
        self._giveaway_tasks: dict[int, asyncio.Task] = {}

    # ------------------------------------------------------------------
    # lifecycle
    # ------------------------------------------------------------------
    async def cog_load(self) -> None:
        await self._restore_schedules()

    async def cog_unload(self) -> None:
        for task in (*self._action_tasks.values(), *self._giveaway_tasks.values()):
            task.cancel()
        self._action_tasks.clear()
        self._giveaway_tasks.clear()

    async def _restore_schedules(self) -> None:
        store = self.bot.moderation
        async with store.lock:
            actions = list(store.data.temporary_actions)
            giveaways = list(store.data.giveaways)
        for action in actions:
            self._schedule_action(action)
        for giveaway in giveaways:
            self._schedule_giveaway(giveaway.message_id)
        if actions or giveaways:
            log.info(
                "restored %s temporary action(s) and %s giveaway(s)",
                len(actions),
                len(giveaways),
            )

    # ------------------------------------------------------------------
    # listeners
    # ------------------------------------------------------------------
    @commands.Cog.listener()
    async def on_member_join(self, member: discord.Member) -> None:
        await asyncio.gather(
            self._auto_role(member),
            self._welcome(member),
            return_exceptions=True,
        )

    @commands.Cog.listener()
    async def on_member_remove(self, member: discord.Member) -> None:
        await self._goodbye(member)

    # ------------------------------------------------------------------
    # commands — member state
    # ------------------------------------------------------------------
    @commands.command(name="mute")
    @checks.moderator_only()
    async def mute(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.mute <user> <duration> [reason]"""

        parts = arguments.split()
        if len(parts) < 2:
            raise UsageError("usage: .mute <user> <duration> [reason]")
        guild = self._require_guild(ctx)
        user_id = _parse(parse_user_id, parts[0])
        expires_in = _parse(parse_duration, parts[1])
        reason = reason_or_default(parts[2:])
        member = await self._member(guild, user_id)
        await member.add_roles(discord.Object(id=self.settings.mute_role_id), reason=reason)
        if expires_in is not None:
            await self._store_action(guild.id, user_id, "mute", expires_in)
        await self._log(ctx.author.id, ".mute", user_id, reason)
        await self._reply(ctx, embeds.success(f"Muted <@{user_id}>."))

    @commands.command(name="unmute")
    @checks.moderator_only()
    async def unmute(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.unmute <user> [reason]"""

        parts = arguments.split()
        if not parts:
            raise UsageError("usage: .unmute <user> [reason]")
        guild = self._require_guild(ctx)
        user_id = _parse(parse_user_id, parts[0])
        reason = reason_or_default(parts[1:])
        member = await self._member(guild, user_id)
        await member.remove_roles(discord.Object(id=self.settings.mute_role_id), reason=reason)
        await self._clear_action(guild.id, user_id, "mute")
        await self._log(ctx.author.id, ".unmute", user_id, reason)
        await self._reply(ctx, embeds.success(f"Unmuted <@{user_id}>."))

    @commands.command(name="kick")
    @checks.moderator_only()
    async def kick(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.kick <user> [reason]"""

        parts = arguments.split()
        if not parts:
            raise UsageError("usage: .kick <user> [reason]")
        guild = self._require_guild(ctx)
        user_id = _parse(parse_user_id, parts[0])
        reason = reason_or_default(parts[1:])
        await guild.kick(discord.Object(id=user_id), reason=reason)
        await self._log(ctx.author.id, ".kick", user_id, reason)
        await self._reply(ctx, embeds.success(f"Kicked <@{user_id}>."))

    @commands.command(name="ban")
    @checks.moderator_only()
    async def ban(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.ban <user> <duration> [reason]"""

        parts = arguments.split()
        if len(parts) < 2:
            raise UsageError("usage: .ban <user> <duration> [reason]")
        guild = self._require_guild(ctx)
        user_id = _parse(parse_user_id, parts[0])
        expires_in = _parse(parse_duration, parts[1])
        reason = reason_or_default(parts[2:])
        await guild.ban(discord.Object(id=user_id), reason=reason)
        if expires_in is not None:
            await self._store_action(guild.id, user_id, "ban", expires_in)
        await self._log(ctx.author.id, ".ban", user_id, reason)
        await self._reply(ctx, embeds.success(f"Banned <@{user_id}>."))

    @commands.command(name="unban")
    @checks.moderator_only()
    async def unban(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.unban <user ID> [reason]"""

        parts = arguments.split()
        if not parts:
            raise UsageError("usage: .unban <user ID> [reason]")
        guild = self._require_guild(ctx)
        user_id = _parse(parse_user_id, parts[0])
        reason = reason_or_default(parts[1:])
        await guild.unban(discord.Object(id=user_id), reason=reason)
        await self._clear_action(guild.id, user_id, "ban")
        await self._log(ctx.author.id, ".unban", user_id, reason)
        await self._reply(ctx, embeds.success(f"Unbanned <@{user_id}>."))

    @commands.command(name="timeout")
    @checks.moderator_only()
    async def timeout(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.timeout <user> <duration> [reason]"""

        parts = arguments.split()
        if len(parts) < 2:
            raise UsageError("usage: .timeout <user> <duration> [reason]")
        guild = self._require_guild(ctx)
        user_id = _parse(parse_user_id, parts[0])
        seconds = _parse(parse_duration, parts[1])
        if seconds is None:
            raise CommandFailed("timeouts must have a finite duration")
        if seconds > 28 * 24 * 60 * 60:
            raise CommandFailed("Discord timeouts are limited to 28 days")
        reason = reason_or_default(parts[2:])
        member = await self._member(guild, user_id)
        until = discord.utils.utcnow() + datetime.timedelta(seconds=seconds)
        await member.timeout(until, reason=reason)
        await self._store_action(guild.id, user_id, "timeout", seconds)
        await self._log(ctx.author.id, ".timeout", user_id, reason)
        await self._reply(ctx, embeds.success(f"Timed out <@{user_id}>."))

    # ------------------------------------------------------------------
    # commands — warnings
    # ------------------------------------------------------------------
    @commands.command(name="warn")
    @checks.moderator_only()
    async def warn(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.warn <user> [reason]"""

        parts = arguments.split()
        if not parts:
            raise UsageError("usage: .warn <user> [reason]")
        user_id = _parse(parse_user_id, parts[0])
        reason = reason_or_default(parts[1:])
        store = self.bot.moderation
        async with store.lock:
            warnings = store.data.warns.setdefault(str(user_id), [])
            warnings.append(
                Warning(
                    moderator_id=ctx.author.id,
                    reason=reason,
                    created_at=int(time.time()),
                )
            )
            count = len(warnings)
            await store.save()
        await self._log(ctx.author.id, ".warn", user_id, reason)
        await self._reply(
            ctx,
            embeds.success(f"Warned <@{user_id}>. They now have {count} warning(s)."),
        )

    @commands.command(name="warns")
    @checks.moderator_only()
    async def warns(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.warns <user>"""

        parts = arguments.split()
        if not parts:
            raise UsageError("usage: .warns <user>")
        user_id = _parse(parse_user_id, parts[0])
        store = self.bot.moderation
        async with store.lock:
            warnings = list(store.data.warns.get(str(user_id), []))

        if warnings:
            truncated = max(len(warnings) - 20, 0)
            entries = "\n\n".join(
                f"**{index}** — <@{warning.moderator_id}> — "
                f"<t:{warning.created_at}:f>\n{warning.reason}"
                for index, warning in enumerate(warnings[truncated:], start=truncated + 1)
            )
            description = entries
            if truncated:
                description = (
                    f"Showing the latest 20 of {len(warnings)} warnings.\n\n{entries}"
                )
        else:
            description = "No warnings are recorded."

        embed = embeds.base(description, title=f"Warnings for {user_id}")
        await ctx.send(embed=embed)
        await self._log(ctx.author.id, ".warns", user_id, "Viewed warning history")

    @commands.command(name="remove-warn")
    @checks.moderator_only()
    async def remove_warn(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.remove-warn <user>"""

        parts = arguments.split()
        if not parts:
            raise UsageError("usage: .remove-warn <user>")
        user_id = _parse(parse_user_id, parts[0])
        store = self.bot.moderation
        async with store.lock:
            warnings = store.data.warns.get(str(user_id))
            removed = bool(warnings)
            if removed:
                warnings.pop()
            if removed:
                await store.save()
        if not removed:
            await self._reply(ctx, embeds.warning("That user has no warnings to remove."))
            return
        await self._log(
            ctx.author.id, ".remove-warn", user_id, "Removed the most recent warning"
        )
        await self._reply(
            ctx, embeds.success(f"Removed the latest warning for <@{user_id}>.")
        )

    # ------------------------------------------------------------------
    # commands — channel hygiene
    # ------------------------------------------------------------------
    @commands.command(name="purge")
    @checks.moderator_only()
    async def purge(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.purge <1-100>"""

        parts = arguments.split()
        if not parts:
            raise UsageError("usage: .purge <amount>")
        try:
            count = int(parts[0])
        except ValueError:
            raise CommandFailed("amount must be a number") from None
        if not 1 <= count <= 100:
            raise CommandFailed("purge amount must be from 1 to 100")
        if not hasattr(ctx.channel, "purge"):
            raise CommandFailed("this channel cannot be purged")

        deleted = await ctx.channel.purge(limit=count)
        await self._log(
            ctx.author.id,
            ".purge",
            ctx.author.id,
            f"Deleted {len(deleted)} message(s) in <#{ctx.channel.id}>",
        )
        confirmation = await ctx.send(
            embed=embeds.success(f"Deleted {len(deleted)} messages.")
        )
        self.bot.spawn(self._delete_later(confirmation))

    @commands.command(name="setup")
    @checks.moderator_only()
    async def setup(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.setup — deny Send Messages for the mute role everywhere."""

        guild = self._require_guild(ctx)
        mute_role = guild.get_role(self.settings.mute_role_id) or discord.Object(
            id=self.settings.mute_role_id
        )
        semaphore = asyncio.Semaphore(ROLE_CONCURRENCY)
        updated = 0
        failed = 0

        async def apply(channel: discord.abc.GuildChannel) -> None:
            nonlocal updated, failed
            async with semaphore:
                if not hasattr(channel, "set_permissions"):
                    return
                try:
                    overwrite = channel.overwrites_for(mute_role)
                    overwrite.send_messages = False
                    await channel.set_permissions(
                        mute_role, overwrite=overwrite, reason=".setup: mute role"
                    )
                except discord.HTTPException as error:
                    failed += 1
                    log.warning("failed to update %s: %s", channel.id, error)
                else:
                    updated += 1

        await asyncio.gather(*(apply(channel) for channel in guild.channels))
        details = f"Denied Send Messages for the mute role in {updated} channels"
        if failed:
            details += f" ({failed} failed)"
        await self._log(ctx.author.id, ".setup", self.settings.mute_role_id, details)
        await self._reply(
            ctx,
            embeds.success(
                f"Send Messages disabled for <@&{self.settings.mute_role_id}> "
                f"in {updated} channels."
            ),
        )

    # ------------------------------------------------------------------
    # commands — owner only
    # ------------------------------------------------------------------
    @commands.command(name="mod")
    @checks.owner_only()
    async def mod(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.mod <user>"""

        parts = arguments.split()
        if not parts:
            raise UsageError("usage: .mod <user>")
        guild = self._require_guild(ctx)
        user_id = _parse(parse_user_id, parts[0])
        member = await self._member(guild, user_id)
        roles = [discord.Object(id=role_id) for role_id in self.settings.moderator_role_ids]
        if roles:
            await member.add_roles(*roles, reason="Added by .mod")
        store = self.bot.moderation
        async with store.lock:
            if user_id not in store.data.moderators:
                store.data.moderators.append(user_id)
            await store.save()
        await self._log(ctx.author.id, ".mod", user_id, "Moderator roles granted")
        await self._reply(
            ctx, embeds.success(f"Added <@{user_id}> to the moderator list.")
        )

    @commands.command(name="unmod")
    @checks.owner_only()
    async def unmod(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.unmod <user>"""

        parts = arguments.split()
        if not parts:
            raise UsageError("usage: .unmod <user>")
        guild = self._require_guild(ctx)
        user_id = _parse(parse_user_id, parts[0])
        member = await self._member(guild, user_id)
        roles = [discord.Object(id=role_id) for role_id in self.settings.moderator_role_ids]
        if roles:
            await member.remove_roles(*roles, reason="Removed by .unmod")
        store = self.bot.moderation
        async with store.lock:
            store.data.moderators = [
                stored for stored in store.data.moderators if stored != user_id
            ]
            await store.save()
        await self._log(ctx.author.id, ".unmod", user_id, "Moderator roles removed")
        await self._reply(
            ctx, embeds.success(f"Removed <@{user_id}> from the moderator list.")
        )

    @commands.command(name="roleapply")
    @checks.owner_only()
    async def roleapply(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.roleapply — grant the member role to everyone who lacks it."""

        if arguments.strip():
            raise UsageError("usage: .roleapply")
        if ctx.channel is not None and ctx.channel.id != self.settings.command_channel_id:
            raise UsageError(
                f"Use `.roleapply` in <#{self.settings.command_channel_id}>."
            )
        guild = self._require_guild(ctx)
        role = discord.Object(id=self.settings.member_role_id)

        status = await ctx.send(
            embed=embeds.info(
                "Applying the member role to current members. This may take a while."
            )
        )

        added = already = skipped = failed = 0
        failed_members: list[int] = []
        fetch_error: str | None = None
        semaphore = asyncio.Semaphore(ROLE_CONCURRENCY)

        async def apply(member: discord.Member) -> None:
            nonlocal added, already, skipped, failed
            if member.bot:
                skipped += 1
                return
            if any(member_role.id == self.settings.member_role_id for member_role in member.roles):
                already += 1
                return
            async with semaphore:
                try:
                    await member.add_roles(role, reason=".roleapply")
                except discord.HTTPException as error:
                    failed += 1
                    log.warning("failed to apply the member role to %s: %s", member.id, error)
                    if len(failed_members) < 5:
                        failed_members.append(member.id)
                else:
                    added += 1

        try:
            batch: list[discord.Member] = []
            async for member in guild.fetch_members(limit=None):
                batch.append(member)
                if len(batch) >= 200:
                    await asyncio.gather(*(apply(member) for member in batch))
                    batch.clear()
            if batch:
                await asyncio.gather(*(apply(member) for member in batch))
        except discord.HTTPException as error:
            fetch_error = str(error)
            log.warning(".roleapply could not fetch members: %s", error)

        summary = (
            f"Added <@&{self.settings.member_role_id}> to {added} members. "
            f"Already assigned: {already}; bots skipped: {skipped}; failed: {failed}."
        )
        if failed_members:
            summary += "\nFailed members (first 5): " + ", ".join(
                f"<@{user_id}>" for user_id in failed_members
            )
        if fetch_error:
            summary += (
                f"\nStopped early because the remaining members could not be fetched: "
                f"{fetch_error}"
            )

        await self._log(ctx.author.id, ".roleapply", guild.id, summary, role_apply=True)
        try:
            await status.edit(embed=embeds.info(summary, title="Role application"))
        except discord.HTTPException as error:
            log.warning("failed to update .roleapply status: %s", error)

    # ------------------------------------------------------------------
    # commands — giveaways
    # ------------------------------------------------------------------
    @commands.command(name="giveaway")
    @checks.moderator_only()
    async def giveaway(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.giveaway "name" "reward" <winners> <hours>"""

        args = arguments.strip()
        fields = (
            [field.strip() for field in args.split("|")]
            if "|" in args
            else _parse(parse_quoted_fields, args)
        )
        if len(fields) != 4:
            raise UsageError(
                'usage: .giveaway "<name>" "<reward>" <winner count> <hours> '
                "(or separate fields with |)"
            )
        name, reward = fields[0], fields[1]
        if not name or not reward:
            raise CommandFailed("giveaway name and reward cannot be empty")
        try:
            winner_count = int(fields[2])
            hours = int(fields[3])
        except ValueError:
            raise CommandFailed("winner count and duration must be numbers") from None
        if not 1 <= winner_count <= 100:
            raise CommandFailed("winner count must be from 1 to 100")
        if not 1 <= hours <= 24 * 365:
            raise CommandFailed("giveaway duration must be from 1 hour to 1 year")

        guild = self._require_guild(ctx)
        ends_at = int(time.time()) + hours * 3600
        giveaway = Giveaway(
            guild_id=guild.id,
            channel_id=ctx.channel.id,
            message_id=0,
            name=name,
            reward=reward,
            winners=winner_count,
            ends_at=ends_at,
        )
        message = await ctx.send(
            embed=self._giveaway_embed(giveaway), view=GiveawayView(self, 0)
        )
        giveaway.message_id = message.id

        store = self.bot.moderation
        async with store.lock:
            store.data.giveaways.append(giveaway)
            await store.save()

        self._schedule_giveaway(message.id)
        await self._log(
            ctx.author.id,
            ".giveaway",
            ctx.author.id,
            f"Created giveaway **{name}** for **{reward}**, ending <t:{ends_at}:R>",
        )

    async def enter_giveaway(self, interaction: discord.Interaction) -> None:
        """Handler for the persistent ``Enter Giveaway`` button."""

        if interaction.user.bot:
            await self._respond(interaction, embeds.error("Bots cannot enter giveaways."))
            return

        store = self.bot.moderation
        message_id = interaction.message.id if interaction.message else 0
        async with store.lock:
            giveaway = next(
                (item for item in store.data.giveaways if item.message_id == message_id),
                None,
            )
            if giveaway is None:
                await self._respond(
                    interaction, embeds.error("This giveaway is no longer active.")
                )
                return
            if giveaway.ends_at <= int(time.time()):
                await self._respond(
                    interaction, embeds.error("This giveaway has already ended.")
                )
                return
            if interaction.user.id in giveaway.entrants:
                await self._respond(
                    interaction, embeds.info("You have already entered this giveaway.")
                )
                return
            giveaway.entrants.append(interaction.user.id)
            entries = len(giveaway.entrants)
            embed = self._giveaway_embed(giveaway)
            await store.save()

        try:
            if interaction.message is not None:
                await interaction.message.edit(
                    embed=embed, view=GiveawayView(self, entries)
                )
        except discord.HTTPException as error:
            log.warning("failed to refresh giveaway message: %s", error)
        await self._respond(interaction, embeds.success("You have entered the giveaway!"))

    # ------------------------------------------------------------------
    # giveaway scheduling
    # ------------------------------------------------------------------
    def _schedule_giveaway(self, message_id: int) -> None:
        existing = self._giveaway_tasks.pop(message_id, None)
        if existing is not None:
            existing.cancel()
        task = asyncio.create_task(
            self._giveaway_worker(message_id), name=f"giveaway-{message_id}"
        )
        self._giveaway_tasks[message_id] = task

    async def _giveaway_worker(self, message_id: int) -> None:
        while True:
            store = self.bot.moderation
            async with store.lock:
                giveaway = next(
                    (item for item in store.data.giveaways if item.message_id == message_id),
                    None,
                )
            if giveaway is None:
                self._giveaway_tasks.pop(message_id, None)
                return
            delay = giveaway.ends_at - time.time()
            if delay > 0:
                await asyncio.sleep(delay)
            if await self._try_finish_giveaway(message_id):
                self._giveaway_tasks.pop(message_id, None)
                return
            await asyncio.sleep(RETRY_DELAY)

    async def _try_finish_giveaway(self, message_id: int) -> bool:
        """Draw winners and announce them; ``False`` means retry later."""

        store = self.bot.moderation
        async with store.lock:
            giveaway = next(
                (item for item in store.data.giveaways if item.message_id == message_id),
                None,
            )
        if giveaway is None:
            return True

        if giveaway.selected_winners is None:
            eligible, transient = await self._eligible_entrants(
                giveaway.guild_id, giveaway.entrants
            )
            if transient:
                log.info("giveaway %s: retrying entrant verification later", message_id)
                return False
            winners = random.sample(eligible, k=min(giveaway.winners, len(eligible)))
            async with store.lock:
                giveaway.selected_winners = winners
                for stored in store.data.giveaways:
                    if stored.message_id == message_id:
                        stored.selected_winners = winners
                await store.save()

        if not giveaway.announcement_sent:
            winners = giveaway.selected_winners or []
            if winners:
                result_text = "Winner(s): " + ", ".join(f"<@{user_id}>" for user_id in winners)
            else:
                result_text = "No valid entries; there are no winners."
            channel = self.bot.get_channel(giveaway.channel_id)
            if channel is None:
                log.warning("giveaway channel %s is gone", giveaway.channel_id)
            else:
                embed = embeds.base(
                    f"Giveaway **{giveaway.name}** has ended!\n"
                    f"**Reward:** {giveaway.reward}\n{result_text}",
                    title="Giveaway ended",
                    colour=embeds.COLOUR_ACCENT,
                )
                try:
                    await channel.send(
                        embed=embed,
                        allowed_mentions=discord.AllowedMentions(
                            users=[discord.Object(id=user_id) for user_id in winners],
                            roles=False,
                            everyone=False,
                        ),
                    )
                except discord.HTTPException as error:
                    log.warning("failed to announce giveaway winners: %s", error)
                    return False
            async with store.lock:
                for stored in store.data.giveaways:
                    if stored.message_id == message_id:
                        stored.announcement_sent = True
                await store.save()

        channel = self.bot.get_channel(giveaway.channel_id)
        if channel is not None:
            try:
                message = channel.get_partial_message(message_id)
                await message.edit(view=None)
            except discord.HTTPException as error:
                log.warning("failed to disable the ended giveaway button: %s", error)

        async with store.lock:
            store.data.giveaways = [
                stored
                for stored in store.data.giveaways
                if stored.message_id != message_id
            ]
            await store.save()
        return True

    async def _eligible_entrants(
        self, guild_id: int, entrants: Iterable[int]
    ) -> tuple[list[int], bool]:
        """Check entrants concurrently instead of one request at a time."""

        guild = self.bot.get_guild(guild_id)
        if guild is None:
            return [], False
        eligible: list[int] = []
        transient = False
        semaphore = asyncio.Semaphore(ROLE_CONCURRENCY)

        async def check(user_id: int) -> None:
            nonlocal transient
            async with semaphore:
                try:
                    member = await guild.fetch_member(user_id)
                except discord.NotFound:
                    return
                except discord.HTTPException as error:
                    log.warning("could not verify giveaway entrant %s: %s", user_id, error)
                    transient = True
                    return
                if not member.bot:
                    eligible.append(user_id)

        await asyncio.gather(*(check(user_id) for user_id in entrants))
        return eligible, transient

    # ------------------------------------------------------------------
    # temporary actions
    # ------------------------------------------------------------------
    async def _store_action(self, guild_id: int, user_id: int, kind: str, seconds: int) -> None:
        action = TemporaryAction(
            guild_id=guild_id,
            user_id=user_id,
            kind=kind,
            expires_at=int(time.time()) + seconds,
        )
        store = self.bot.moderation
        async with store.lock:
            store.data.temporary_actions = [
                stored
                for stored in store.data.temporary_actions
                if not (
                    stored.guild_id == guild_id
                    and stored.user_id == user_id
                    and stored.kind == kind
                )
            ]
            store.data.temporary_actions.append(action)
            await store.save()
        self._schedule_action(action)

    def _schedule_action(self, action: TemporaryAction) -> None:
        key = (action.guild_id, action.user_id, action.kind)
        existing = self._action_tasks.pop(key, None)
        if existing is not None:
            existing.cancel()
        self._action_tasks[key] = asyncio.create_task(
            self._action_worker(action), name=f"expire-{action.kind}-{action.user_id}"
        )

    async def _action_worker(self, action: TemporaryAction) -> None:
        key = (action.guild_id, action.user_id, action.kind)
        while True:
            delay = action.expires_at - time.time()
            if delay > 0:
                await asyncio.sleep(delay)
            try:
                done = await self._expire(action)
            except discord.NotFound:
                done = True
            except discord.HTTPException as error:
                log.warning(
                    "failed expiring %s for %s, retrying: %s",
                    action.kind,
                    action.user_id,
                    error,
                )
                await asyncio.sleep(RETRY_DELAY)
                continue
            if done:
                await self._forget_action(action)
                self._action_tasks.pop(key, None)
                return
            await asyncio.sleep(RETRY_DELAY)

    async def _expire(self, action: TemporaryAction) -> bool:
        guild = self.bot.get_guild(action.guild_id)
        if guild is None:
            return True
        user_id = action.user_id
        if action.kind == "mute":
            member = await guild.fetch_member(user_id)
            await member.remove_roles(
                discord.Object(id=self.settings.mute_role_id), reason="Mute expired"
            )
        elif action.kind == "ban":
            try:
                await guild.unban(discord.Object(id=user_id), reason="Ban expired")
            except discord.NotFound:
                return True
        elif action.kind == "timeout":
            member = await guild.fetch_member(user_id)
            await member.timeout(None, reason="Timeout expired")
        else:
            return True
        await self._log(0, "automatic expiry", user_id, f"Expired {action.kind} action")
        return True

    async def _forget_action(self, action: TemporaryAction) -> None:
        store = self.bot.moderation
        async with store.lock:
            store.data.temporary_actions = [
                stored
                for stored in store.data.temporary_actions
                if not (
                    stored.guild_id == action.guild_id
                    and stored.user_id == action.user_id
                    and stored.kind == action.kind
                )
            ]
            await store.save()

    async def _clear_action(self, guild_id: int, user_id: int, kind: str) -> None:
        store = self.bot.moderation
        async with store.lock:
            store.data.temporary_actions = [
                stored
                for stored in store.data.temporary_actions
                if not (
                    stored.guild_id == guild_id
                    and stored.user_id == user_id
                    and stored.kind == kind
                )
            ]
            await store.save()
        task = self._action_tasks.pop((guild_id, user_id, kind), None)
        if task is not None:
            task.cancel()

    # ------------------------------------------------------------------
    # welcome / goodbye / auto role
    # ------------------------------------------------------------------
    async def _auto_role(self, member: discord.Member) -> None:
        if member.bot:
            return
        if any(role.id == self.settings.member_role_id for role in member.roles):
            return
        try:
            await member.add_roles(
                discord.Object(id=self.settings.member_role_id), reason="Automatic member role"
            )
        except discord.HTTPException as error:
            log.warning("failed to assign the member role to %s: %s", member.id, error)
            await self._log(
                0,
                "automatic role assignment",
                member.id,
                f"Could not assign role <@&{self.settings.member_role_id}>: {error}",
            )

    async def _welcome(self, member: discord.Member) -> None:
        channel_id = self.settings.welcome_channel_id
        if channel_id is None:
            return
        channel = self.bot.get_channel(channel_id)
        if channel is None:
            return
        count = member.guild.member_count or 1
        embed = embeds.base(
            f"We hope you have a great time here.\n\nYou are our {ordinal(count)} member!",
            title=f"Welcome {member.name}",
            colour=embeds.COLOUR_SUCCESS,
        )
        embed.set_thumbnail(url=member.display_avatar.url)
        try:
            await channel.send(embed=embed)
        except discord.HTTPException as error:
            log.warning("failed to send welcome message: %s", error)

    async def _goodbye(self, member: discord.Member) -> None:
        channel_id = self.settings.goodbye_channel_id
        if channel_id is None:
            return
        channel = self.bot.get_channel(channel_id)
        if channel is None:
            return
        count = max((member.guild.member_count or 1) - 1, 0)
        embed = embeds.base(
            f"We hope to see you again.\n\nWe are now at {count} members.",
            title=f"Goodbye {member.name}",
            colour=embeds.COLOUR_WARNING,
        )
        embed.set_thumbnail(url=member.display_avatar.url)
        try:
            await channel.send(embed=embed)
        except discord.HTTPException as error:
            log.warning("failed to send goodbye message: %s", error)

    # ------------------------------------------------------------------
    # helpers
    # ------------------------------------------------------------------
    def _giveaway_embed(self, giveaway: Giveaway) -> discord.Embed:
        return embeds.base(
            f"**Reward:** {giveaway.reward}\n"
            f"**Winners:** {giveaway.winners}\n"
            f"**Entries:** {len(giveaway.entrants)}\n"
            f"**Ends:** <t:{giveaway.ends_at}:R>",
            title=f"🎉 Giveaway: {giveaway.name}",
            colour=embeds.COLOUR_ACCENT,
        )

    @staticmethod
    def _require_guild(ctx: commands.Context) -> discord.Guild:
        if ctx.guild is None:
            raise CommandFailed("use this command in a server")
        return ctx.guild

    async def _member(self, guild: discord.Guild, user_id: int) -> discord.Member:
        try:
            return guild.get_member(user_id) or await guild.fetch_member(user_id)
        except discord.NotFound:
            raise CommandFailed("that user is not in this server") from None
        except discord.HTTPException as error:
            raise CommandFailed(f"could not load that member: {error}") from None

    async def _reply(self, ctx: commands.Context, embed: discord.Embed) -> None:
        try:
            await ctx.reply(embed=embed, mention_author=False)
        except discord.HTTPException as error:
            log.warning("failed to reply to a moderation command: %s", error)

    async def _respond(self, interaction: discord.Interaction, embed: discord.Embed) -> None:
        await respond(interaction, embed)

    async def _log(
        self,
        moderator_id: int,
        action: str,
        user_id: int,
        details: str,
        *,
        role_apply: bool = False,
    ) -> None:
        channel = self.bot.get_channel(self.settings.mod_log_channel_id)
        if channel is None:
            return
        moderator = "Fischer Deobfuscator" if moderator_id == 0 else f"<@{moderator_id}>"
        if role_apply:
            description = f"Moderator {moderator} did {action} in <#{user_id}>"
        else:
            description = f"Moderator {moderator} did {action} on <@{user_id}>"
        embed = embeds.base(
            description,
            title="Moderation Log",
            colour=embeds.COLOUR_ACCENT,
            timestamp=True,
        )
        embed.add_field(name="Details", value=details[:1024] or "—", inline=False)
        try:
            await channel.send(embed=embed)
        except discord.HTTPException as error:
            log.warning("failed to send moderation log for %s: %s", action, error)

    @staticmethod
    async def _delete_later(message: discord.Message, delay: float = 5.0) -> None:
        await asyncio.sleep(delay)
        with contextlib.suppress(discord.HTTPException):
            await message.delete()


async def setup(bot) -> None:
    await bot.add_cog(Moderation(bot))
