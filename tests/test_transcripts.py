"""Ticket transcript rendering."""

from __future__ import annotations

import datetime
from types import SimpleNamespace

import pytest

import bot.transcripts as transcripts
from bot.transcripts import TranscriptTooLarge, build_transcript, escape_html


def _message(
    content: str = "hello",
    *,
    author: str = "someone",
    embeds: list | None = None,
    attachments: list | None = None,
):
    return SimpleNamespace(
        content=content,
        embeds=embeds or [],
        attachments=attachments or [],
        author=SimpleNamespace(
            display_name=author,
            name=author,
            display_avatar=SimpleNamespace(url="https://cdn.example/a.png"),
        ),
        created_at=datetime.datetime(2026, 1, 1, tzinfo=datetime.timezone.utc),
    )


def test_escapes_transcript_html():
    assert (
        escape_html('<script a="b">x & y</script>')
        == "&lt;script a=&quot;b&quot;&gt;x &amp; y&lt;/script&gt;"
    )


def test_transcript_contains_messages_and_metadata():
    document = build_transcript(
        channel_name="bobby-ticket",
        owner_id=123,
        closed_by="staff#0001",
        messages=[
            _message("hello <world>"),
            _message(
                "",
                author="helper",
                embeds=[
                    SimpleNamespace(title="Ticket", description="please help")
                ],
                attachments=[SimpleNamespace(url="https://cdn.example/x.lua", filename="x.lua")],
            ),
        ],
    )
    assert "<title>Ticket transcript - #bobby-ticket</title>" in document
    assert "hello &lt;world&gt;" in document
    assert '<div class="embed-title">Ticket</div>' in document
    assert 'href="https://cdn.example/x.lua"' in document
    assert "user ID 123" in document
    assert "staff#0001" in document


def test_transcript_rejects_oversized_documents(monkeypatch):
    monkeypatch.setattr(transcripts, "MAX_TRANSCRIPT_BYTES", 100)
    with pytest.raises(TranscriptTooLarge):
        build_transcript(
            channel_name="big-ticket",
            owner_id=1,
            closed_by="staff",
            messages=[_message("x" * 500)],
        )
