"""Swap the plugin on a running server without ending the match.

Refuses unless the running plugin can hand its state to the new build, and puts
the previous DLL back if the new one does not load. Client files are not touched.
"""

from __future__ import annotations

import os
import re
import subprocess
import sys
import time
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

from status import CONTAINER, StatusError, _console, _podman, require_idle

ROOT = Path(__file__).resolve().parents[1]
BUILT = ROOT / "server/plugin/bin/Release/net10.0/StreetBrawl.dll"
LIVE = ROOT / ".local/plugins/StreetBrawl.dll"
CONTENT = ROOT / ".local/content"
LOADED = "[Glutenic] Reloaded"
RESTORED = "[Reload] Restored"
FAILURES = ("[PluginLoader] Failed to reload", "[Reload] Not restored", "[Reload] Save")


class ReloadError(RuntimeError):
    """The new plugin did not take over with the previous state."""


def source_schema() -> int:
    source = (ROOT / "server/plugin/HotReload.cs").read_text(encoding="utf-8")
    return int(re.search(r"const int Schema = (\d+);", source)[1])


def approve(built: Path, started: Path, live: Path) -> None:
    """Refuse a build that needs other libraries, item data or client files than the running server."""
    for library in built.parent.glob("*.dll"):
        loaded = live.with_name(library.name)
        if library != built and (
            not loaded.exists() or loaded.read_bytes() != library.read_bytes()
        ):
            raise StatusError(f"{library.name} changed. Restart the server to use it")
    result = subprocess.run(
        ["bash", "scripts/host", "approve", built.parent, started],
        cwd=ROOT,
        capture_output=True,
        text=True,
        check=False,
    )
    if result.returncode:
        raise StatusError(result.stderr.strip().removeprefix("glutenic-host: "))


def keeps_state(
    name: str, schema: int, *, podman: Any = _podman, console: Any = _console
) -> bool:
    """Return whether state will be handed over. Raise if players could lose it."""
    if name not in podman("ps", "--format", "{{.Names}}").split():
        raise StatusError("Server is stopped. Start it with mise run brawl")
    reply = console(name, "dw_reloadstatus")
    if ready := re.search(r"\[Reload\] ready schema=(\d+)", reply):
        if int(ready[1]) == schema:
            return True
        reason = f"it saves schema {ready[1]}, this build reads {schema}"
    elif blocked := re.search(r"\[Reload\] blocked .*reason=(.+)", reply):
        raise StatusError(f"Try again in a few seconds: {blocked[1].strip()}")
    else:
        reason = "it does not support keeping state"
    try:
        require_idle(name, podman=podman, console=console)
    except StatusError as exc:
        raise StatusError(f"The running plugin would lose the match: {reason}. {exc}") from exc
    return False


def _logs(name: str, since: str) -> str:
    output = subprocess.run(
        ["podman", "logs", "--since", since, name],
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        errors="replace",
        timeout=20,
        check=True,
    ).stdout
    # Drop the server's own prefix in front of plugin messages.
    return re.sub(r"(?m)^.*\[managed\] ", "", output)


def install(
    name: str, live: Path, dll: bytes, *, keep: bool, logs: Any = _logs, timeout: float = 30
) -> str:
    """Replace the DLL atomically and wait until Deadworks reports the result."""
    since = datetime.now(UTC).isoformat()
    staged = live.with_name(".staged")
    staged.write_bytes(dll)
    staged.chmod(0o600)
    os.replace(staged, live)
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        lines = [line.strip() for line in logs(name, since).splitlines()]
        # Deadworks prints the loaded line last, so everything before it is there.
        if any(LOADED in line for line in lines):
            restored = next((line for line in lines if RESTORED in line), None)
            if restored or not keep:
                return restored or "Loaded with default settings"
        if failure := next((x for x in lines if any(f in x for f in FAILURES)), None):
            raise ReloadError(failure)
        time.sleep(0.25)
    raise ReloadError(f"No reload within {timeout:.0f} s")


def hot_reload(
    name: str, live: Path, built: Path, schema: int, *, logs: Any = _logs, **probes: Any
) -> str:
    keep = keeps_state(name, schema, **probes)
    previous = live.read_bytes()
    try:
        return install(name, live, built.read_bytes(), keep=keep, logs=logs)
    except (ReloadError, subprocess.SubprocessError) as exc:
        try:
            result = install(name, live, previous, keep=keep, logs=logs)
        except (ReloadError, subprocess.SubprocessError) as again:
            raise ReloadError(
                f"{exc}. Putting the previous plugin back also failed: {again}"
            ) from exc
        raise ReloadError(f"{exc}. The previous plugin is back: {result}") from exc


def main() -> int:
    try:
        approve(BUILT, CONTENT, LIVE)
        print(hot_reload(CONTAINER, LIVE, BUILT, source_schema()))
    except (ReloadError, StatusError, OSError) as exc:
        print(f"hot-reload: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
