"""Running deobfuscator engines as asynchronous subprocesses."""

from __future__ import annotations

import asyncio
import json
import logging
import os
import platform
import shutil
import sys
import tempfile
from dataclasses import dataclass
from pathlib import Path

from .config import MAX_OUTPUT_BYTES, RUN_TIMEOUT_SECONDS, Deobfuscator
from .parsing import input_filename, truncate

__all__ = ["ProcessOutput", "RunnerError", "completeness", "platform_tag", "run_deobfuscator"]

log = logging.getLogger(__name__)


class RunnerError(RuntimeError):
    """Raised when an engine cannot run or fails."""


@dataclass(slots=True)
class ProcessOutput:
    data: bytes
    stdout: bytes


def platform_tag() -> str:
    """``linux-x86_64`` style tag used by the bundled Luau binaries."""

    os_name = {"linux": "linux", "win32": "windows", "darwin": "macos"}.get(
        sys.platform, sys.platform
    )
    machine = platform.machine().lower()
    arch = {
        "amd64": "x86_64",
        "x86_64": "x86_64",
        "x64": "x86_64",
        "arm64": "aarch64",
        "aarch64": "aarch64",
    }.get(machine, machine)
    return f"{os_name}-{arch}"


def resolve_executable(root: Path, configured: str) -> str:
    """Resolve an engine path, falling back to ``PATH`` for bare commands."""

    candidate = Path(configured)
    if candidate.is_absolute():
        if not candidate.is_file():
            raise RunnerError(f"executable is missing: {candidate}")
        return str(candidate)

    local = root / candidate
    if local.is_file():
        return str(local)

    if "/" not in configured and "\\" not in configured:
        return configured  # e.g. "node" or "dotnet" from PATH
    raise RunnerError(f"executable is missing: {local}")


def luraph_root_for(executable: str) -> Path:
    """The Luraph engine needs its ``bin`` folder as ``DEOB_ROOT``."""

    path = Path(executable)
    parent = path.parent
    if not parent.name and not parent.is_absolute():
        raise RunnerError(f"could not determine the Luraph executable directory for {executable}")
    bin_dir = parent / "bin"
    if not bin_dir.is_dir():
        raise RunnerError(
            f"Luraph executable directory is missing the required bin folder: {bin_dir}"
        )
    return parent


def _subprocess_kwargs() -> dict[str, object]:
    if sys.platform == "win32":  # pragma: no cover - exercised on Windows only
        return {"creationflags": 0x00000200}  # CREATE_NEW_PROCESS_GROUP
    return {"start_new_session": True}


async def _terminate(process: asyncio.subprocess.Process) -> None:
    if process.returncode is not None:
        return
    try:
        if sys.platform == "win32":  # pragma: no cover - Windows only
            process.kill()
        else:
            os.killpg(os.getpgid(process.pid), 9)
    except (ProcessLookupError, PermissionError, OSError):  # pragma: no cover
        process.kill()
    await process.wait()


def completeness(deobfuscator: Deobfuscator, stdout: bytes) -> tuple[bool, float | None]:
    """Return ``(is_partial, percent)`` for an engine's JSON event stream."""

    events: list[dict] = []
    for line in stdout.decode("utf-8", errors="replace").splitlines():
        line = line.strip()
        if not line.startswith("{"):
            continue
        try:
            parsed = json.loads(line)
        except json.JSONDecodeError:
            continue
        if isinstance(parsed, dict):
            events.append(parsed)

    if deobfuscator.completeness == "luraph":
        done = next((event for event in events if event.get("event") == "done"), None)
        if done is not None:
            recovered = float(done.get("functions") or 0.0)
            incomplete = float(done.get("incomplete") or 0.0)
            failed = float(done.get("failed") or 0.0)
            total = recovered + failed
            if total > 0:
                percent = max(recovered - incomplete, 0.0) / total * 100.0
                return (percent < 95.0 or done.get("complete") is False, percent)
            return (done.get("complete") is not True, 0.0)

    has_warnings = any(
        isinstance(event.get("warnings"), list) and event["warnings"] for event in events
    )
    return (has_warnings, None)


async def run_deobfuscator(
    root: Path,
    deobfuscator: Deobfuscator,
    source: bytes,
    source_name: str,
    *,
    luau_bin_root: Path | None = None,
) -> ProcessOutput:
    """Write the input, run the engine and return the produced file."""

    workdir = Path(await asyncio.to_thread(tempfile.mkdtemp, prefix="fischer-deobf-"))
    try:
        input_path = workdir / input_filename(source_name, deobfuscator)
        output_path = workdir / "deobfuscated.out"
        await asyncio.to_thread(input_path.write_bytes, source)

        executable = resolve_executable(root, deobfuscator.executable)
        luraph_root = (
            luraph_root_for(executable) if deobfuscator.completeness == "luraph" else None
        )

        arguments = deobfuscator.arguments or ("{input}", "{output}")
        rendered = [
            argument.replace("{input}", str(input_path)).replace("{output}", str(output_path))
            for argument in arguments
        ]

        env = os.environ.copy()
        default_luau = luau_bin_root or (root / "engines" / "luraph" / "bin")
        luau_dir = (luraph_root / "bin" if luraph_root else default_luau) / platform_tag()
        if luau_dir.is_dir():
            env["PATH"] = str(luau_dir) + os.pathsep + env.get("PATH", "")
        if luraph_root is not None:
            env["DEOB_ROOT"] = str(luraph_root)
            env["DEOB_MIN_COMPLETE"] = "0"

        try:
            process = await asyncio.create_subprocess_exec(
                executable,
                *rendered,
                cwd=str(root),
                stdin=asyncio.subprocess.DEVNULL,
                stdout=asyncio.subprocess.PIPE,
                stderr=asyncio.subprocess.PIPE,
                env=env,
                **_subprocess_kwargs(),  # type: ignore[arg-type]
            )
        except FileNotFoundError as error:
            raise RunnerError(f"executable is missing: {executable}") from error
        except OSError as error:
            raise RunnerError(f"failed to run deobfuscator: {error}") from error

        try:
            stdout, stderr = await asyncio.wait_for(
                process.communicate(), timeout=RUN_TIMEOUT_SECONDS
            )
        except asyncio.TimeoutError as error:
            await _terminate(process)
            raise RunnerError("deobfuscator exceeded the 180-second time limit") from error
        except asyncio.CancelledError:
            await _terminate(process)
            raise

        if process.returncode != 0:
            message = truncate(stderr.decode("utf-8", errors="replace").strip())
            raise RunnerError(
                f"{deobfuscator.name} exited with code {process.returncode}: {message}"
            )

        try:
            data = await asyncio.to_thread(output_path.read_bytes)
        except FileNotFoundError as error:
            raise RunnerError(
                "deobfuscator succeeded but did not create its output file"
            ) from error
        if not data or len(data) > MAX_OUTPUT_BYTES:
            raise RunnerError("deobfuscator output must be between 1 byte and 10 MiB")
        return ProcessOutput(data=data, stdout=stdout)
    finally:
        await asyncio.to_thread(shutil.rmtree, workdir, True)


def output_filename() -> str:
    """The file name used for every deobfuscated result."""

    return "deobfuscated.lua"
