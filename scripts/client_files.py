"""Compile the pinned Deadworks client files and patch our lobby, shop and reconnect hooks in.

The source comes from the Deadworks repository and is compiled by Valve's ResourceCompiler in
a pinned container without network access. The JavaScript of our hooks is next to the C# code
that it belongs to, in server/plugin. Everything goes to .local/client-files, where the plugin
build picks it up.
"""

import hashlib
import json
import shutil
import struct
import subprocess
import tempfile
from pathlib import Path

from compat import load_compat

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "server/plugin"
REPOSITORY = "https://github.com/Deadworks-net/deadworks.git"
BOOTSTRAP_SCRIPT = "panorama/scripts/dw_bootstrap.vjs_c"
BROWSER_SCRIPT = "panorama/scripts/dw_serverbrowser.vjs_c"
# Deadworks' layouts are Valve's with a script added, so we must not ship them.
# ClientContent.cs adds the scripts to the host's own copy instead.
# Folder, type of the source and type of the result.
SOURCES = (
    ("panorama/scripts", ".js", ".vjs_c"),
    ("panorama/images", ".vtex", ".vtex_c"),
)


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
                b'btn.SetPanelEvent("onactivate", openOverlay);\n            styleTile();',
                b"\n            injectGlutenicReconnectTile(btn.GetParent ? btn.GetParent() : null);",
            ),
            (
                b"",
                b'if (existing) { existing.SetPanelEvent("onactivate", openOverlay);',
                b" injectGlutenicReconnectTile(container);",
            ),
            (
                b"",
                (
                    b'        var btn = $.CreatePanel("Button", container, TILE_ID);\n'
                    b'        btn.AddClass("playoption"); btn.AddClass("smallButton");\n'
                    b'        btn.SetPanelEvent("onactivate", openOverlay);'
                ),
                b"\n        injectGlutenicReconnectTile(container);",
            ),
        ],
    )


def run(*command: str | Path, cwd: Path | None = None) -> None:
    subprocess.run(command, cwd=cwd, check=True)


def fetch_source(commit: str, folder: Path) -> Path:
    """Check out the client files of a Deadworks commit. Git verifies the content."""
    run("git", "init", "-q", folder)
    run("git", "config", "core.autocrlf", "false", cwd=folder)
    run("git", "fetch", "-q", "--depth=1", REPOSITORY, commit, cwd=folder)
    run("git", "checkout", "-q", commit, "--", "client-bootstrap", cwd=folder)
    return folder / "client-bootstrap"


def compile_source(image: str, source: Path, out: Path) -> None:
    out.mkdir()
    run(
        "podman", "run", "--rm", "--network=none",
        "-v", f"{source}:/in:ro,Z", "-v", f"{out}:/out:Z", image, "compile",
    )  # fmt: skip


def select_sources(source: Path, target: Path) -> set[str]:
    """Copy the files we compile and return the names that must come out."""
    expected = set()
    for folder, suffix, compiled in SOURCES:
        shutil.copytree(source / folder, target / folder)
        expected |= {
            path.relative_to(target).as_posix().removesuffix(suffix) + compiled
            for path in (target / folder).rglob(f"*{suffix}")
        }
    return expected


def build(compat: dict, cache: Path) -> Path:
    """Return a folder with the compiled files of the pinned commit, building it if needed."""
    pins = json.dumps([compat["deadworks_commit"], compat["s2tool_image"], SOURCES])
    finished = cache / hashlib.sha256(pins.encode()).hexdigest()[:16]
    if finished.is_dir():
        return finished
    cache.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=cache) as temporary:
        work = Path(temporary)
        source = fetch_source(compat["deadworks_commit"], work / "source")
        expected = select_sources(source, work / "in")
        compile_source(compat["s2tool_image"], work / "in", work / "out")
        compiled = work / "out/panorama"
        found = {path.relative_to(work / "out").as_posix() for path in compiled.rglob("*") if path.is_file()}
        if not expected or found != expected:
            raise SystemExit(f"client_files: unexpected compiler output: {sorted(found ^ expected)[:5]}")
        # Renamed last, so that a stopped build is not taken for a finished one.
        result = work / "result"
        result.mkdir()
        compiled.rename(result / "panorama")
        result.rename(finished)
    return finished


def write_files(files: dict[str, bytes], target: Path) -> None:
    """Make a folder contain exactly these files."""
    for path in target.rglob("*"):
        if path.is_file() and path.relative_to(target).as_posix() not in files:
            path.unlink()
    for name, data in files.items():
        path = target / name
        path.parent.mkdir(parents=True, exist_ok=True)
        # Keep the timestamp of unchanged files, so the plugin is not rebuilt.
        if not path.is_file() or path.read_bytes() != data:
            path.write_bytes(data)


def main() -> None:
    try:
        compiled = build(load_compat(), ROOT / ".local/client-build")
    except (OSError, subprocess.CalledProcessError) as error:
        raise SystemExit(f"client_files: {error}") from error
    files = {
        path.relative_to(compiled).as_posix(): path.read_bytes()
        for path in sorted(compiled.rglob("*"))
        if path.is_file()
    }
    files[BOOTSTRAP_SCRIPT] = patch_bootstrap(files[BOOTSTRAP_SCRIPT])
    files[BROWSER_SCRIPT] = patch_browser(files[BROWSER_SCRIPT])
    write_files(files, ROOT / ".local/client-files")


if __name__ == "__main__":
    main()
