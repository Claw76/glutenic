"""Compare the pins in compat.json with the public Deadlock build and Deadworks release.

Exits 0 when both pins are current, 1 when one is outdated and 2 when a check failed.
It only reports. Raise a pin by hand, after the tests in the real game pass.
"""

from __future__ import annotations

import re
import sys
import urllib.request
from collections.abc import Callable
from typing import Any

from compat import load_compat

# (final URL after redirects, body)
Page = tuple[str, str]

STEAM_INF = (
    "https://raw.githubusercontent.com/SteamDatabase/GameTracking-Deadlock/master"
    "/game/citadel/steam.inf"
)
# Redirects to the newest full release. Unlike the API, it has no strict rate limit.
LATEST_RELEASE = "https://github.com/Deadworks-net/deadworks/releases/latest"


def parse_build(page: Page) -> int:
    match = re.search(r"^ClientVersion=(\d+)\s*$", page[1], re.MULTILINE)
    if match is None:
        raise ValueError("steam.inf has no ClientVersion")
    return int(match[1])


def parse_release(page: Page) -> str:
    match = re.search(r"/releases/tag/(v\d[\w.-]*)$", page[0])
    if match is None:
        raise ValueError("no release tag in the redirect")
    return match[1]


def fetch(url: str) -> Page:
    with urllib.request.urlopen(url, timeout=20) as response:
        return response.geturl(), response.read().decode("utf-8", "replace")


CHECKS: tuple[tuple[str, str, str, Callable[[Page], object]], ...] = (
    ("Deadlock build", "deadlock_build", STEAM_INF, parse_build),
    ("Deadworks", "deadworks_version", LATEST_RELEASE, parse_release),
)


def check(compat: dict[str, Any], fetch: Callable[[str], Page] = fetch) -> tuple[int, list[str]]:
    """The exit code and one line for each pin. A failed check outweighs an outdated pin."""
    code, lines = 0, []
    for name, key, url, parse in CHECKS:
        try:
            pinned, latest = compat[key], parse(fetch(url))
        # OSError includes URLError, HTTPError and timeouts.
        except (OSError, ValueError, KeyError) as exc:
            code = 2
            lines.append(f"{name}: check failed: {type(exc).__name__}: {exc}")
            continue
        if pinned == latest:
            lines.append(f"{name}: {pinned} is current")
        else:
            code = max(code, 1)
            lines.append(f"{name}: pinned {pinned}, latest {latest}")
    return code, lines


def main() -> int:
    try:
        compat = load_compat()
    except (OSError, ValueError) as exc:
        print(f"Cannot read compat.json: {exc}")
        return 2
    code, lines = check(compat)
    print("\n".join(lines))
    return code


if __name__ == "__main__":
    sys.exit(main())
