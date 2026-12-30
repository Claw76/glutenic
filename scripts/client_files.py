"""Patch our lobby, shop and reconnect hooks into the pinned Deadworks client scripts.

The JavaScript is next to the C# code that it belongs to, in server/plugin.
Writes them to .local/client-files, where the plugin build picks them up.
"""

import bz2
import hashlib
import struct
import urllib.request
from pathlib import Path

from compat import load_compat
from source2 import read_vpk

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "server/plugin"
COMPAT = load_compat()
BOOTSTRAP_URL = "https://api.deadworks.net/api/bootstrap/v/{}.vpk.bz2"
BOOTSTRAP_SCRIPT = "panorama/scripts/dw_bootstrap.vjs_c"
BROWSER_SCRIPT = "panorama/scripts/dw_serverbrowser.vjs_c"


def patch_script(resource: bytes, edits: list[tuple[bytes, bytes, bytes]]) -> bytes:
    """Insert code before and after anchors in a resource's plain JS DATA block.

    Every anchor must occur exactly once, so an upstream change fails the build.
    """
    offset, size = struct.unpack_from("<II", resource, 32)
    start = 32 + offset
    script = resource[start:]
    if (
        resource[28:32] != b"DATA"
        or len(script) != size
        or not script.startswith(b'"use strict";')
        or any(script.count(anchor) != 1 for _, anchor, _ in edits)
    ):
        raise SystemExit("Unsupported Deadworks bootstrap; review the script hooks")
    for before, anchor, after in edits:
        script = script.replace(anchor, before + anchor + after)
    header = bytearray(resource[:start])
    struct.pack_into("<I", header, 0, start + len(script))
    struct.pack_into("<I", header, 36, len(script))
    return bytes(header) + script


def patch_bootstrap(resource: bytes) -> bytes:
    # CitadelEscapeMenuChangeHero is panel-scoped on CitadelHudEscapeMenu, so
    # dispatching without targeting that panel is silently dropped. Walk the
    # HUD root for CitadelHudEscapeMenu and dispatch directly to it, falling
    # back to the zero-flag client concommand citadel_open_hero_selection.
    hero_picker = (PLUGIN / "Lobby/hero_picker.js").read_bytes()
    shop = (PLUGIN / "Modes/Lootboxes/shop.js").read_bytes()
    # Native draft cards only check the Enhanced bit, so Corrupted cards show no frame
    # during the roll. The server sends the local team variant to the layout-less
    # sb_draft_variants panel, which overlays the frame on the item icons.
    draft_cards = (PLUGIN / "Modes/StreetBrawl/draft_cards.js").read_bytes()
    return patch_script(
        resource,
        [
            (hero_picker + b"        ", b'if (op === "b") {', b""),
            # Other panels can need reassertion across pawn respawns. The lobby
            # already acquires on open and releases on destroy.
            (
                b"!_cursorClaims.sb_custom_lobby && ",
                b"_cursorApplied && _pollTick % CURSOR_REASSERT_TICKS === 0)",
                b"",
            ),
            (
                shop + b"\n" + draft_cards,
                b"    $.Schedule(0.5, PollSubtitles);\n})();\n",
                b"",
            ),
        ],
    )


def patch_browser(resource: bytes) -> bytes:
    # Play-page tile that runs `exec glutenic_reconnect.cfg` via CitadelConCommand.
    tile = (PLUGIN / "Join/reconnect_tile.js").read_bytes()
    return patch_script(
        resource,
        [
            (tile + b"\n    ", b"function bindTile(attempt) {", b""),
            (
                b"",
                b'Msg("bound server-browser tile");',
                b" injectGlutenicReconnectTile(btn.GetParent ? btn.GetParent() : null);",
            ),
            (
                b"",
                b'if (existing) { existing.SetPanelEvent("onactivate", openOverlay);',
                b" injectGlutenicReconnectTile(container);",
            ),
            (
                b"",
                b'Msg("injected fallback server-browser tile");',
                b" injectGlutenicReconnectTile(container);",
            ),
        ],
    )


def fetch(url: str) -> bytes:
    request = urllib.request.Request(
        url, headers={"User-Agent": "glutenic-client-files/1"}
    )
    with urllib.request.urlopen(request, timeout=60) as response:
        return response.read()


def fetch_bootstrap(directory: Path) -> Path:
    """Return the pinned Deadworks client-bootstrap VPK, downloading it if needed.

    Our hooks patch specific compiled scripts, so only the pinned version is used, also
    after Deadworks releases a newer one. Update compat.json only after
    scripts/tests/check_bootstrap.py passes with it.
    """
    pin = (COMPAT["bootstrap_version"], COMPAT["bootstrap_sha256"])
    path = directory / f"dw_bootstrap_v{pin[0]}.vpk"
    if path.is_file() and hashlib.sha256(path.read_bytes()).hexdigest() == pin[1]:
        return path
    raw = bz2.decompress(fetch(BOOTSTRAP_URL.format(pin[0])))
    if hashlib.sha256(raw).hexdigest() != pin[1]:
        raise SystemExit("Downloaded bootstrap does not match its SHA-256 pin")
    staged = path.with_suffix(".tmp")
    staged.write_bytes(raw)
    return staged.replace(path)


def main() -> None:
    directory = ROOT / ".local/client-mod"
    directory.mkdir(parents=True, exist_ok=True)
    scripts = read_vpk(fetch_bootstrap(directory), BOOTSTRAP_SCRIPT, BROWSER_SCRIPT)
    patched = {
        BOOTSTRAP_SCRIPT: patch_bootstrap(scripts[BOOTSTRAP_SCRIPT]),
        BROWSER_SCRIPT: patch_browser(scripts[BROWSER_SCRIPT]),
    }
    for name, data in patched.items():
        path = ROOT / ".local/client-files" / name
        path.parent.mkdir(parents=True, exist_ok=True)
        # Keep the timestamp of unchanged files, so the plugin is not rebuilt.
        if not path.is_file() or path.read_bytes() != data:
            path.write_bytes(data)


if __name__ == "__main__":
    main()
