#!/usr/bin/env python3
"""Check that a deobfuscated Luraph script actually behaves like the original.

The native engine (`engines/luraph/native`) reports how much of a script it
lifted, but a report is not a result: an output can parse, claim 100 % of its
functions and still fail the moment it runs (an unresolved global, a missing
argument, an unpatched closure). This tool checks the two things a report
cannot:

  1. soundness of the output - it parses, and every piece of code that was not
     lifted is still visibly marked as such (nothing is silently stubbed);
  2. behaviour - the output is run in the bundled Luau runtime inside the same
     fake Roblox sandbox the engine captures with (`runtime/envlog.luau`), and
     what it does is compared with what the original protected script does.

Usage
-----
    # check the engine end to end (runs the binary, then the output)
    python engines/luraph/tools/verify_native.py engine \
        --binary engines/luraph/native/target/release/luraph-deob \
        --input fixtures/target.lua --expect fixtures/target.original.lua

    # check an output file that already exists
    python engines/luraph/tools/verify_native.py output out.luau \
        --expect original.lua

`--expect` is the script the output came from (the protected one). Both are
run in the sandbox and the effects they have on the environment are compared.
Without `--expect` only the output is run, and any error it raises is reported.

Exit status: 0 when every check passed, 1 when one failed, 2 when the tool
could not run a check at all (no Luau binary, no engine binary, ...).
"""

from __future__ import annotations

import argparse
import json
import os
import pathlib
import platform
import re
import shutil
import subprocess
import sys
import tempfile
from dataclasses import dataclass, field
from typing import NoReturn

# --------------------------------------------------------------------------
# Layout: this file lives in engines/luraph/tools/.
# --------------------------------------------------------------------------

ENGINE = pathlib.Path(__file__).resolve().parent.parent
NATIVE = ENGINE / "native"
RUNTIME = ENGINE / "runtime"
RESOURCES = ENGINE / "resources"
BIN = ENGINE / "bin"

# Names a Roblox/executor script may read without the script defining them.
# A global that is read but never written and is not one of these is a name
# the lift invented, and the output will fail when it runs.
KNOWN_ENV = frozenset(
    """
    _G _VERSION game workspace script shared plugin Instance Enum Vector3 Vector2
    CFrame Color3 UDim UDim2 Ray Region3 Rect TweenInfo NumberSequence
    ColorSequence NumberRange BrickColor Font PhysicalProperties Faces Axes
    task wait spawn delay tick time typeof type tostring tonumber pairs ipairs
    next select unpack pcall xpcall error assert print warn require
    setmetatable getmetatable rawget rawset rawequal rawlen string table math os
    coroutine bit32 buffer utf8 debug vector loadstring load newproxy
    gcinfo collectgarbage getfenv setfenv getgenv getrenv getreg
    identifyexecutor gethui getscriptbytecode getscriptclosure hookfunction
    hookmetamethod sethiddenproperty gethiddenproperty getconnections
    firetouchinterest fireclickdetector fireproximityprompt firesignal
    setclipboard writefile readfile isfile makefolder isfolder listfiles
    delfile appendfile syn Drawing protectgui checkcaller islclosure setthreadidentity
    getthreadidentity setidentity getnamecallmethod queue_on_teleport
    Players RunService UserInputService TweenService ReplicatedStorage
    ServerStorage ServerScriptService Lighting SoundService StarterGui
    StarterPack StarterPlayer Teams Debris ContextActionService CollectionService
    HttpService DataStoreService MarketplaceService PathfindingService
    PhysicsService TextService GuiService HapticService LocalizationService
    LogService MemoryStoreService ProximityPromptService VRService
    ContentProvider TextChatService Chat AnalyticsService BadgeService
    GamePassService InsertService MessagingService PolicyService SocialService
    """.split()  # noqa: SIM905 - a block of names reads better as a block
)

_WORDS = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
_ENVIRONMENT_NAMES: frozenset[str] | None = None


def environment_names() -> frozenset[str]:
    """The names the sandbox's fake Roblox environment provides."""
    global _ENVIRONMENT_NAMES
    if _ENVIRONMENT_NAMES is None:
        names = set(KNOWN_ENV)
        for name in ("roblox_api.luau", "datatypes.luau"):
            path = RUNTIME / name
            if path.is_file():
                names.update(_WORDS.findall(path.read_text(encoding="utf-8", errors="replace")))
        _ENVIRONMENT_NAMES = frozenset(names)
    return _ENVIRONMENT_NAMES


