"""Health check for the Glutenic Deadworks server.

Players join over Steam, so there is no UDP port to probe. Ask the server console instead.
"""

from __future__ import annotations

import re
import subprocess
import sys
from pathlib import Path
from typing import Any

PASSWORD = Path(".local/password")
CONTAINER = "glutenic-brawl"


class StatusError(RuntimeError):
    """The server is stopped, unreachable, or in an unexpected state."""


def _podman(*args: str) -> str:
    try:
        return subprocess.check_output(
            ["podman", *args],
            text=True,
            errors="replace",
            stderr=subprocess.DEVNULL,
            timeout=20,
        )
    except FileNotFoundError as exc:
        raise StatusError("podman is not installed") from exc
    except subprocess.TimeoutExpired as exc:
        raise StatusError(f"podman {args[0]} timed out") from exc
    except subprocess.CalledProcessError as exc:
        raise StatusError(f"podman {' '.join(args)} failed") from exc


def inspect(template: str, *, podman: Any = _podman) -> str:
    return podman("inspect", "--type", "container", "-f", template, CONTAINER).strip()


def describe_console(text: str) -> str:
    """Summarise the console status."""

    def field(pattern: str) -> str:
        if not (match := re.search(pattern, text, re.MULTILINE)):
            raise StatusError("Unexpected console status output")
        return match[1]

    if field(r"^Server:\s+(\w+)").lower() != "running":
        raise StatusError("Server is not running according to the console")
    level = re.search(r"spawngroup\(\s*\d+\)\s*:\s*SV:\s*\[\d+:\s*([^|\s]+)", text)
    return (
        f"Steam SDR {field(r'steamid\s*:\s*(\[A:1:\d+:\d+\])')} "
        f"{field(r'^hostname\s*:\s*(.+?)\s*$')} {level[1] if level else 'unknown'} "
        f"{field(r'^players\s*:\s*(\d+)\s+humans')} humans "
        f"({field(r'^players\s*:.*?,\s*(\d+)\s+bots')} bots) "
        f"state={field(r'^Game State:\s*(\d+\s*\([^)]+\))')}"
    )


def _console(name: str, *command: str) -> str:
    return _podman("exec", name, "console", *command).replace("\r", "")


def require_idle(
    name: str = CONTAINER, *, podman: Any = _podman, console: Any = _console
) -> str:
    """Allow a stopped or empty, hibernating server. Anything unclear is an error."""
    if name not in podman("ps", "--format", "{{.Names}}").split():
        return "Server is stopped"
    players = re.search(
        r"^players\s*:\s*(\d+)\s+humans,\s*(\d+)\s+bots(.*)$",
        console(name, "status"),
        re.MULTILINE,
    )
    if not players:
        raise StatusError("Could not read server occupancy")
    humans, bots, detail = int(players[1]), int(players[2]), players[3]
    if humans or bots or "(hibernating)" not in detail:
        raise StatusError(
            f"Server is in use: {humans} humans, {bots} bots, "
            f"{'hibernating' if '(hibernating)' in detail else 'not hibernating'}"
        )
    return "Server is empty and hibernating"


def probe(
    password_path: Path = PASSWORD,
    *,
    podman: Any = _podman,
    console: Any = _console,
) -> str:
    try:
        running = inspect("{{.State.Running}}", podman=podman) == "true"
    except StatusError:
        running = False
    if not running:
        raise StatusError("Server stopped. Check podman logs glutenic-brawl")
    line = describe_console(console(CONTAINER, "status"))
    password = password_path.read_text().strip() if password_path.is_file() else ""
    found = re.search(r"^sv_password = ?(\S*)", console(CONTAINER, "sv_password"))
    if not found or found[1] != password:
        raise StatusError("Server password does not match .local/password")
    return f"{line}; {'password set' if password else 'no password'}"


def main() -> int:
    try:
        print(require_idle() if sys.argv[1:] == ["--require-idle"] else probe())
    except (StatusError, OSError) as exc:
        print(f"status: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
