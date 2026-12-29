"""HTML ticket transcripts."""

from __future__ import annotations

from collections.abc import Iterable

import discord

from .config import MAX_TRANSCRIPT_BYTES

__all__ = ["TranscriptTooLarge", "build_transcript", "escape_html"]

_STYLE = """
:root{color-scheme:dark;font-family:Arial,Helvetica,sans-serif;background:#313338;color:#dbdee1}
body{margin:0}.topbar{height:54px;background:#2b2d31;display:flex;align-items:center;padding:0 24px;font-weight:700;box-shadow:0 1px 3px #1e1f22}
main{max-width:980px;margin:32px auto;padding:0 24px}.summary{color:#949ba4;border-bottom:1px solid #3f4147;padding:0 0 18px;margin-bottom:20px}
.message{display:flex;gap:16px;padding:8px 0}.avatar{width:40px;height:40px;border-radius:50%;background:#5865f2;object-fit:cover}
.body{min-width:0;flex:1}header{display:flex;align-items:baseline;gap:10px}header strong{color:#f2f3f5}time{font-size:12px;color:#949ba4}
.content{white-space:pre-wrap;overflow-wrap:anywhere;line-height:1.45;margin-top:4px}.attachments{display:flex;gap:8px;flex-wrap:wrap;margin-top:8px}
.attachment{display:inline-block;background:#2b2d31;border:1px solid #3f4147;border-radius:4px;padding:8px;color:#00a8fc;text-decoration:none}
.embed-title{font-weight:700;margin-top:8px}.embed-description{border-left:4px solid #5865f2;padding:8px;margin-top:4px;background:#2b2d31;white-space:pre-wrap}
@media(max-width:600px){main{padding:0 14px}.message{gap:10px}.avatar{width:32px;height:32px}}
""".strip()

_TEMPLATE = """<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Ticket transcript - #{channel}</title><style>{style}</style></head>
<body><div class="topbar">#{channel}</div><main>
<div class="summary">Ticket opened by user ID {owner_id} &middot; Closed by {closed_by}</div>{rows}
</main></body></html>"""


class TranscriptTooLarge(RuntimeError):
    """Raised when the transcript would exceed Discord's attachment limit."""


def escape_html(value: str) -> str:
    """Escape text for safe inclusion in the transcript."""

    return (
        value.replace("&", "&amp;")
        .replace("<", "&lt;")
        .replace(">", "&gt;")
        .replace('"', "&quot;")
        .replace("'", "&#39;")
    )


def _attachments(message: discord.Message) -> str:
    return "".join(
        f'<a class="attachment" href="{escape_html(attachment.url)}" '
        f'rel="noopener noreferrer">{escape_html(attachment.filename)}</a>'
        for attachment in message.attachments
    )


def _content(message: discord.Message) -> str:
    parts = [escape_html(message.content)]
    for embed in message.embeds:
        if embed.title:
            parts.append(f'<div class="embed-title">{escape_html(embed.title)}</div>')
        if embed.description:
            parts.append(f'<div class="embed-description">{escape_html(embed.description)}</div>')
    return "".join(parts)


def _row(message: discord.Message) -> str:
    author = message.author.display_name or message.author.name
    avatar = message.author.display_avatar.url if message.author.display_avatar else ""
    return (
        '<article class="message">'
        f'<img class="avatar" src="{escape_html(avatar)}" alt="">'
        '<div class="body"><header>'
        f"<strong>{escape_html(author)}</strong><time>{escape_html(message.created_at.isoformat())}</time>"
        f'</header><div class="content">{_content(message)}</div>'
        f'<div class="attachments">{_attachments(message)}</div></div></article>'
    )


def build_transcript(
    *,
    channel_name: str,
    owner_id: int,
    closed_by: str,
    messages: Iterable[discord.Message],
) -> str:
    """Render a Discord-styled HTML transcript."""

    rows = "".join(_row(message) for message in messages)
    document = _TEMPLATE.format(
        channel=escape_html(channel_name),
        style=_STYLE,
        owner_id=owner_id,
        closed_by=escape_html(closed_by),
        rows=rows,
    )
    if len(document.encode("utf-8")) > MAX_TRANSCRIPT_BYTES:
        raise TranscriptTooLarge(
            "the transcript exceeds the 7 MiB attachment limit; the ticket was not deleted"
        )
    return document