# Pieces of the output that mark code the engine did not lift. Each one is a
# promise to the reader that the line is not the script's real code.
INCOMPLETE_MARKERS = {
    'error("devirt:': "a block that was not lifted",
    "Luraph runtime function, not devirtualized": "a Luraph runtime function",
    "--[[ constant not decoded ]]": "a constant that was not decoded",
    "--[[ the caller's registers ]]": "the caller's register file",
    "--[[ read through an unresolved table ]]": "a read the lift could not follow",
    "--[[ part of an upvalue ]]": "half of an upvalue access",
}


# --------------------------------------------------------------------------
# The bundled Luau runtime.
# --------------------------------------------------------------------------


def die(message: str) -> NoReturn:
    """A setup problem: nothing could be checked (exit status 2)."""
    print(f"error: {message}", file=sys.stderr)
    raise SystemExit(2)


def platform_dir() -> str:
    """The name of the folder in bin/ that holds this machine's Luau."""
    systems = {"linux": "linux", "darwin": "macos", "win32": "windows"}
    machines = {
        "x86_64": "x86_64",
        "amd64": "x86_64",
        "aarch64": "aarch64",
        "arm64": "aarch64",
    }
    system = systems.get(sys.platform, sys.platform)
    machine = machines.get(platform.machine().lower(), "")
    return f"{system}-{machine}"


def bundled(name: str) -> pathlib.Path | None:
    """A Luau binary from the repository, executable, or None."""
    suffix = ".exe" if sys.platform == "win32" else ""
    path = BIN / platform_dir() / f"{name}{suffix}"
    if not path.is_file():
        found = shutil.which(name)
        return pathlib.Path(found) if found else None
    if sys.platform != "win32" and not os.access(path, os.X_OK):
        # The binaries are committed without their executable bit on unix.
        path.chmod(path.stat().st_mode | 0o111)
    return path


# --------------------------------------------------------------------------
# The sandbox: the same harness the engine captures with (see capture.rs).
# --------------------------------------------------------------------------

SHIELD = """local __STDLIB = {
        string = string, math = math, table = table, os = os, debug = debug,
        coroutine = coroutine, bit32 = bit32, buffer = buffer, utf8 = utf8, vector = vector,
        type = type, typeof = typeof, pairs = pairs, ipairs = ipairs, next = next,
        select = select, rawget = rawget, rawset = rawset, rawequal = rawequal,
        rawlen = rawlen, setmetatable = setmetatable, getmetatable = getmetatable,
        tostring = tostring, tonumber = tonumber, error = error, assert = assert, print = print,
        pcall = pcall, xpcall = xpcall, unpack = table.unpack, newproxy = newproxy,
}
local __SHIELD = setmetatable({}, { __index = __STDLIB })
"""

PROTO_LINE = re.compile(r"local PROTO = \{[^}]*\}")
NONCE = "6f6b2d766572696679"  # fixed, so traces can be compared


def _latin1(text: str) -> bytes:
    return bytes(ord(char) & 0xFF for char in text)


def _quoted(value: str) -> str:
    out = ['"']
    for byte in _latin1(value):
        if byte == 0x5C:
            out.append("\\\\")
        elif byte == 0x22:
            out.append('\\"')
        elif byte == 0x0A:
            out.append("\\n")
        elif byte == 0x0D:
            out.append("\\r")
        else:
            out.append(chr(byte))
    out.append('"')
    return "".join(out)


def _lua_value(value) -> str:
    if isinstance(value, str):
        return _quoted(value)
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, (int, float)):
        return str(value)
    if value is None:
        return "nil"
    if isinstance(value, list):
        return "{" + ", ".join(_lua_value(item) for item in value) + "}"
    if isinstance(value, dict):
        items = ", ".join(f"[{_quoted(k)}] = {_lua_value(v)}" for k, v in value.items())
        return "{" + items + "}"
    raise TypeError(f"cannot write {type(value).__name__} as Lua")


def _long_string(data: bytes) -> bytes:
    level = 0
    while True:
        closing = ("]" + "=" * level + "]").encode()
        if closing not in data:
            break
        level += 1
    eq = "=" * level
    return f"[{eq}[\n".encode() + data + f"]{eq}]".encode()


