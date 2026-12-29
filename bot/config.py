"""Environment and ``deobfuscators.json`` configuration.

Everything the bot needs is resolved once, at start-up, into a frozen
:class:`Settings` object.  Command modules therefore never touch ``os.environ``
and tests can build a settings object without a real environment.
"""

from __future__ import annotations

import io
import json
import os
from collections.abc import Mapping
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from .net import FetchError, parse_ipv4_prefix

ROOT = Path(__file__).resolve().parent.parent

#: Hard limits shared by the fetcher, the deobfuscator runner and attachments.
MAX_SOURCE_BYTES = 10 * 1024 * 1024
MAX_OUTPUT_BYTES = 10 * 1024 * 1024
RUN_TIMEOUT_SECONDS = 180.0
MAX_TRANSCRIPT_MESSAGES = 5_000
MAX_TRANSCRIPT_BYTES = 7 * 1024 * 1024

#: Discord snowflakes that used to be hard-coded in the Rust sources.  They are
#: still the defaults so an existing deployment keeps working unchanged, but
#: every one of them can now be overridden from ``.env``.
DEFAULT_COMMAND_CHANNEL_ID = 1_587_029_453_840_846_989
DEFAULT_HONEYPOT_CHANNEL_ID = 1_586_975_629_642_047_499
DEFAULT_TICKET_PANEL_CHANNEL_ID = 1_586_970_454_873_088_000
DEFAULT_TICKET_CATEGORY_ID = 1_586_971_451_007_832_117
DEFAULT_STAFF_ROLE_ID = 1_586_970_890_837_426_339
DEFAULT_TRANSCRIPT_CHANNEL_ID = 1_586_975_503_259_144_323
DEFAULT_MOD_LOG_CHANNEL_ID = 1_586_975_490_940_469_299
DEFAULT_MUTE_ROLE_ID = 1_586_976_662_971_752_509
DEFAULT_MEMBER_ROLE_ID = 1_585_929_183_161_491_587
DEFAULT_MODERATOR_ROLE_IDS = "1586970890837426339,1586970707701665792"
DEFAULT_BOT_OWNER_ID = 1_584_064_113_502_326_826
DEFAULT_REQUIRED_STATUS = "https://discord.gg/RHnxt66aUh"
DEFAULT_IP_CHECK_URL = "https://api.ipify.org"


class ConfigError(RuntimeError):
    """Raised when the environment or the engine list is unusable."""


@dataclass(frozen=True, slots=True)
class Deobfuscator:
    """One engine entry from ``deobfuscators.json``."""

    name: str
    executable: str
    arguments: tuple[str, ...] = ()
    completeness: str = ""

    @classmethod
    def from_mapping(cls, raw: Mapping[str, Any]) -> Deobfuscator:
        try:
            name = str(raw["Name"]).strip()
            executable = str(raw["Executable"]).strip()
        except KeyError as error:  # pragma: no cover - defensive
            raise ConfigError(f"deobfuscators.json entry is missing {error.args[0]!r}") from None
        if not name or not executable:
            raise ConfigError("each deobfuscator needs a non-empty Name and Executable")
        arguments = raw.get("Arguments") or []
        if not isinstance(arguments, (list, tuple)):
            raise ConfigError(f"{name}: Arguments must be a list of strings")
        completeness = str(raw.get("Completeness") or "")
        return cls(
            name=name,
            executable=executable,
            arguments=tuple(str(argument) for argument in arguments),
            completeness=completeness,
        )


