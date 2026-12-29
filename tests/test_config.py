"""Environment loading and engine-list validation."""

from __future__ import annotations

import json

import pytest

from bot.config import (
    DEFAULT_COMMAND_CHANNEL_ID,
    ConfigError,
    Settings,
    load_deobfuscators,
    load_settings,
)

ENGINE = {"Name": "Luraph", "Executable": "engines/luraph/luraph-deob.exe"}


def _write_engines(root, payload):
    path = root / "deobfuscators.json"
    path.write_text(json.dumps(payload))
    return path


def test_loads_minimal_environment(tmp_path):
    _write_engines(tmp_path, [ENGINE])
    settings = load_settings(
        {"DISCORD_TOKEN": "token", "BOT_OWNER_ID": "42"}, root=tmp_path, use_dotenv=False
    )
    assert settings.token == "token"
    assert settings.prefix == "."
    assert settings.owner_ids == frozenset({42})
    assert settings.command_channel_id == DEFAULT_COMMAND_CHANNEL_ID
    assert settings.vpn_ip_prefix is None
    assert settings.deobfuscators[0].name == "Luraph"


def test_requires_a_token(tmp_path):
    _write_engines(tmp_path, [ENGINE])
    with pytest.raises(ConfigError, match="DISCORD_TOKEN is not set"):
        load_settings({}, root=tmp_path, use_dotenv=False)


def test_reads_bom_encoded_dotenv(tmp_path):
    _write_engines(tmp_path, [ENGINE])
    (tmp_path / ".env").write_bytes(
        b"\xef\xbb\xbfDISCORD_TOKEN=bom-token\r\nPREFIX=!\r\nBOT_OWNER_ID=7,8\r\n"
    )
    settings = load_settings({}, root=tmp_path)
    assert settings.token == "bom-token"
    assert settings.prefix == "!"
    assert settings.owner_ids == frozenset({7, 8})


def test_parses_vpn_prefix_and_channel_overrides(tmp_path):
    _write_engines(tmp_path, [ENGINE])
    settings = load_settings(
        {
            "DISCORD_TOKEN": "t",
            "NORDVPN_PUBLIC_IP_PREFIX": "45.248.79",
            "COMMAND_CHANNEL_ID": "999",
            "WELCOME_CHANNEL_ID": "",
        },
        root=tmp_path,
        use_dotenv=False,
    )
    assert settings.vpn_ip_prefix == (45, 248, 79)
    assert settings.requires_vpn_guard is True
    assert settings.command_channel_id == 999
    assert settings.welcome_channel_id is None


@pytest.mark.parametrize("prefix", ["45.248", "45.248.79.1", "45.999.1"])
def test_rejects_bad_vpn_prefixes(tmp_path, prefix):
    _write_engines(tmp_path, [ENGINE])
    with pytest.raises(ConfigError):
        load_settings(
            {"DISCORD_TOKEN": "t", "NORDVPN_PUBLIC_IP_PREFIX": prefix},
            root=tmp_path,
            use_dotenv=False,
        )


def test_engine_list_validation(tmp_path):
    assert len(load_deobfuscators(_write_engines(tmp_path, [ENGINE]))) == 1

    with pytest.raises(ConfigError, match="between 1 and 25"):
        load_deobfuscators(_write_engines(tmp_path, []))
    with pytest.raises(ConfigError, match="between 1 and 25"):
        load_deobfuscators(_write_engines(tmp_path, [ENGINE] * 26))
    with pytest.raises(ConfigError, match="non-empty Name and Executable"):
        load_deobfuscators(_write_engines(tmp_path, [{"Name": "x", "Executable": " "}]))
    with pytest.raises(ConfigError, match="invalid JSON"):
        (tmp_path / "deobfuscators.json").write_text("{")
        load_deobfuscators(tmp_path / "deobfuscators.json")


def test_engine_arguments_default_to_empty_tuple(tmp_path):
    engine = load_deobfuscators(_write_engines(tmp_path, [ENGINE]))[0]
    assert engine.arguments == ()
    assert engine.completeness == ""


def test_settings_is_owner():
    settings = Settings(token="x", owner_ids=frozenset({1}))
    assert settings.is_owner(1)
    assert not settings.is_owner(2)