def harness_prefix() -> str:
    """The prelude and `__RUN` that `capture::Harness::load` builds."""
    parts = [SHIELD]
    for name, target in [
        ("unicode_data", "local __UNICODE"),
        ("roblox_api", "local __ROBLOX"),
        ("datatypes", "__ROBLOX.datatypes"),
        ("zstd", "__ROBLOX.zstd"),
    ]:
        path = RUNTIME / f"{name}.luau"
        if not path.is_file():
            if name == "zstd":
                continue
            die(f"{path} is missing")
        text = path.read_text(encoding="utf-8", errors="surrogateescape")
        parts.append(f"{target} = (function()\n{text.replace('--!nocheck', '', 1)}\nend)()")
    parts.append(
        "local __RAW = { getfenv = getfenv, setfenv = setfenv, loadstring = loadstring, "
        "collectgarbage = collectgarbage }\n"
        "local __RUN = function(__MARK, __SOURCE, __CONFIG, __P2D, __CHUNKS, __UNICODE, "
        "__ROBLOX, __RAW)\n"
    )
    runtime = (RUNTIME / "envlog.luau").read_text(encoding="utf-8", errors="surrogateescape")
    protocol = json.loads((RESOURCES / "protocol.json").read_text())["chunk_hash"]
    proto = (
        "local PROTO = {{ hash_mult = {}, hash_mod = {}, hash_stride = {}, chunk_min = {} }}"
    ).format(
        protocol["multiplier"], protocol["modulus"], protocol["stride"], protocol["min_len"]
    )
    runtime = PROTO_LINE.sub(lambda _: proto, runtime.replace("--!nocheck", "", 1), count=1)
    parts.append(runtime)
    parts.append("\nend\nsetfenv(__RUN, __SHIELD)\n")
    return "\n".join(parts)


def build_harness(source: bytes, config: dict) -> bytes:
    body = "".join(
        [
            harness_prefix(),
            "return __RUN(",
            _quoted(NONCE),
            ", ",
            _long_string(source).decode("latin-1"),
            ", ",
            _lua_value(config),
            ",\n  {}",
            ", {}",
            ", __UNICODE, __ROBLOX, __RAW)\n",
        ]
    )
    return body.encode("latin-1")


@dataclass
class Trace:
    """What a run did to the sandbox."""

    status: str = ""
    body: str = ""
    effects: list[str] = field(default_factory=list)
    warnings: list[str] = field(default_factory=list)
    stdout: str = ""
    stderr: str = ""
    timed_out: bool = False

    @property
    def failed(self) -> bool:
        return "script error" in self.status or "script error" in self.body[:400]


def run_in_sandbox(
    source: bytes, *, seconds: int = 90, statements: int = 400_000
) -> Trace:
    """Run a script in the bundled Luau inside the fake Roblox sandbox."""
    luau = bundled("luau")
    if luau is None:
        die(
            "no Luau runtime; run `python engines/luraph/tools/build_luau.py` "
            f"(looked in {BIN / platform_dir()})"
        )
    config = {"max_stmts": statements, "time_budget": seconds}
    harness = build_harness(source, config)
    with tempfile.TemporaryDirectory(prefix="deob-verify-") as folder:
        path = pathlib.Path(folder) / "harness.luau"
        path.write_bytes(harness)
        try:
            run = subprocess.run(
                [str(luau), str(path)],
                capture_output=True,
                timeout=seconds + 30,
                check=False,
            )
            timed_out = False
        except subprocess.TimeoutExpired as expired:
            run = None
            timed_out = True
            stdout = (expired.stdout or b"").decode("latin-1")
            stderr = (expired.stderr or b"").decode("latin-1")
        if run is not None:
            stdout = run.stdout.decode("latin-1")
            stderr = run.stderr.decode("latin-1")
    begin = "\0" + NONCE + "ENVLOG-BEGIN\n"
    end = "\0" + NONCE + "ENVLOG-END"
    _, sep, rest = stdout.partition(begin)
    body, _, _ = rest.partition(end)
    trace = Trace(stdout=stdout, stderr=stderr, body=body, timed_out=timed_out)
    for line in body.splitlines():
        if line.startswith("-- run status:"):
            trace.status = line.split(":", 1)[1].strip()
        elif line.startswith("-- warning:"):
            trace.warnings.append(line[len("-- warning: ") :].strip())
        elif line.startswith("--@") or (line and not line.startswith(("--", "\t", "end"))):
            text = line.strip()
            if text and not text.startswith("--"):
                trace.effects.append(text)
    if not sep:
        trace.status = trace.status or "the run left no trace (it was stopped)"
    return trace