@dataclass(frozen=True, slots=True)
class Settings:
    """Immutable, fully resolved bot configuration."""

    token: str
    prefix: str = "."
    guild_id: int | None = None
    owner_ids: frozenset[int] = field(default_factory=frozenset)

    command_channel_id: int = DEFAULT_COMMAND_CHANNEL_ID
    honeypot_channel_id: int = DEFAULT_HONEYPOT_CHANNEL_ID
    ticket_panel_channel_id: int = DEFAULT_TICKET_PANEL_CHANNEL_ID
    ticket_category_id: int = DEFAULT_TICKET_CATEGORY_ID
    staff_role_id: int = DEFAULT_STAFF_ROLE_ID
    transcript_channel_id: int = DEFAULT_TRANSCRIPT_CHANNEL_ID
    mod_log_channel_id: int = DEFAULT_MOD_LOG_CHANNEL_ID
    mute_role_id: int = DEFAULT_MUTE_ROLE_ID
    member_role_id: int = DEFAULT_MEMBER_ROLE_ID
    moderator_role_ids: frozenset[int] = field(default_factory=frozenset)

    welcome_channel_id: int | None = None
    goodbye_channel_id: int | None = None

    rubis_api_key: str | None = None
    pastefy_api_key: str | None = None

    required_status: str = DEFAULT_REQUIRED_STATUS

    #: First three octets of the NordVPN exit address, when the guard is used.
    vpn_ip_prefix: tuple[int, int, int] | None = None
    ip_check_url: str = DEFAULT_IP_CHECK_URL
    ip_check_interval: float = 2.5
    ip_check_timeout: float = 2.5

    root: Path = ROOT
    state_dir: Path = ROOT / "data"
    deobfuscators: tuple[Deobfuscator, ...] = ()

    @property
    def requires_vpn_guard(self) -> bool:
        return self.vpn_ip_prefix is not None

    def is_owner(self, user_id: int) -> bool:
        return user_id in self.owner_ids


def _read_env_file(path: Path) -> dict[str, str]:
    """Parse ``.env`` tolerantly (BOM, CRLF and stray quotes included)."""

    try:
        text = path.read_text(encoding="utf-8-sig")
    except OSError as error:
        raise ConfigError(f"failed to read {path}: {error}") from error

    try:
        from dotenv import dotenv_values
    except ImportError:  # pragma: no cover - python-dotenv is a hard dependency
        values: dict[str, str] = {}
        for line in text.splitlines():
            line = line.strip()
            if not line or line.startswith("#") or "=" not in line:
                continue
            key, _, value = line.partition("=")
            values[key.strip()] = value.strip().strip('"').strip("'")
        return values

    parsed = dotenv_values(stream=io.StringIO(text.replace("\r\n", "\n")))
    return {key: value for key, value in parsed.items() if value is not None}


def load_env_file(path: Path, environ: dict[str, str] | None = None) -> None:
    """Load ``path`` into ``environ`` without overriding real variables."""

    target = os.environ if environ is None else environ
    for key, value in _read_env_file(path).items():
        target.setdefault(key, value)


def _clean(value: str | None) -> str | None:
    if value is None:
        return None
    value = value.strip()
    return value or None


def _env_int(environ: Mapping[str, str], name: str, default: int) -> int:
    raw = _clean(environ.get(name))
    if raw is None:
        return default
    try:
        return int(raw)
    except ValueError as error:
        raise ConfigError(f"{name} must be a Discord ID") from error


def _env_optional_int(environ: Mapping[str, str], name: str) -> int | None:
    raw = _clean(environ.get(name))
    if raw is None:
        return None
    try:
        return int(raw)
    except ValueError as error:
        raise ConfigError(f"{name} must be a Discord ID") from error


def _env_ids(environ: Mapping[str, str], name: str, default: str) -> frozenset[int]:
    raw = _clean(environ.get(name)) or default
    ids: set[int] = set()
    for chunk in raw.replace(";", ",").replace(" ", ",").split(","):
        chunk = chunk.strip()
        if not chunk:
            continue
        try:
            ids.add(int(chunk))
        except ValueError as error:
            raise ConfigError(f"{name} must be a comma-separated list of Discord IDs") from error
    return frozenset(ids)


def load_deobfuscators(path: Path) -> tuple[Deobfuscator, ...]:
    """Read and validate ``deobfuscators.json``."""

    try:
        raw = json.loads(path.read_text(encoding="utf-8-sig"))
    except OSError as error:
        raise ConfigError(f"failed to read {path}: {error}") from error
    except json.JSONDecodeError as error:
        raise ConfigError(f"invalid JSON in {path}: {error}") from error

    if not isinstance(raw, list):
        raise ConfigError(f"{path} must contain a JSON array of engines")
    if not 1 <= len(raw) <= 25:
        raise ConfigError(f"{path} must contain between 1 and 25 entries")
    return tuple(Deobfuscator.from_mapping(entry) for entry in raw)


