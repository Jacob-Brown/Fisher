"""Persisted bot state (honeypot, tickets, moderation).

State files keep the exact same on-disk shape as the Rust bot, so an existing
``.bot-data`` directory is picked up without migration.  Writes are atomic
(write to a temporary file, then ``os.replace``) and run in a worker thread so
the event loop never blocks on disk.
"""

from __future__ import annotations

import asyncio
import contextlib
import dataclasses
import json
import logging
import os
import tempfile
import types
from collections.abc import Callable, Mapping
from dataclasses import dataclass, field, fields, is_dataclass
from pathlib import Path
from typing import (
    Any,
    Generic,
    TypeVar,
    Union,
    get_args,
    get_origin,
    get_type_hints,
)

__all__ = [
    "Giveaway",
    "HoneypotState",
    "JsonStore",
    "ModerationState",
    "StateError",
    "TemporaryAction",
    "TicketRecord",
    "TicketState",
    "Warning",
]

log = logging.getLogger(__name__)


class StateError(RuntimeError):
    """Raised when a state file cannot be read or understood."""


@dataclass(slots=True)
class HoneypotState:
    caught: int = 0
    panel_message_id: int | None = None


@dataclass(slots=True)
class TicketRecord:
    channel_id: int
    channel_name: str
    opener_id: int
    opening_message_id: int


@dataclass(slots=True)
class TicketState:
    panel_message_id: int | None = None
    open_tickets: list[TicketRecord] = field(default_factory=list)


@dataclass(slots=True)
class Warning:
    moderator_id: int
    reason: str
    created_at: int


@dataclass(slots=True)
class TemporaryAction:
    guild_id: int
    user_id: int
    kind: str
    expires_at: int


@dataclass(slots=True)
class Giveaway:
    guild_id: int
    channel_id: int
    message_id: int
    name: str
    reward: str
    winners: int
    ends_at: int
    entrants: list[int] = field(default_factory=list)
    selected_winners: list[int] | None = None
    announcement_sent: bool = False


@dataclass(slots=True)
class ModerationState:
    warns: dict[str, list[Warning]] = field(default_factory=dict)
    moderators: list[int] = field(default_factory=list)
    temporary_actions: list[TemporaryAction] = field(default_factory=list)
    giveaways: list[Giveaway] = field(default_factory=list)


def _unwrap_optional(annotation: Any) -> Any:
    origin = get_origin(annotation)
    if origin is Union or origin is types.UnionType:
        args = [arg for arg in get_args(annotation) if arg is not type(None)]
        if len(args) == 1:
            return args[0]
    return annotation


def _coerce(annotation: Any, value: Any) -> Any:
    """Convert ``value`` (plain JSON) into ``annotation``."""

    annotation = _unwrap_optional(annotation)
    if value is None:
        return None

    origin = get_origin(annotation)
    if origin in (list, tuple, set, frozenset):
        (item_type,) = get_args(annotation) or (Any,)
        items = [_coerce(item_type, item) for item in value]
        if origin is tuple:
            return tuple(items)
        if origin is set:
            return set(items)
        if origin is frozenset:
            return frozenset(items)
        return items
    if origin is dict:
        key_type, value_type = get_args(annotation) or (str, Any)
        return {
            _coerce(key_type, key): _coerce(value_type, item) for key, item in value.items()
        }
    if is_dataclass(annotation):
        return from_mapping(annotation, value)
    if annotation is bool:
        return bool(value)
    if annotation is int:
        return int(value)
    if annotation is float:
        return float(value)
    if annotation is str:
        return str(value)
    return value


def from_mapping(cls: type, data: Mapping[str, Any]) -> Any:
    """Build a dataclass from a JSON mapping, ignoring unknown keys."""

    if not isinstance(data, Mapping):
        raise StateError(f"expected an object for {cls.__name__}, got {type(data).__name__}")
    hints = get_type_hints(cls)
    kwargs: dict[str, Any] = {}
    for spec in fields(cls):
        if spec.name in data:
            kwargs[spec.name] = _coerce(hints.get(spec.name, Any), data[spec.name])
        elif spec.default is dataclasses.MISSING and spec.default_factory is dataclasses.MISSING:
            raise StateError(f"{cls.__name__} is missing required field {spec.name!r}")
    return cls(**kwargs)


def to_mapping(value: Any) -> Any:
    """Convert a dataclass tree into JSON-serialisable primitives."""

    if is_dataclass(value) and not isinstance(value, type):
        return {spec.name: to_mapping(getattr(value, spec.name)) for spec in fields(value)}
    if isinstance(value, dict):
        return {key: to_mapping(item) for key, item in value.items()}
    if isinstance(value, (list, tuple, set, frozenset)):
        return [to_mapping(item) for item in value]
    return value


def _write_atomic(path: Path, payload: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    descriptor, temporary = tempfile.mkstemp(dir=path.parent, prefix=".tmp-", suffix=path.suffix)
    try:
        with os.fdopen(descriptor, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(payload)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(temporary, path)
    except BaseException:
        with contextlib.suppress(OSError):  # pragma: no cover - best effort cleanup
            os.unlink(temporary)
        raise


T = TypeVar("T")


class JsonStore(Generic[T]):
    """A dataclass document persisted as a single JSON file."""

    def __init__(self, path: Path, factory: Callable[[], T], label: str | None = None) -> None:
        self.path = path
        self.data: T = factory()
        self.label = label or path.name
        self.lock = asyncio.Lock()

    async def load(self) -> None:
        """Read the file if it exists; a missing file means default state."""

        exists, raw = await asyncio.to_thread(self._read)
        if not exists:
            return
        try:
            payload = json.loads(raw)
        except json.JSONDecodeError as error:
            raise StateError(f"invalid {self.label} at {self.path}: {error}") from error
        self.data = from_mapping(type(self.data), payload)

    def _read(self) -> tuple[bool, str]:
        try:
            return True, self.path.read_text(encoding="utf-8-sig")
        except FileNotFoundError:
            return False, ""
        except OSError as error:
            raise StateError(f"failed to read {self.path}: {error}") from error

    async def save(self) -> None:
        """Persist the current document atomically."""

        payload = json.dumps(to_mapping(self.data), separators=(",", ":"))
        try:
            await asyncio.to_thread(_write_atomic, self.path, payload)
        except OSError as error:
            raise StateError(f"failed to persist {self.path}: {error}") from error