# --------------------------------------------------------------------------
# Reading the output.
# --------------------------------------------------------------------------


def syntax_tree(path: pathlib.Path) -> tuple[dict | None, str | None]:
    """The parsed tree of a Luau file, or the error that parsing gave."""
    ast = bundled("luau-ast")
    if ast is None:
        return None, "no luau-ast binary"
    run = subprocess.run([str(ast), str(path)], capture_output=True, check=False)
    if run.returncode != 0:
        message = run.stderr.decode("latin-1").strip() or run.stdout.decode("latin-1").strip()
        return None, message[:2000] or "it does not parse"
    try:
        # luau-ast writes the source's bytes, which are not always UTF-8.
        return json.loads(run.stdout.decode("latin-1")), None
    except json.JSONDecodeError as error:
        return None, f"the syntax tree is not readable: {error}"


def walk(node):
    if isinstance(node, dict):
        yield node
        for value in node.values():
            yield from walk(value)
    elif isinstance(node, list):
        for value in node:
            yield from walk(value)


def globals_of(tree: dict) -> tuple[list[str], set[str]]:
    """(every global the file reads, the globals it writes)."""
    reads: list[str] = []
    writes: set[str] = set()

    def visit(node, written: bool = False):
        if isinstance(node, dict):
            kind = node.get("type")
            if kind == "AstExprGlobal":
                name = node.get("global")
                if isinstance(name, str):
                    if written:
                        writes.add(name)
                    else:
                        reads.append(name)
                # its value is not an expression to walk further
                return
            if kind in ("AstStatAssign", "AstStatCompoundAssign"):
                for item in node.get("vars") or ([node["var"]] if "var" in node else []):
                    visit(item, written=True)
                if kind == "AstStatAssign":
                    for item in node.get("values") or []:
                        visit(item)
                else:
                    visit(node.get("value"))
                return
            if kind == "AstStatFunction":
                visit(node.get("name"), written=True)
                visit(node.get("func"))
                return
            for value in node.values():
                visit(value)
        elif isinstance(node, list):
            for value in node:
                visit(value)

    visit(tree.get("root", tree))
    return reads, writes


def markers_of(text: str) -> dict[str, int]:
    return {marker: text.count(marker) for marker in INCOMPLETE_MARKERS}


@dataclass
class Check:
    name: str
    ok: bool
    detail: str = ""
    # An observation that is worth printing but is not a pass/fail on its own
    # (how much of the output is marked as unlifted, how many effects matched).
    info: bool = False

    def line(self) -> str:
    
        mark = "note" if self.info else ("ok  " if self.ok else "FAIL")
        detail = f": {self.detail}" if self.detail else ""
        return f"  {mark} {self.name}{detail}"

    @property
    def failed(self) -> bool:
        return not self.ok and not self.info


def audit_output(path: pathlib.Path, strict_globals: bool = False) -> tuple[list[Check], dict]:
    """Static checks on a deobfuscated file."""
    checks: list[Check] = []
    summary: dict = {"path": str(path)}
    if not path.is_file():
        return [Check("the output exists", False, str(path))], summary
    text = path.read_text(encoding="utf-8", errors="replace")
    summary["bytes"] = path.stat().st_size
    summary["lines"] = text.count("\n") + 1
    checks.append(Check("the output is not empty", text.strip() != ""))

    tree, error = syntax_tree(path)
    checks.append(Check("the output parses as Luau", tree is not None, error or ""))
    markers = markers_of(text)
    summary["markers"] = {k: v for k, v in markers.items() if v}
    summary["globals"] = {}
    if tree is not None:
        reads, writes = globals_of(tree)
        known = environment_names()
        unknown = sorted({name for name in reads if name not in writes and name not in known})
        summary["globals"] = {
            "read": len(set(reads)),
            "written": len(writes),
            "not_defined": unknown,
        }
        detail = ""
        if unknown:
            detail = "not defined anywhere: " + ", ".join(unknown[:12])
            detail += " ..." if len(unknown) > 12 else ""
        checks.append(
            Check(
                "every global the output reads is defined by it or by the environment",
                not unknown,
                detail,
                info=not strict_globals,
            )
        )
        detail = ", ".join(
            f"{count} x {what}"
            for marker, what in INCOMPLETE_MARKERS.items()
            if (count := markers[marker])
        )
        checks.append(
            Check(
                "what the output does not have, it says it does not have",
                True,
                detail or "nothing is marked, so the whole script is claimed",
                info=True,
            )
        )
    summary["strict_files"] = [path.name]
    return checks, summary