def load_settings(
    environ: Mapping[str, str] | None = None,
    *,
    root: Path = ROOT,
    use_dotenv: bool = True,
) -> Settings:
    """Build :class:`Settings` from the environment (and ``.env``)."""

    env: dict[str, str] = dict(os.environ if environ is None else environ)
    env_path = root / ".env"
    if use_dotenv and env_path.is_file():
        load_env_file(env_path, env)

    token = _clean(env.get("DISCORD_TOKEN"))
    if not token:
        raise ConfigError("DISCORD_TOKEN is not set")

    prefix = _clean(env.get("PREFIX")) or "."

    owner_ids = _env_ids(env, "BOT_OWNER_ID", str(DEFAULT_BOT_OWNER_ID))

    vpn_raw = _clean(env.get("NORDVPN_PUBLIC_IP_PREFIX"))
    try:
        vpn_prefix = parse_ipv4_prefix(vpn_raw) if vpn_raw else None
    except FetchError as error:
        raise ConfigError(str(error)) from error

    engines_path = Path(_clean(env.get("DEOBFUSCATORS_FILE")) or (root / "deobfuscators.json"))
    if not engines_path.is_absolute():
        engines_path = root / engines_path
    deobfuscators = load_deobfuscators(engines_path)

    state_dir = Path(_clean(env.get("STATE_DIR")) or (root / "data"))
    if not state_dir.is_absolute():
        state_dir = root / state_dir

    return Settings(
        token=token,
        prefix=prefix,
        guild_id=_env_optional_int(env, "GUILD_ID"),
        owner_ids=owner_ids,
        command_channel_id=_env_int(env, "COMMAND_CHANNEL_ID", DEFAULT_COMMAND_CHANNEL_ID),
        honeypot_channel_id=_env_int(env, "HONEYPOT_CHANNEL_ID", DEFAULT_HONEYPOT_CHANNEL_ID),
        ticket_panel_channel_id=_env_int(
            env, "TICKET_PANEL_CHANNEL_ID", DEFAULT_TICKET_PANEL_CHANNEL_ID
        ),
        ticket_category_id=_env_int(env, "TICKET_CATEGORY_ID", DEFAULT_TICKET_CATEGORY_ID),
        staff_role_id=_env_int(env, "STAFF_ROLE_ID", DEFAULT_STAFF_ROLE_ID),
        transcript_channel_id=_env_int(
            env, "TRANSCRIPT_CHANNEL_ID", DEFAULT_TRANSCRIPT_CHANNEL_ID
        ),
        mod_log_channel_id=_env_int(env, "MOD_LOG_CHANNEL_ID", DEFAULT_MOD_LOG_CHANNEL_ID),
        mute_role_id=_env_int(env, "MUTE_ROLE_ID", DEFAULT_MUTE_ROLE_ID),
        member_role_id=_env_int(env, "MEMBER_ROLE_ID", DEFAULT_MEMBER_ROLE_ID),
        moderator_role_ids=_env_ids(env, "MODERATOR_ROLE_IDS", DEFAULT_MODERATOR_ROLE_IDS),
        welcome_channel_id=_env_optional_int(env, "WELCOME_CHANNEL_ID"),
        goodbye_channel_id=_env_optional_int(env, "GOODBYE_CHANNEL_ID"),
        rubis_api_key=_clean(env.get("RUBIS_API_KEY")),
        pastefy_api_key=_clean(env.get("PASTEFY_API_KEY")),
        required_status=_clean(env.get("REQUIRED_STATUS")) or DEFAULT_REQUIRED_STATUS,
        vpn_ip_prefix=vpn_prefix,
        ip_check_url=_clean(env.get("IP_CHECK_URL")) or DEFAULT_IP_CHECK_URL,
        root=root,
        state_dir=state_dir,
        deobfuscators=deobfuscators,
    )
