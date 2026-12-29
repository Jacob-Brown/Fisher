"""``.fetch`` result descriptions never leak page content."""

from __future__ import annotations

from bot.cogs.deobfuscation import fetch_embed_content


def test_identifies_html_by_content_type():
    content = fetch_embed_content(
        200, "text/html; charset=utf-8", b"<html><body>hello</body></html>"
    )
    assert content.title == "URL returned HTML"
    assert content.description == "The link returned HTML."
    assert content.is_html is True
    assert content.filename == "fetched.html"
    assert "<html>" not in content.description


def test_identifies_html_by_body_when_the_header_lies():
    content = fetch_embed_content(200, "text/plain", b"  <!DOCTYPE html><p>hi")
    assert content.is_html is True


def test_identifies_not_found():
    content = fetch_embed_content(404, "text/plain", b"not found")
    assert content.title == "URL returned 404 Not Found"
    assert content.description == "The fetched response is attached."
    assert content.is_html is False
    assert content.filename == "fetched.txt"


def test_success_and_other_statuses():
    assert fetch_embed_content(200, "text/plain", b"ok").title == "Fetch Complete"
    assert fetch_embed_content(500, "text/plain", b"oops").title == "Fetch returned HTTP 500"
    assert fetch_embed_content(204, None, b"").title == "Fetch Complete"