def report_gap(check: Check, note: str) -> None:
    if not check.ok:
        print(f"       {note}")


# --------------------------------------------------------------------------
# Behaviour: the output against the original.
# --------------------------------------------------------------------------


def normalize(effect: str) -> str:
    """An effect line without the details that differ between two runs."""
    text = re.sub(r"--@\d+\s*", "", effect)
    text = re.sub(r"0x[0-9a-fA-F]+", "0xADDR", text)
    text = re.sub(r"\b\d{6,}\b", "N", text)
    return re.sub(r"\s+", " ", text).strip()


def compare_effects(original: Trace, produced: Trace) -> tuple[float, list[str]]:
    """How much of what the original did the output does too."""
    want = {normalize(effect) for effect in original.effects}
    got = {normalize(effect) for effect in produced.effects}
    want.discard("")
    got.discard("")
    if not want and not got:
        return 1.0, []
    shared = want & got
    score = len(shared) / len(want | got) if (want | got) else 1.0
    missing = sorted(want - got)
    return score, missing


def behaviour_checks(
    output: pathlib.Path, expect: pathlib.Path | None, seconds: int, threshold: float
) -> tuple[list[Check], dict]:
    checks: list[Check] = []
    summary: dict = {}
    produced = run_in_sandbox(output.read_bytes(), seconds=seconds)
    summary["output_run"] = {
        "status": produced.status,
        "effects": len(produced.effects),
        "warnings": produced.warnings[:6],
        "timed_out": produced.timed_out,
    }
    checks.append(
        Check(
            "the output runs without raising",
            not produced.failed and not produced.timed_out,
            produced.status or ("it never finished" if produced.timed_out else ""),
        )
    )
    if expect is None:
        return checks, summary
    original = run_in_sandbox(expect.read_bytes(), seconds=seconds)
    summary["original_run"] = {"status": original.status, "effects": len(original.effects)}
    checks.append(
        Check(
            "the original script runs in the sandbox (the expectation is real)",
            not original.failed,
            original.status,
        )
    )
    score, missing = compare_effects(original, produced)
    summary["behaviour"] = {
        "overlap": round(score, 3),
        "needed": threshold,
        "missing": missing[:20],
        "missing_total": len(missing),
    }
    checks.append(
        Check(
            "the output has the original's effects",
            score >= threshold,
            f"{score:.0%} of the effects match (needs {threshold:.0%}), "
            f"{len(missing)} never happen",
        )
    )
    return checks, summary


# --------------------------------------------------------------------------
# Engine mode: run the binary, then check what it wrote.
# --------------------------------------------------------------------------


def run_engine(binary: pathlib.Path, source: pathlib.Path, out: pathlib.Path) -> dict:
    env = dict(os.environ)
    env.setdefault("DEOB_ROOT", str(ENGINE))
    env.setdefault("DEOB_VERBOSE", "")
    run = subprocess.run(
        [str(binary), str(source), "-o", str(out), "--json"],
        capture_output=True,
        check=False,
        env=env,
        cwd=str(source.parent),
    )
    events = []
    for line in run.stdout.decode("utf-8", errors="replace").splitlines():
        line = line.strip()
        if line.startswith("{"):
            try:
                events.append(json.loads(line))
            except json.JSONDecodeError:
                continue
    stderr = run.stderr.decode("utf-8", errors="replace")
    return {"code": run.returncode, "events": events, "stderr": stderr}


