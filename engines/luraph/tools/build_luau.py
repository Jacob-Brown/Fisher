#!/usr/bin/env python3
"""Install the Luau runtime this engine needs next to itself.

The engine runs its captures and its syntax checks with two Luau binaries,
looked up in `bin/<os>-<arch>/` (see `capture::executable`):

    luau       runs a script (the capture harness and the behaviour checks)
    luau-ast   prints the syntax tree of a file (the lift inspects its output)

The repository ships them for linux-x86_64, macos-aarch64 and windows-x86_64.
This script fetches them from the official Luau releases for the machine it
runs on, which is what the "run `python tools/build_luau.py`" message in the
engine's errors points at.

    python engines/luraph/tools/build_luau.py           # install if missing
    python engines/luraph/tools/build_luau.py --check   # only report
    python engines/luraph/tools/build_luau.py --force   # reinstall
"""

from __future__ import annotations

import argparse
import json
import platform
import shutil
import subprocess
import sys
import tempfile
import urllib.request
import zipfile
from pathlib import Path

ENGINE = Path(__file__).resolve().parent.parent
BIN = ENGINE / "bin"

RELEASE = "https://api.github.com/repos/luau-lang/luau/releases/latest"
WANTED = ("luau", "luau-ast")


def folder_name() -> str:
    system = {"linux": "linux", "darwin": "macos", "win32": "windows"}.get(sys.platform)
    machine = {"x86_64": "x86_64", "amd64": "x86_64", "aarch64": "aarch64", "arm64": "aarch64"}.get(
        platform.machine().lower()
    )
    if system is None or machine is None:
        raise SystemExit(f"error: no Luau release for {sys.platform}-{platform.machine()}")
    return f"{system}-{machine}"


def asset_name() -> str:
    return {
        "linux": "luau-ubuntu.zip",
        "macos": "luau-macos.zip",
        "windows": "luau-windows.zip",
    }[folder_name().split("-")[0]]


def targets() -> list[Path]:
    suffix = ".exe" if sys.platform == "win32" else ""
    return [BIN / folder_name() / f"{name}{suffix}" for name in WANTED]


def works(path: Path) -> bool:
    try:
        run = subprocess.run([str(path), "--help"], capture_output=True, timeout=60, check=False)
    except (OSError, subprocess.SubprocessError):
        return False
    return run.returncode == 0


def usable(path: Path) -> bool:
    return path.is_file() and works(path)


def download(url: str, to: Path) -> None:
    print(f"[*] downloading {url}")
    try:
        with urllib.request.urlopen(url, timeout=120) as answer, to.open("wb") as file:
            shutil.copyfileobj(answer, file)
    except (OSError, urllib.error.URLError) as error:
        raise SystemExit(
            f"error: could not download {url} ({error}).\n"
            "       Without network access, copy luau and luau-ast from a Luau "
            f"release into {BIN / folder_name()} by hand."
        ) from error


def install(force: bool) -> int:
    wanted = targets()
    if not force and all(usable(path) for path in wanted):
        print("[+] Luau is already installed in", wanted[0].parent)
        return 0
    try:
        release = json.load(urllib.request.urlopen(RELEASE, timeout=60))
    except (OSError, urllib.error.URLError, json.JSONDecodeError) as error:
        raise SystemExit(f"error: could not read {RELEASE} ({error})") from error
    asset = next((item for item in release["assets"] if item["name"] == asset_name()), None)
    if asset is None:
        print(f"error: {release['tag_name']} has no {asset_name()}", file=sys.stderr)
        return 2
    print(f"[*] Luau {release['tag_name']}")
    with tempfile.TemporaryDirectory(prefix="luau-") as folder:
        archive = Path(folder) / asset_name()
        download(asset["browser_download_url"], archive)
        with zipfile.ZipFile(archive) as zip_file:
            zip_file.extractall(folder)
        found = {path.name: path for path in Path(folder).rglob("*") if path.is_file()}
        wanted[0].parent.mkdir(parents=True, exist_ok=True)
        for target in wanted:
            source = found.get(target.name)
            if source is None:
                print(f"error: the archive has no {target.name}", file=sys.stderr)
                return 2
            shutil.copy2(source, target)
            target.chmod(target.stat().st_mode | 0o111)
            print(f"[+] {target.relative_to(ENGINE)}")
    for target in wanted:
        if not works(target):
            print(f"error: {target} does not run on this machine", file=sys.stderr)
            return 1
    return 0


def check() -> int:
    missing = [path for path in targets() if not usable(path)]
    for path in targets():
        state = "ok" if path not in missing else "missing"
        print(f"  {state:8} {path.relative_to(ENGINE)}")
    if missing:
        print("\nthe engine needs them: run `python tools/build_luau.py`", file=sys.stderr)
        return 1
    return 0


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--check", action="store_true", help="report what is installed")
    parser.add_argument("--force", action="store_true", help="reinstall over what is there")
    args = parser.parse_args(argv)
    return check() if args.check else install(args.force)


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
