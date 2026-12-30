"""Patch our lobby, shop and reconnect hooks into the pinned Deadworks client scripts.

The JavaScript is next to the C# code that it belongs to, in server/plugin.
Writes them to .local/client-files, where the plugin build picks them up.
"""

import bz2
import hashlib
import http.client
import io
import json
import os
import struct
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
from collections.abc import Callable
from pathlib import Path

from compat import load_compat
from source2 import read_vpk

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "server/plugin"
COMPAT = load_compat()
MANIFEST_URL = "https://api.deadworks.net/api/bootstrap"
BOOTSTRAP_URL = "https://api.deadworks.net/api/bootstrap/v/{}.vpk.bz2"
BOOTSTRAP_SCRIPT = "panorama/scripts/dw_bootstrap.vjs_c"
BROWSER_SCRIPT = "panorama/scripts/dw_serverbrowser.vjs_c"
MAX_MANIFEST_BYTES = 16 * 1024
MAX_COMPRESSED_BYTES = 16 * 1024 * 1024
MAX_VPK_BYTES = 64 * 1024 * 1024
RETRYABLE_HTTP = frozenset({408, 425, 429, 500, 502, 503, 504})


class BootstrapError(Exception):
    """The pinned Deadworks client bootstrap could not be obtained or verified."""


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


def fetch(
    url: str,
    limit: int,
    *,
    attempts: int = 3,
    opener: Callable[..., object] | None = None,
    sleep: Callable[[float], None] | None = None,
) -> bytes:
    """Download at most limit bytes, retrying transient HTTP and network errors."""
    request = urllib.request.Request(
        url, headers={"User-Agent": "glutenic-client-files/1"}
    )
    if opener is None:
        opener = urllib.request.urlopen
    if sleep is None:
        sleep = time.sleep
    last_error: Exception | None = None
    for attempt in range(1, attempts + 1):
        try:
            with opener(request, timeout=30) as response:
                data = response.read(limit + 1)
                if len(data) > limit:
                    raise BootstrapError(f"{url}: response exceeds {limit} bytes")
                return data
        except urllib.error.HTTPError as error:
            last_error = error
            failure = f"HTTP {error.code} {error.reason}".strip()
            retry = error.code in RETRYABLE_HTTP
            try:
                error.close()
            except OSError:
                pass
        except (
            http.client.HTTPException,
            OSError,
            TimeoutError,
            urllib.error.URLError,
        ) as error:
            last_error = error
            failure = f"network error: {getattr(error, 'reason', error)}"
            retry = True
        if not retry or attempt == attempts:
            raise BootstrapError(f"{url}: {failure}") from last_error
        sleep(attempt)
    raise AssertionError("unreachable")


def manifest_download_url(
    version: int,
    expected_sha256: str,
    *,
    opener: Callable[..., object] | None = None,
    sleep: Callable[[float], None] | None = None,
) -> str | None:
    """Return the official download URL when the published manifest matches our pin."""
    raw = fetch(MANIFEST_URL, MAX_MANIFEST_BYTES, opener=opener, sleep=sleep)
    try:
        manifest = json.loads(raw)
    except (UnicodeDecodeError, ValueError) as error:
        raise BootstrapError(
            f"bootstrap manifest is not valid JSON: {error}"
        ) from error
    if not isinstance(manifest, dict):
        raise BootstrapError("bootstrap manifest is not a JSON object")
    if manifest.get("version") != version:
        return None
    if str(manifest.get("sha256", "")).lower() != expected_sha256.lower():
        raise BootstrapError(
            "bootstrap manifest SHA-256 does not match the compat.json pin"
        )
    url = manifest.get("download_url")
    if not isinstance(url, str):
        raise BootstrapError("bootstrap manifest has no download_url")
    parsed = urllib.parse.urlsplit(url)
    if (
        parsed.scheme != "https"
        or not parsed.hostname
        or parsed.username is not None
        or parsed.password is not None
    ):
        raise BootstrapError(f"bootstrap manifest has an unsafe download_url: {url!r}")
    return url


def candidate_urls(
    version: int,
    expected_sha256: str,
    *,
    opener: Callable[..., object] | None = None,
    sleep: Callable[[float], None] | None = None,
) -> tuple[list[str], str | None]:
    """Prefer the manifest's download_url, falling back to the documented versioned URL."""
    urls: list[str] = []
    manifest_error: str | None = None
    try:
        url = manifest_download_url(
            version, expected_sha256, opener=opener, sleep=sleep
        )
        if url is not None:
            urls.append(url)
    except BootstrapError as error:
        manifest_error = f"manifest: {error}"
    urls.append(BOOTSTRAP_URL.format(version))
    return list(dict.fromkeys(urls)), manifest_error


def decompress_bootstrap(data: bytes) -> bytes:
    try:
        with bz2.BZ2File(io.BytesIO(data)) as stream:
            raw = stream.read(MAX_VPK_BYTES + 1)
    except (EOFError, OSError) as error:
        raise BootstrapError(f"bootstrap is not valid bzip2: {error}") from error
    if len(raw) > MAX_VPK_BYTES:
        raise BootstrapError(f"bootstrap exceeds {MAX_VPK_BYTES} bytes")
    return raw


def fetch_bootstrap(
    directory: Path,
    *,
    compat: dict | None = None,
    opener: Callable[..., object] | None = None,
    sleep: Callable[[float], None] | None = None,
) -> Path:
    """Return the pinned Deadworks client-bootstrap VPK, downloading it if needed.

    Our hooks patch specific compiled scripts, so only the pinned version is used, also
    after Deadworks releases a newer one. Update compat.json only after
    scripts/tests/check_bootstrap.py passes with it.
    """
    compat = COMPAT if compat is None else compat
    version = int(compat["bootstrap_version"])
    expected = str(compat["bootstrap_sha256"])
    path = directory / f"dw_bootstrap_v{version}.vpk"
    if path.is_file() and hashlib.sha256(path.read_bytes()).hexdigest() == expected:
        return path

    urls, manifest_error = candidate_urls(version, expected, opener=opener, sleep=sleep)
    failures = [manifest_error] if manifest_error else []
    raw: bytes | None = None
    for url in urls:
        try:
            compressed = fetch(url, MAX_COMPRESSED_BYTES, opener=opener, sleep=sleep)
            candidate = decompress_bootstrap(compressed)
            if hashlib.sha256(candidate).hexdigest() != expected:
                raise BootstrapError(
                    f"{url}: SHA-256 does not match the compat.json pin"
                )
            raw = candidate
            break
        except BootstrapError as error:
            failures.append(str(error))
    if raw is None:
        raise BootstrapError(
            f"could not download bootstrap v{version}: " + "; ".join(failures)
        )

    directory.mkdir(parents=True, exist_ok=True)
    fd, temporary = tempfile.mkstemp(
        dir=directory, prefix=f"{path.name}.", suffix=".tmp"
    )
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(raw)
        os.replace(temporary, path)
    except BaseException:
        Path(temporary).unlink(missing_ok=True)
        raise
    return path


def main() -> None:
    directory = ROOT / ".local/client-mod"
    try:
        bootstrap = fetch_bootstrap(directory)
    except BootstrapError as error:
        raise SystemExit(f"client_files: {error}") from error
    scripts = read_vpk(bootstrap, BOOTSTRAP_SCRIPT, BROWSER_SCRIPT)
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