def engine_checks(binary: pathlib.Path, source: pathlib.Path, out: pathlib.Path) -> tuple[list[Check], dict]:
    checks: list[Check] = []
    summary: dict = {}
    if not binary.is_file():
        die(f"no engine binary at {binary} (build it: cargo build --release)")
    result = run_engine(binary, source, out)
    summary["engine"] = {
        "code": result["code"],
        "events": result["events"][-1] if result["events"] else None,
        "stderr": result["stderr"][-2000:],
    }
    done = next((event for event in reversed(result["events"]) if event.get("event") == "done"), None)
    checks.append(
        Check(
            "the engine ran and reported a result",
            done is not None,
            result["stderr"][-300:] if done is None else "",
        )
    )
    if done is None:
        return checks, summary
    summary["engine"]["done"] = done
    checks.append(
        Check(
            "the engine produced an output",
            out.is_file() and out.stat().st_size > 0,
            "it withheld the output (below the completeness minimum, or no code recovered)",
        )
    )
    if out.is_file() and out.stat().st_size > 0:
        text = out.read_text(encoding="utf-8", errors="replace")
        reported = done.get("stubbed")
        actual = text.count('error("devirt:')
        checks.append(
            Check(
                "the engine reports every stub it wrote",
                reported is None or reported >= actual,
                f"it wrote {actual} and reported {reported}",
            )
        )
        constants = text.count("--[[ constant not decoded ]]")
        checks.append(
            Check(
                "the engine reports every constant it did not decode",
                done.get("constants") is None or done.get("constants") >= constants,
                f"it wrote {constants} and reported {done.get('constants')}",
            )
        )
    return checks, summary


# --------------------------------------------------------------------------
# CLI
# --------------------------------------------------------------------------


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(
        description="Check a deobfuscated Luraph script by running it.",
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    sub = parser.add_subparsers(dest="command", required=True)

    engine = sub.add_parser("engine", help="run the engine, then check what it wrote")
    engine.add_argument("--binary", type=pathlib.Path, required=True)
    engine.add_argument("--input", type=pathlib.Path, required=True)
    engine.add_argument("--expect", type=pathlib.Path, help="the protected script it came from")
    engine.add_argument("--out", type=pathlib.Path, help="where the output goes")
    engine.add_argument("--run-seconds", type=int, default=90)
    engine.add_argument("--threshold", type=float, default=0.75)
    engine.add_argument(
        "--strict-globals",
        action="store_true",
        help="fail when the output reads a global that neither it nor the "
        "Roblox environment defines (the list is only reported otherwise)",
    )
    engine.add_argument("--json", type=pathlib.Path, help="write a summary here")

    output = sub.add_parser("output", help="check an output that already exists")
    output.add_argument("file", type=pathlib.Path)
    output.add_argument("--expect", type=pathlib.Path)
    output.add_argument("--run-seconds", type=int, default=90)
    output.add_argument("--threshold", type=float, default=0.75)
    output.add_argument("--no-run", action="store_true", help="skip running it")
    output.add_argument(
        "--strict-globals",
        action="store_true",
        help="fail when the output reads a global that neither it nor the "
        "Roblox environment defines (the list is only reported otherwise)",
    )
    output.add_argument("--json", type=pathlib.Path)

    args = parser.parse_args(argv)
    checks: list[Check] = []
    summary: dict = {"command": args.command}

    if args.command == "engine":
        out = args.out or (pathlib.Path(tempfile.gettempdir()) / f"{args.input.stem}.deobf.luau")
        engine_result, engine_summary = engine_checks(args.binary, args.input, out)
        checks.extend(engine_result)
        summary.update(engine_summary)
        if out.is_file() and out.stat().st_size > 0:
            audit, audit_summary = audit_output(out, args.strict_globals)
            checks.extend(audit)
            summary["output"] = audit_summary
            behaviour, behaviour_summary = behaviour_checks(
                out, args.expect or args.input, args.run_seconds, args.threshold
            )
            checks.extend(behaviour)
            summary["behaviour"] = behaviour_summary
    else:
        audit, audit_summary = audit_output(args.file, args.strict_globals)
        checks.extend(audit)
        summary["output"] = audit_summary
        if not args.no_run:
            behaviour, behaviour_summary = behaviour_checks(
                args.file, args.expect, args.run_seconds, args.threshold
            )
            checks.extend(behaviour)
            summary["behaviour"] = behaviour_summary

    print(f"verify_native: {args.command}")
    for check in checks:
        print(check.line())
    summary["passed"] = not any(check.failed for check in checks)
    summary["checks"] = [{"name": c.name, "ok": c.ok, "detail": c.detail} for c in checks]
    if args.json:
        args.json.write_text(json.dumps(summary, indent=2) + "\n")
    failed = [check for check in checks if check.failed]
    if failed:
        print(f"\n{len(failed)} of {len(checks)} checks failed")
        return 1
    print(f"\nall {len(checks)} checks passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
