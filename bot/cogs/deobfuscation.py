""".deobf, .fetch/.get and the result buttons.

All output of this module is an embed; files are attached to the embed message
and the ``Download``/``Upload`` buttons live on it.
"""

from __future__ import annotations

import io
import logging
from dataclasses import dataclass

import discord
from discord.ext import commands

from .. import checks, embeds
from ..config import MAX_SOURCE_BYTES, Settings
from ..errors import CommandFailed
from ..net import FetchError, SafeFetcher
from ..parsing import extract_code, safe_preview, url_input
from ..responses import defer, edit_original, respond
from ..runner import completeness, output_filename, run_deobfuscator
from ..store import JobStore, random_key
from ..views import DeobfuscatorSelectView, ResultView, UploadProviderView

__all__ = ["Deobfuscation", "FetchEmbed", "fetch_embed_content"]

log = logging.getLogger(__name__)


@dataclass(slots=True)
class FetchEmbed:
    title: str
    description: str
    filename: str
    is_html: bool


def fetch_embed_content(status: int, content_type: str | None, body: bytes) -> FetchEmbed:
    """Describe a fetched URL without ever leaking its contents into chat."""

    media_type = (content_type or "").split(";")[0].strip().lower()
    head = body[:512].decode("utf-8", errors="replace").lstrip().lower()
    is_html = media_type in ("text/html", "application/xhtml+xml") or head.startswith(
        ("<!doctype html", "<html")
    )

    if is_html:
        title = "URL returned HTML"
    elif status == 404:
        title = "URL returned 404 Not Found"
    elif 200 <= status < 300:
        title = "Fetch Complete"
    else:
        title = f"Fetch returned HTTP {status}"

    return FetchEmbed(
        title=title,
        description="The link returned HTML." if is_html else "The fetched response is attached.",
        filename="fetched.html" if is_html else "fetched.txt",
        is_html=is_html,
    )


