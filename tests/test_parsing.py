"""Tests for the pure argument-parsing helpers."""

from __future__ import annotations

import pytest

from bot.config import Deobfuscator
from bot.parsing import (
    ParseError,
    channel_slug,
    extract_code,
    fetch_command_url,
    format_hint,
    input_filename,
    ordinal,
    parse_duration,
    parse_quoted_fields,
    parse_user_id,
    reason_or_default,
    safe_file_stem,
    safe_preview,
    url_input,
)


def test_removes_fences_and_language_hint():
    assert extract_code("```lua\nprint('hi')\n```") == "print('hi')"


def test_retains_unfenced_text():
    assert extract_code("print('hi')") == "print('hi')"


def test_empty_arguments_produce_empty_code():
    assert extract_code("   ") == ""


def test_treats_only_a_standalone_link_as_url_input():
    assert url_input("https://example.com/script.lua") == "https://example.com/script.lua"
    assert url_input("<https://example.com/script.lua>") == "https://example.com/script.lua"
    assert url_input("local url = 'https://example.com/script.lua'") is None
    assert url_input("print('hi')") is None


def test_recognizes_fetch_aliases_and_requires_a_url():
    assert fetch_command_url("fetch https://example.com") == "https://example.com"
    assert fetch_command_url("get https://example.com") == "https://example.com"
    assert fetch_command_url("fetcher https://example.com") is None
    assert fetch_command_url("fetch") == ""


def test_preview_shows_only_the_first_five_lines():
    assert safe_preview(b"one\ntwo\nthree\nfour\nfive\nsix") == "one\ntwo\nthree\nfour\nfive"


def test_preview_cannot_break_out_of_a_code_block():
    assert "```" not in safe_preview(b'print("```")')


@pytest.mark.parametrize(
    ("value", "expected"),
    [("30s", 30), ("5m", 300), ("2h", 7200), ("3d", 259200), ("90min", 5400)],
)
def test_parses_duration_units(value, expected):
    assert parse_duration(value) == expected


def test_permanent_marker_is_none():
    assert parse_duration("-1") is None


@pytest.mark.parametrize("value", ["0m", "5w", "", "m5", "-1m"])
def test_rejects_invalid_durations(value):
    with pytest.raises(ParseError):
        parse_duration(value)


def test_parses_user_mentions_and_ids():
    assert parse_user_id("<@123>") == 123
    assert parse_user_id("<@!123>") == 123
    assert parse_user_id("123") == 123
    with pytest.raises(ParseError):
        parse_user_id("name")


def test_ordinal_suffix_handles_teens_and_units():
    assert ordinal(1) == "1st"
    assert ordinal(2) == "2nd"
    assert ordinal(3) == "3rd"
    assert ordinal(11) == "11th"
    assert ordinal(23) == "23rd"
    assert ordinal(100) == "100th"


def test_creates_safe_discord_channel_slugs():
    assert channel_slug("Big Name!") == "big-name"
    assert channel_slug("///") == "user"
    assert not channel_slug("name-" * 100).endswith("-")


def test_safe_file_stem_strips_paths_and_unsafe_characters():
    assert safe_file_stem("../../etc/passwd") == "passwd"
    assert safe_file_stem("my file (1).lua") == "my_file__1_.lua"
    assert safe_file_stem("") == "message.txt"
    assert safe_file_stem("..") == "message.txt"


def test_gives_luraph_compatible_temporary_extensions():
    luraph = Deobfuscator(name="Luraph", executable="x", completeness="luraph")
    other = Deobfuscator(name="Other", executable="x")

    assert input_filename("message.txt", luraph) == "message.txt.lua"
    assert input_filename("source.lua", luraph) == "source.lua"
    assert input_filename("source.LUAU", luraph) == "source.LUAU"
    assert input_filename("message.txt", other) == "message.txt"


def test_parses_quoted_giveaway_names_and_rewards():
    assert parse_quoted_fields('"summer event" "a rare item" 2 24') == [
        "summer event",
        "a rare item",
        "2",
        "24",
    ]
    with pytest.raises(ParseError):
        parse_quoted_fields('"unclosed 2 24')


def test_reason_default():
    assert reason_or_default([]) == "No reason provided"
    assert reason_or_default(["spam", "links"]) == "spam links"


def test_format_hint_maps_extensions():
    assert format_hint("deobfuscated.lua") == "lua"
    assert format_hint("app.JS") == "javascript"
    assert format_hint("unknown.bin") == "text"
