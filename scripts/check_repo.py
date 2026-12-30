#!/usr/bin/env python3
"""Static repository gates that do not need Podman, a game client or a network."""

from __future__ import annotations

import json
import os
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def fail(message: str) -> None:
    print(f"check_repo: {message}", file=sys.stderr)
    raise SystemExit(1)


def git(*args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(["git", *args], cwd=ROOT, capture_output=True, text=True, check=False)


def hook_problem(hook: Path, installed: Path) -> str | None:
    """The maintainer's copy has private branches and a hook that refuses to push them. Other copies have neither."""
    if not hook.exists():
        return None
    if not installed.exists() or not os.access(installed, os.X_OK) or installed.read_bytes() != hook.read_bytes():
        return f"the pre-push hook is missing or old: install -m 755 {hook} {installed}"
    return None


def check_hook() -> None:
    # A worktree lacks the local hook file, so look in the main checkout, which shares its hooks.
    common = Path(git("rev-parse", "--path-format=absolute", "--git-common-dir").stdout.strip())
    installed = Path(git("rev-parse", "--path-format=absolute", "--git-path", "hooks/pre-push").stdout.strip())
    if problem := hook_problem(common.parent / "scripts/pre-push", installed):
        fail(problem)


def main() -> int:
    check_hook()
    compat = json.loads((ROOT / "compat.json").read_text(encoding="utf-8"))
    required = {
        "deadlock_build",
        "deadworks_version",
        "deadworks_image",
        "deadworks_commit",
        "s2tool_image",
        "opentunnel_commit",
        "launcher_version",
    }
    missing = sorted(required - set(compat))
    if missing:
        fail(f"compat.json missing fields: {', '.join(missing)}")
    if not re.fullmatch(
        r"ghcr\.io/deadworks-net/deadworks@sha256:[0-9a-f]{64}",
        str(compat["deadworks_image"]),
    ):
        fail("deadworks_image must be pinned by sha256 digest")
    if not re.fullmatch(r"ghcr\.io/fathonyfath/s2tool@sha256:[0-9a-f]{64}", str(compat["s2tool_image"])):
        fail("s2tool_image must be pinned by sha256 digest")
    for name in ("deadworks_commit", "opentunnel_commit"):
        if not re.fullmatch(r"[0-9a-f]{40}", str(compat[name])):
            fail(f"{name} must be a full commit hash")

    host = (ROOT / "scripts/host").read_text(encoding="utf-8")
    if "scripts/compat.py deadworks_image" not in host:
        fail("scripts/host must read the pinned image from compat.json")

    cargo = (ROOT / "launcher/Cargo.toml").read_text(encoding="utf-8")
    match = re.search(r'^version\s*=\s*"([^"]+)"', cargo, re.MULTILINE)
    if match is None or match.group(1) != compat["launcher_version"]:
        fail("launcher/Cargo.toml version must match compat.json launcher_version")

    # Hosts do not have compat.json, so the hosting guide names the version itself.
    version = compat["deadworks_version"]
    hosting = (ROOT / "HOSTING.md").read_text(encoding="utf-8")
    if f"[Deadworks {version}](https://github.com/Deadworks-net/deadworks/releases/tag/{version})" not in hosting:
        fail("HOSTING.md must link the Deadworks release that compat.json pins")

    tracked = git("ls-files").stdout.splitlines()
    forbidden = (
        "/.local/",
        "/target/",
        "/obj/",
        "/bin/",
        "__pycache__/",
        ".ruff_cache/",
        "libsteam_api",
        "/launcher/sdr/",
        "/Sdr",
    )
    leaked = [path for path in tracked if any(part in f"/{path}" for part in forbidden)]
    if leaked:
        fail(f"generated, local or private files are tracked: {', '.join(leaked[:5])}")

    for path in [
        *sorted((ROOT / "scripts").rglob("*.py")),
        *sorted((ROOT / "server/engine-tests").glob("*.py")),
        *sorted((ROOT / "server/plugin").rglob("*.cs")),
    ]:
        if path.name == "check_repo.py":
            continue
        text = path.read_text(encoding="utf-8")
        if re.search(
            r"citadel_gamemode_streetbrawl_enabled[^\n]{0,80}(true|\b1\b)",
            text,
            re.IGNORECASE,
        ):
            fail(
                f"{path.relative_to(ROOT)} appears to enable the unsafe Street Brawl ConVar"
            )

    for args in (["bogus"], ["console"]):
        result = subprocess.run(
            ["bash", "scripts/host", *args],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        if result.returncode != 2:
            fail(f"scripts/host {' '.join(args)} must exit 2 on invalid usage")

    print("Repository compatibility and hygiene checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