class Deobfuscation(commands.Cog, name="Deobfuscation"):
    """Deobfuscation pipeline and generic URL fetching."""

    def __init__(self, bot) -> None:
        self.bot = bot
        self.settings: Settings = bot.settings
        self.jobs: JobStore = bot.jobs
        self.fetcher: SafeFetcher = bot.fetcher

    # ------------------------------------------------------------------
    # commands
    # ------------------------------------------------------------------
    @commands.command(name="deobf")
    @checks.command_channel()
    @checks.status_required()
    async def deobf(self, ctx: commands.Context, *, arguments: str = "") -> None:
        """.deobf <code | URL | attachment> — queue an input and pick an engine."""

        try:
            source, source_name = await self._extract_source(ctx.message, arguments.strip())
        except (CommandFailed, FetchError) as error:
            await self._reply(ctx, embeds.error(f"Could not read the input: {error}"))
            return
        except Exception as error:  # noqa: BLE001 - reported to the user
            log.exception("failed to read .deobf input")
            await self._reply(ctx, embeds.error(f"Could not read the input: {error}"))
            return

        key = random_key()
        self.jobs.add_pending(key, ctx.author.id, source, source_name)
        embed = embeds.base(
            "Select from the following deobfuscators.", title="Select a deobfuscator"
        )
        view = DeobfuscatorSelectView(self, key, self.settings.deobfuscators)
        try:
            await ctx.send(embed=embed, view=view)
        except discord.HTTPException as error:
            self.jobs.drop_pending(key)
            log.warning("failed to send the deobfuscator menu: %s", error)

    @commands.command(name="fetch", aliases=["get"])
    @checks.command_channel()
    @checks.status_required()
    async def fetch(self, ctx: commands.Context, *, url: str = "") -> None:
        """.fetch <HTTPS URL> — show an embed with the response attached."""

        url = url.strip()
        if not url:
            await self._reply(
                ctx, embeds.info("Usage: `.fetch <HTTPS URL>` or `.get <HTTPS URL>`.")
            )
            return

        try:
            response = await self.fetcher.request(url)
        except FetchError as error:
            await self._reply(ctx, embeds.error(f"Could not fetch that URL: {error}"))
            return

        content = fetch_embed_content(response.status, response.content_type, response.body)
        if content.is_html:
            await ctx.send(
                embed=embeds.error(content.description, title=content.title)
            )
            return

        key = random_key()
        self.jobs.add_finished(key, ctx.author.id, response.body, content.filename)
        file = discord.File(io.BytesIO(response.body), filename=content.filename)
        try:
            await ctx.send(
                embed=embeds.base(content.description, title=content.title),
                file=file,
                view=ResultView(self, key),
            )
        except discord.HTTPException as error:
            self.jobs.drop_finished(key)
            log.warning("failed to send the fetch result: %s", error)

    # ------------------------------------------------------------------
    # component handlers (called by the views)
    # ------------------------------------------------------------------
    async def handle_deobfuscator_select(
        self, interaction: discord.Interaction, key: str, value: str
    ) -> None:
        try:
            index = int(value)
        except ValueError:
            return
        engines = self.settings.deobfuscators
        if not 0 <= index < len(engines):
            return
        engine = engines[index]

        job = self.jobs.take_pending(key, interaction.user.id)
        if job is None:
            await respond(
                interaction,
                embeds.error("This deobfuscation request is not yours or has expired."),
            )
            return

        try:
            await interaction.response.edit_message(
                embed=embeds.base(
                    f"Running **{engine.name}**.", title="Deobfuscating..."
                ),
                view=None,
            )
        except discord.InteractionResponded:  # pragma: no cover - double click
            pass
        except discord.HTTPException as error:
            log.warning("failed to acknowledge engine selection: %s", error)
            return

        try:
            output = await run_deobfuscator(
                self.settings.root,
                engine,
                job.source,
                job.source_name,
            )
        except Exception as error:  # noqa: BLE001 - engine failures are normal
            log.info("engine %s failed: %s", engine.name, error)
            await edit_original(
                interaction,
                embeds.error(
                    f"The selected deobfuscator failed: {error}",
                    title="Deobfuscation failed",
                ),
                view=None,
            )
            return

        filename = output_filename()
        self.jobs.add_finished(key, job.user_id, output.data, filename)
        partial, percent = completeness(engine, output.stdout)
        embed = self._result_embed(job.source_name, output.data, partial, percent)
        file = discord.File(io.BytesIO(output.data), filename=filename)
        try:
            await edit_original(
                interaction, embed, view=ResultView(self, key), file=file
            )
        except discord.HTTPException as error:
            log.warning("failed to post the deobfuscation result: %s", error)

    async def handle_download(self, interaction: discord.Interaction, key: str) -> None:
        job = self.jobs.get_finished(key, interaction.user.id)
        if job is None:
            await respond(interaction, embeds.error("This result is not yours or has expired."))
            return
        file = discord.File(io.BytesIO(job.output), filename=job.filename)
        await respond(
            interaction,
            embeds.base("Your requested file is attached."),
            file=file,
        )

    async def handle_upload_menu(self, interaction: discord.Interaction, key: str) -> None:
        if self.jobs.get_finished(key, interaction.user.id) is None:
            await respond(interaction, embeds.error("This result is not yours or has expired."))
            return
        flag = f"upload_menu:{key}"
        if not self.jobs.claim(flag):
            await respond(interaction, embeds.info("The upload menu was already opened."))
            return
        delivered = await respond(
            interaction,
            embeds.base(
                "Choose a paste service for this text output.",
                title="Where do you want to upload?",
            ),
            view=UploadProviderView(self, key),
        )
        if not delivered:  # re-arm the flag so the user can try again
            self.jobs.release(flag)

    async def handle_upload(
        self, interaction: discord.Interaction, key: str, provider: str
    ) -> None:
        job = self.jobs.get_finished(key, interaction.user.id)
        if job is None:
            await respond(interaction, embeds.error("This result is not yours or has expired."))
            return

        try:
            content = job.output.decode("utf-8")
        except UnicodeDecodeError:
            content = ""
        if not content.strip():
            await respond(
                interaction,
                embeds.error("The output is not non-empty UTF-8 text, so it cannot be pasted."),
            )
            return

        flag = f"upload:{key}:{provider}"
        if not self.jobs.claim(flag):
            await respond(
                interaction,
                embeds.info(
                    "An upload to this service has already been started for this result."
                ),
            )
            return

        await defer(interaction)
        try:
            from ..uploads import UploadError, upload_pastefy, upload_rubis

            if provider == "rubis":
                url = await upload_rubis(
                    self.bot.upload_session,
                    self.settings.rubis_api_key or "",
                    job.filename,
                    content,
                )
            else:
                url = await upload_pastefy(
                    self.bot.upload_session,
                    self.settings.pastefy_api_key or "",
                    job.filename,
                    content,
                )
        except UploadError as error:
            self.jobs.release(flag)
            await edit_original(interaction, embeds.error(f"Upload failed: {error}"))
            return
        except Exception as error:  # noqa: BLE001
            self.jobs.release(flag)
            await edit_original(interaction, embeds.error(f"Upload failed: {error}"))
            return

        await edit_original(
            interaction, embeds.success(f"Upload complete: {url}", title="Uploaded")
        )

    # ------------------------------------------------------------------
    # helpers
    # ------------------------------------------------------------------
    def _result_embed(
        self, source_name: str, data: bytes, partial: bool, percent: float | None
    ) -> discord.Embed:
        status = "Partially Deobfuscated" if partial else "Deobfuscation Complete"
        completion = "was partially deobfuscated" if partial else "has been successfully deobfuscated"
        description = (
            f"**{discord.utils.escape_markdown(source_name)}** {completion}.\n\n"
            f"Preview: first 5 lines:\n```lua\n{safe_preview(data)}\n```"
        )
        if percent is not None:
            description += f"\nCompleteness: {percent:.1f}%"
        return embeds.base(
            description,
            title=status,
            colour=embeds.COLOUR_WARNING if partial else embeds.COLOUR_SUCCESS,
        )

    async def _reply(self, ctx: commands.Context, embed: discord.Embed) -> None:
        try:
            await ctx.reply(embed=embed, mention_author=False)
        except discord.HTTPException as error:  # pragma: no cover - permissions
            log.warning("failed to reply: %s", error)

    async def _extract_source(
        self, message: discord.Message, arguments: str
    ) -> tuple[bytes, str]:
        """Find an input in attachments, arguments, replies or forwards."""

        if message.attachments:
            return await self._attachment_source(message.attachments[0])

        text = await self._text_source(arguments)
        if text is not None:
            return text

        replied = await self._referenced_message(message)
        snapshots = list(getattr(message, "message_snapshots", []) or [])

        # Attachments first: reply, its snapshots, then this message's snapshots.
        for snapshot in (replied.message_snapshots if replied else []):
            if snapshot.attachments:
                return await self._attachment_source(snapshot.attachments[0])
        for snapshot in snapshots:
            if snapshot.attachments:
                return await self._attachment_source(snapshot.attachments[0])

        if replied is not None:
            inline = await self._text_source(replied.content)
            if inline is not None:
                return inline
            for snapshot in replied.message_snapshots:
                inline = await self._text_source(snapshot.content)
                if inline is not None:
                    return inline
        for snapshot in snapshots:
            inline = await self._text_source(snapshot.content)
            if inline is not None:
                return inline

        raise CommandFailed(
            "attach a file, include a code block, provide code, pass an HTTPS URL, "
            "or reply to a message with code or a file"
        )

    async def _referenced_message(self, message: discord.Message) -> discord.Message | None:
        if message.referenced_message is not None:
            return message.referenced_message
        reference = message.reference
        if reference is None or reference.message_id is None:
            return None
        channel = message.channel
        if reference.channel_id and reference.channel_id != getattr(channel, "id", None):
            channel = self.bot.get_channel(reference.channel_id) or channel
        try:
            return await channel.fetch_message(reference.message_id)
        except discord.HTTPException as error:
            log.info("could not load the replied-to message: %s", error)
            raise CommandFailed("could not load the replied-to message") from None

    async def _attachment_source(self, attachment: discord.Attachment) -> tuple[bytes, str]:
        if attachment.size > MAX_SOURCE_BYTES:
            raise CommandFailed("attachments are limited to 10 MiB")
        data = await self.fetcher.fetch(attachment.url)
        if not data:
            raise CommandFailed("the attached file is empty")
        return data, attachment.filename

    async def _text_source(self, value: str) -> tuple[bytes, str] | None:
        code = extract_code(value)
        if not code:
            return None
        url = url_input(code)
        if url is not None:
            data = await self.fetcher.fetch(url)
            if not data:
                raise CommandFailed("the URL returned an empty file")
            return data, "url"
        encoded = code.encode("utf-8")
        if len(encoded) > MAX_SOURCE_BYTES:
            raise CommandFailed("text input is limited to 10 MiB")
        return encoded, "message.txt"


async def setup(bot) -> None:
    await bot.add_cog(Deobfuscation(bot))
