"""Pure helpers shared by the cogs (all unit-testable without Discord)."""

from __future__ import annotations

import re
from collections.abc import Sequence
from pathlib import PurePosixPath, PureWindowsPath
from typing import TYPE_CHECKING
from urllib.parse import urlparse

if TYPE_CHECKING:  # pragma: no cover
    from .config import Deobfuscator

__all__ = [
    "channel_slug",
    "extract_code",
    "fetch_command_url",
    "format_hint",
    "input_filename",
    "ordinal",
    "parse_duration",
    "parse_quoted_fields",
    "parse_user_id",
    "reason_or_default",
    "safe_file_stem",
    "safe_preview",
    "truncate",
    "url_input",
]

_MENTION = re.compile(r"<@!?(\d+)>")
_DURATION = re.compile(r"^(\d+)([a-zA-Z]*)$")
_UNSAFE_FILENAME = re.compile(r"[^A-Za-z0-9._-]")

DURATION_UNITS = {
    "": None,
    "s": 1,
    "sec": 1,
    "secs": 1,
    "second": 1,
    "seconds": 1,
    "m": 60,
    "min": 60,
    "mins": 60,
    "minute": 60,
    "minutes": 60,
    "h": 3_600,
    "hr": 3_600,
    "hrs": 3_600,
    "hour": 3_600,
    "hours": 3_600,
    "d": 86_400,
    "day": 86_400,
    "days": 86_400,
}


class ParseError(ValueError):
    """Raised when a command argument cannot be understood."""


def truncate(value: str, limit: int = 500) -> str:
    return value if len(value) <= limit else value[: limit - 1] + "…"


def parse_user_id(value: str) -> int:
    """Accept ``<@123>``, ``<@!123>`` or a bare snowflake."""

    value = value.strip()
    match = _MENTION.fullmatch(value)
    if match:
        return int(match.group(1))
    if value.isdigit():
        return int(value)
    raise ParseError("user must be a mention or numeric user ID")


def parse_duration(value: str) -> int | None:
    """Parse ``30s``/``5m``/``2h``/``3d``; ``-1`` means permanent."""

    value = value.strip()
    if value == "-1":
        return None
    match = _DURATION.fullmatch(value)
    if not match:
        raise ParseError(
            "duration must begin with a number and use s, m, h or d (or -1 for permanent)"
        )
    amount = int(match.group(1))
    if amount == 0:
        raise ParseError("duration must be greater than zero")
    unit = DURATION_UNITS.get(match.group(2).lower())
    if unit is None:
        raise ParseError("duration suffix must be s, m, h, or d (or use -1 for permanent)")
    return amount * unit


def parse_quoted_fields(input_text: str) -> list[str]:
    """Split ``"summer event" "rare item" 2 24`` into four fields."""

    fields: list[str] = []
    current: list[str] = []
    quote: str | None = None
    escaped = False
    active = False

    for character in input_text:
        if escaped:
            current.append(character)
            escaped = False
            continue
        if quote is not None:
            if character == "\\":
                escaped = True
            elif character == quote:
                quote = None
            else:
                current.append(character)
            continue
        if character in "\"'":
            quote = character
            active = True
        elif character.isspace():
            if active:
                fields.append("".join(current))
                current.clear()
                active = False
        else:
            current.append(character)
            active = True

    if quote is not None:
        raise ParseError("unclosed quote in giveaway arguments")
    if escaped:
        current.append("\\")
    if active:
        fields.append("".join(current))
    return fields


def reason_or_default(words: Sequence[str], default: str = "No reason provided") -> str:
    reason = " ".join(words).strip()
    return reason or default


def ordinal(value: int) -> str:
    suffix = (
        "th" if 11 <= value % 100 <= 13 else {1: "st", 2: "nd", 3: "rd"}.get(value % 10, "th")
    )
    return f"{value}{suffix}"


def channel_slug(display_name: str) -> str:
    """Discord-safe channel slug, mirroring the Rust implementation."""

    slug: list[str] = []
    previous_separator = False
    for character in display_name.lower():
        if character.isascii() and character.isalnum():
            slug.append(character)
            previous_separator = False
        elif not previous_separator and slug:
            slug.append("-")
            previous_separator = True
    trimmed = "".join(slug).strip("-")
    if not trimmed:
        return "user"
    return trimmed[:85].strip("-")


def _basename(name: str) -> str:
    candidates = {PurePosixPath(name).name, PureWindowsPath(name).name}
    cleaned = {candidate for candidate in candidates if candidate not in ("", ".", "..")}
    if not cleaned:
        return "message.txt"
    return max(cleaned, key=len)


def safe_file_stem(name: str) -> str:
    """Turn an arbitrary attachment name into a safe temporary file name."""

    base = _basename(name)
    return _UNSAFE_FILENAME.sub("_", base)[:100]


def input_filename(source_name: str, deobfuscator: Deobfuscator) -> str:
    """Luraph needs a ``.lua``/``.luau`` extension on its input file."""

    filename = safe_file_stem(source_name)
    if deobfuscator.completeness != "luraph":
        return filename
    suffix = PurePosixPath(filename).suffix
    if suffix.lower() in (".lua", ".luau"):
        return filename
    return f"{filename}.lua"


def extract_code(arguments: str) -> str:
    """Strip an optional Markdown code fence from a command's arguments."""

    value = arguments.strip()
    if not value.startswith("```"):
        return value
    fenced = value[3:]
    newline = fenced.find("\n")
    body = fenced[newline + 1 :] if newline != -1 else fenced
    if body.endswith("```"):
        body = body[:-3]
    return body.rstrip()


def url_input(value: str) -> str | None:
    """Return ``value`` when it is nothing but a single HTTP(S) URL."""

    candidate = value.strip()
    if candidate.startswith("<") and candidate.endswith(">"):
        candidate = candidate[1:-1]
    parsed = urlparse(candidate)
    if parsed.scheme in ("http", "https") and parsed.netloc:
        return candidate
    return None


def split_first(value: str) -> tuple[str, str]:
    """Split ``value`` into its first whitespace-delimited token and the rest."""

    stripped = value.strip()
    if not stripped:
        return "", ""
    parts = stripped.split(None, 1)
    return parts[0], parts[1] if len(parts) > 1 else ""


def fetch_command_url(command: str) -> str | None:
    """Return the URL argument for ``fetch``/``get`` (possibly empty)."""

    head, tail = split_first(command)
    if head in ("fetch", "get"):
        return tail.strip()
    return None


def format_hint(filename: str) -> str:
    """Map a filename to the paste service's language hint."""

    suffix = PurePosixPath(filename).suffix.lower()
    return {
        ".lua": "lua",
        ".luau": "lua",
        ".js": "javascript",
        ".py": "python",
        ".rs": "rust",
        ".json": "json",
    }.get(suffix, "text")


def safe_preview(data: bytes, *, lines: int = 5, limit: int = 3500) -> str:
    """First ``lines`` lines of ``data``, safe to put inside a code block."""

    text = data.decode("utf-8", errors="replace")
    preview = "\n".join(text.splitlines()[:lines])[:limit]
    return preview.replace("```", "`\u200b``")
