"""The bot client: wiring, lifecycle and global error handling."""

from __future__ import annotations

import asyncio
import logging

import aiohttp
import discord
from discord.ext import commands

from . import embeds
from .config import Settings
from .net import SafeFetcher, check_public_ip
from .state import HoneypotState, JsonStore, ModerationState, TicketState
from .store import JobStore
from .views import GiveawayView, HoneypotPanelView, TicketControlsView, TicketPanelView

__all__ = ["COGS", "FischerBot", "build_intents"]

log = logging.getLogger(__name__)

COGS = (
    "bot.cogs.deobfuscation",
    "bot.cogs.moderation",
    "bot.cogs.tickets",
    "bot.cogs.honeypot",
)


def build_intents() -> discord.Intents:
    """Exactly the intents the bot needs, and nothing more."""

    intents = discord.Intents.none()
    intents.guilds = True
    intents.members = True
    intents.presences = True
    intents.guild_messages = True
    intents.guild_reactions = True
    intents.dm_messages = True
    intents.message_content = True
    return intents


class FischerBot(commands.Bot):
    """Discord client with the bot's shared state attached."""

    def __init__(self, settings: Settings) -> None:
        super().__init__(
            command_prefix=self._prefix_callable(settings),
            intents=build_intents(),
            help_command=None,
            case_insensitive=True,
            allowed_mentions=discord.AllowedMentions(
                everyone=False, roles=True, users=True, replied_user=False
            ),
            # Keep no message cache: less memory, faster start-up.
            max_messages=None,
            chunk_guilds_at_startup=False,
            activity=discord.Activity(
                type=discord.ActivityType.watching, name=".deobf · deobfuscation"
            ),
        )
        self.settings = settings

        #: Users whose custom status contains the required invite link.
        self.eligible_users: set[int] = set()

        self.jobs = JobStore()
        self.fetcher = SafeFetcher()
        self.upload_session = aiohttp.ClientSession(
            timeout=aiohttp.ClientTimeout(total=30), trust_env=False
        )

        state_dir = settings.state_dir
        self.honeypot: JsonStore[HoneypotState] = JsonStore(
            state_dir / "honeypot-state.json", HoneypotState, "honeypot state"
        )
        self.tickets: JsonStore[TicketState] = JsonStore(
            state_dir / "tickets-state.json", TicketState, "ticket state"
        )
        self.moderation: JsonStore[ModerationState] = JsonStore(
            state_dir / "moderation-state.json", ModerationState, "moderation state"
        )

        self._background: set[asyncio.Task] = set()
        self._ip_guard_task: asyncio.Task | None = None
        self._ready_once = False

    def spawn(self, coro) -> asyncio.Task:
        """Run a coroutine in the background for the lifetime of the bot."""

        task = asyncio.create_task(coro)
        self._background.add(task)
        task.add_done_callback(self._background.discard)
        return task

    # -- prefix ---------------------------------------------------------
    @staticmethod
    def _prefix_callable(settings: Settings):
        def get_prefix(bot: commands.Bot, message: discord.Message) -> str:
            return settings.prefix

        return get_prefix

    # -- lifecycle ------------------------------------------------------
    async def setup_hook(self) -> None:
        # Load the persisted documents in parallel; start-up used to read them
        # one after another.
        await asyncio.gather(
            self.honeypot.load(), self.tickets.load(), self.moderation.load()
        )

        for extension in COGS:
            await self.load_extension(extension)

        tickets_cog = self.get_cog("Tickets")
        if tickets_cog is not None:
            # Persistent components: they keep working after a restart.
            self.add_view(TicketPanelView(tickets_cog))
            self.add_view(TicketControlsView(tickets_cog))
        self.add_view(HoneypotPanelView())
        moderation_cog = self.get_cog("Moderation")
        if moderation_cog is not None:
            self.add_view(GiveawayView(moderation_cog))

        self.add_check(self._ignore_honeypot_channel)

        if self.settings.requires_vpn_guard:
            self._ip_guard_task = asyncio.create_task(
                self._guard_public_ip(), name="fischer-ip-guard"
            )
        else:
            log.warning(
                "NORDVPN_PUBLIC_IP_PREFIX is not set; the VPN exit-address guard is disabled"
            )

    async def _ignore_honeypot_channel(self, ctx: commands.Context) -> bool:
        if ctx.channel is not None and ctx.channel.id == self.settings.honeypot_channel_id:
            raise commands.CheckFailure()
        return True

    async def on_ready(self) -> None:
        assert self.user is not None
        log.info("connected as %s (%s)", self.user, self.user.id)
        self._seed_presences()
        if self._ready_once:
            return
        self._ready_once = True
        log.info(
            "custom-status gate active for .deobf, .fetch and .get; %s engine(s) configured",
            len(self.settings.deobfuscators),
        )

        tickets_cog = self.get_cog("Tickets")
        if tickets_cog is not None:
            try:
                await tickets_cog.restore_panel()
            except Exception as error:  # noqa: BLE001 - never kill the gateway
                log.exception("failed to restore the ticket panel: %s", error)

        honeypot_cog = self.get_cog("Honeypot")
        if honeypot_cog is not None:
            try:
                await honeypot_cog.restore_panel()
            except Exception as error:  # noqa: BLE001
                log.exception("failed to restore the honeypot panel: %s", error)

    def _seed_presences(self) -> None:
        """Populate the eligibility cache from the gateway's initial payload."""

        required = self.settings.required_status
        seen = 0
        for guild in self.guilds:
            presences = getattr(guild, "_presences", {})
            for presence in presences.values():
                seen += 1
                if self._has_required_status(presence, required):
                    self.eligible_users.add(presence.user.id)
        log.info("presence gate primed with %s cached presence(s)", seen)

    @staticmethod
    def _has_required_status(presence: discord.Presence, required: str) -> bool:
        return any(
            activity.type is discord.ActivityType.custom
            and isinstance(activity.name, str)
            and required in activity.name
            for activity in presence.activities
        )

    async def on_presence_update(
        self, before: discord.Presence | None, after: discord.Presence
    ) -> None:
        if after.user is None:
            return
        if self._has_required_status(after, self.settings.required_status):
            self.eligible_users.add(after.user.id)
        else:
            self.eligible_users.discard(after.user.id)

    async def _guard_public_ip(self) -> None:
        settings = self.settings
        while not self.is_closed():
            await asyncio.sleep(settings.ip_check_interval)
            try:
                await check_public_ip(
                    settings.ip_check_url,
                    settings.vpn_ip_prefix,
                    timeout=settings.ip_check_timeout,
                )
            except Exception as error:  # noqa: BLE001 - guard failure is fatal by design
                log.critical("NordVPN IP check failed; stopping the bot: %s", error)
                await self.close()
                return

    async def close(self) -> None:
        for task in self._background:
            task.cancel()
        if self._ip_guard_task is not None:
            self._ip_guard_task.cancel()
        await self.fetcher.close()
        if not self.upload_session.closed:
            await self.upload_session.close()
        await super().close()

    # -- error handling -------------------------------------------------
    async def on_command_error(
        self, ctx: commands.Context, error: commands.CommandError
    ) -> None:
        if isinstance(error, commands.CommandNotFound):
            return

        if isinstance(error, commands.CheckFailure):
            message = str(error).strip()
            if message:
                await self._reply_error(ctx, message)
            return

        if isinstance(error, commands.MissingRequiredArgument):
            await self._reply_error(ctx, f"Missing argument: `{error.param.name}`.")
            return

        if isinstance(error, commands.CommandOnCooldown):
            await self._reply_error(
                ctx, f"Try again in {error.retry_after:.1f} seconds."
            )
            return

        if isinstance(error, commands.BadArgument):
            await self._reply_error(ctx, str(error))
            return

        original = getattr(error, "original", error)
        log.exception("command %s failed", ctx.command, exc_info=original)
        await self._reply_error(ctx, f"Command failed: {original}")

    async def _reply_error(self, ctx: commands.Context, message: str) -> None:
        try:
            await ctx.reply(embed=embeds.error(message), mention_author=False)
        except discord.HTTPException as error:  # pragma: no cover - permissions
            log.warning("failed to send error reply: %s", error)
