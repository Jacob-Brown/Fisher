"""Engine invocation, path resolution and completeness reporting."""

from __future__ import annotations

import sys
import textwrap

import pytest

from bot.config import Deobfuscator
from bot.runner import (
    RunnerError,
    completeness,
    luraph_root_for,
    platform_tag,
    resolve_executable,
    run_deobfuscator,
)

FAKE_ENGINE = textwrap.dedent(
    """
    import json, pathlib, sys
    source = pathlib.Path(sys.argv[1]).read_bytes()
    payload = b"-- deobfuscated\\n" + source
    pathlib.Path(sys.argv[2]).write_bytes(payload)
    print(json.dumps({"event": "done", "complete": True, "functions": 10,
                      "incomplete": 0, "failed": 0}))
    """
).strip()


def _fake_engine() -> Deobfuscator:
    return Deobfuscator(
        name="Fake",
        executable=sys.executable,
        arguments=("-c", FAKE_ENGINE, "{input}", "{output}"),
    )


def test_platform_tag_has_two_parts():
    tag = platform_tag()
    assert "-" in tag
    assert tag.split("-")[0] in {"linux", "windows", "macos"}


def test_resolve_executable_finds_relative_files(tmp_path):
    script = tmp_path / "engines" / "engine.exe"
    script.parent.mkdir()
    script.write_text("")
    assert resolve_executable(tmp_path, "engines/engine.exe") == str(script)


def test_resolve_executable_falls_back_to_path_for_bare_commands(tmp_path):
    assert resolve_executable(tmp_path, "dotnet") == "dotnet"


def test_resolve_executable_reports_missing_files(tmp_path):
    with pytest.raises(RunnerError, match="executable is missing"):
        resolve_executable(tmp_path, "engines/missing.exe")


def test_luraph_root_requires_the_bin_folder(tmp_path):
    engine = tmp_path / "luraph" / "luraph-deob.exe"
    (tmp_path / "luraph" / "bin").mkdir(parents=True)
    assert luraph_root_for(str(engine)) == tmp_path / "luraph"

    other = tmp_path / "broken" / "engine.exe"
    other.parent.mkdir()
    with pytest.raises(RunnerError, match="bin folder"):
        luraph_root_for(str(other))


def test_marks_luraph_below_ninety_five_percent_as_partial():
    output = (
        b'{"event":"done","complete":false,"functions":19,"incomplete":2,"failed":1}'
    )
    engine = Deobfuscator(name="Luraph", executable="x", completeness="luraph")
    assert completeness(engine, output) == (True, 85.0)


def test_marks_luraph_at_ninety_five_percent_as_complete_if_engine_says_complete():
    output = b'{"event":"done","complete":true,"functions":19,"incomplete":0,"failed":1}'
    engine = Deobfuscator(name="Luraph", executable="x", completeness="luraph")
    assert completeness(engine, output) == (False, 95.0)


def test_falls_back_to_warnings_when_engine_has_no_percentage():
    output = b'{"ok":true,"warnings":["one function was incomplete"]}'
    engine = Deobfuscator(name="25ms", executable="x", completeness="warnings")
    assert completeness(engine, output) == (True, None)


def test_engine_without_warnings_is_complete():
    output = b'{"ok":true,"warnings":[]}'
    engine = Deobfuscator(name="25ms", executable="x", completeness="warnings")
    assert completeness(engine, output) == (False, None)


@pytest.mark.asyncio
async def test_runs_an_engine_and_reads_its_output(tmp_path):
    result = await run_deobfuscator(
        tmp_path, _fake_engine(), b"print('hi')", "input.lua"
    )
    assert result.data == b"-- deobfuscated\nprint('hi')"
    assert b'"event": "done"' in result.stdout


@pytest.mark.asyncio
async def test_reports_engine_failures(tmp_path):
    engine = Deobfuscator(
        name="Broken",
        executable=sys.executable,
        arguments=("-c", "import sys; sys.stderr.write('boom'); sys.exit(3)"),
    )
    with pytest.raises(RunnerError, match="Broken exited with code 3: boom"):
        await run_deobfuscator(tmp_path, engine, b"x", "input.lua")


@pytest.mark.asyncio
async def test_reports_missing_output_files(tmp_path):
    engine = Deobfuscator(
        name="Lazy", executable=sys.executable, arguments=("-c", "pass")
    )
    with pytest.raises(RunnerError, match="did not create its output file"):
        await run_deobfuscator(tmp_path, engine, b"x", "input.lua")


@pytest.mark.asyncio
async def test_engine_receives_the_input_file_and_contents(tmp_path):
    engine = Deobfuscator(
        name="Echoer",
        executable=sys.executable,
        arguments=(
            "-c",
            "import pathlib,sys; p=pathlib.Path(sys.argv[1]); "
            "pathlib.Path(sys.argv[2]).write_bytes(p.name.encode()+b'|'+p.read_bytes())",
            "{input}",
            "{output}",
        ),
    )
    result = await run_deobfuscator(tmp_path, engine, b"x", "message.txt")
    assert result.data == b"message.txt|x"
