"""Bot wiring smoke tests plus the "everything is an embed" guarantee."""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from bot.app import COGS, FischerBot
from bot.cogs.moderation import MODERATION_COMMANDS
from bot.config import Deobfuscator, Settings

ROOT = Path(__file__).resolve().parent.parent


def _settings(tmp_path: Path) -> Settings:
    return Settings(
        token="token",
        prefix=".",
        state_dir=tmp_path,
        deobfuscators=(Deobfuscator(name="Luraph", executable="engines/luraph/luraph-deob.exe"),),
    )


@pytest.mark.asyncio
async def test_setup_hook_loads_every_cog_and_component(tmp_path):
    bot = FischerBot(_settings(tmp_path))
    try:
        await bot.setup_hook()
        names = {cog.qualified_name for cog in bot.cogs.values()}
        assert names == {"Deobfuscation", "Moderation", "Tickets", "Honeypot"}
        # Persistent views are registered so their buttons survive restarts.
        persistent = bot.persistent_views
        custom_ids = {
            item.custom_id
            for view in persistent
            for item in view.children
            if getattr(item, "custom_id", None)
        }
        assert {"ticket:create", "ticket:claim", "ticket:close", "giveaway:enter"} <= custom_ids
    finally:
        await bot.close()


@pytest.mark.asyncio
async def test_all_expected_commands_are_registered(tmp_path):
    bot = FischerBot(_settings(tmp_path))
    try:
        await bot.setup_hook()
        assert {
            "deobf",
            "fetch",
            "get",
            "ticket",
            "honeypot",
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
        } <= {
            name
            for command in bot.commands
            for name in (command.qualified_name, *command.aliases)
        }
    finally:
        await bot.close()


@pytest.mark.asyncio
async def test_every_moderation_command_is_registered(tmp_path):
    bot = FischerBot(_settings(tmp_path))
    try:
        await bot.setup_hook()
        assert set(MODERATION_COMMANDS) <= {command.qualified_name for command in bot.commands}
    finally:
        await bot.close()


@pytest.mark.asyncio
async def test_state_files_are_created_on_demand(tmp_path):
    bot = FischerBot(_settings(tmp_path))
    try:
        await bot.setup_hook()
        async with bot.moderation.lock:
            bot.moderation.data.moderators.append(1)
            await bot.moderation.save()
        payload = json.loads((tmp_path / "moderation-state.json").read_text())
        assert payload["moderators"] == [1]
    finally:
        await bot.close()


def test_every_outgoing_message_is_an_embed():
    """No module may send plain-text content or build raw embeds."""

    offenders: list[str] = []
    for path in sorted(ROOT.joinpath("bot").rglob("*.py")):
        source = path.read_text(encoding="utf-8")
        if path.name != "embeds.py" and "discord.Embed(" in source:
            offenders.append(f"{path}: builds a raw discord.Embed")
        for marker in (".send(content=", ".reply(content=", ".edit(content="):
            if marker in source:
                offenders.append(f"{path}: sends plain text via {marker}")
    assert offenders == []


def test_cog_list_matches_files():
    assert {module.rsplit(".", 1)[1] for module in COGS} == {
        path.stem for path in ROOT.joinpath("bot", "cogs").glob("*.py") if path.stem != "__init__"
    }
