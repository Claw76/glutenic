"""Patch our lobby, shop and reconnect hooks into the pinned Deadworks client scripts.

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
COMPAT = load_compat()
BOOTSTRAP_URL = "https://api.deadworks.net/api/bootstrap/v/{}.vpk.bz2"
BOOTSTRAP_SCRIPT = "panorama/scripts/dw_bootstrap.vjs_c"
BROWSER_SCRIPT = "panorama/scripts/dw_serverbrowser.vjs_c"
# CitadelEscapeMenuChangeHero is panel-scoped on CitadelHudEscapeMenu, so
# dispatching without targeting that panel is silently dropped. Walk the
# HUD root for CitadelHudEscapeMenu and dispatch directly to it, falling
# back to the zero-flag client concommand citadel_open_hero_selection.
HERO_PICKER = b"""if (panelId === "sb_custom_lobby" && op === "r" && rawAfterOp === "open_picker") {
            var topRoot = FindHudRoot();
            while (topRoot && topRoot.GetParent && topRoot.GetParent()) topRoot = topRoot.GetParent();
            var esc = (function findType(n, d) {
                if (!n || d > 10) return null;
                if (n.paneltype === "CitadelHudEscapeMenu") return n;
                var c = n.GetChildCount ? n.GetChildCount() : 0;
                for (var i = 0; i < c; i++) {
                    var r = findType(n.GetChild(i), d + 1);
                    if (r) return r;
                }
                return null;
            })(topRoot, 0);
            var opened = false;
            if (esc) {
                try {
                    $.Msg(DW_TAG, " open_picker -> CitadelEscapeMenuChangeHero on ", esc.id || esc.paneltype);
                    $.DispatchEvent("CitadelEscapeMenuChangeHero", esc);
                    opened = true;
                } catch (e) {
                    $.Msg(DW_TAG, " open_picker escape dispatch error: ", e);
                }
            }
            if (!opened) {
                try {
                    $.Msg(DW_TAG, " open_picker -> fallback citadel_open_hero_selection");
                    $.DispatchEvent("CitadelConCommand", "citadel_open_hero_selection");
                } catch (e) {
                    $.Msg(DW_TAG, " open_picker fallback error: ", e);
                }
            }
            return;
        }
        """

# Native draft cards only check the Enhanced bit, so Corrupted cards show no frame
# during the roll. The server sends the local team variant to the layout-less
# sb_draft_variants panel, which overlays the frame on the item icons.
DRAFT_VISUALS = b"""    // Glutenic corrupted draft-card overlay. Native draft cards only expose the
    // Enhanced bit; decorate Corrupted cards from the server variant state.
    var GLTN_DRAFT_VARIANT = "";
    var GLTN_DRAFT_OVERLAY_ID = "GlutenicCorruptedSwirl";
    var GLTN_DRAFT_FRAME = 'url("s2r://panorama/images/shop/corrupted_items/item_frame_corrupted_psd.vtex")';
    var GLTN_DRAFT_ICON_IDS = ["Item", "BonusItem1", "BonusItem2"];
    var GLTN_DRAFT_HAD_OVERLAYS = false;

    function GlutenicIsDraftOption(node) {
        if (!node) return false;
        try {
            if (node.paneltype === "CitadelItemDraftOption") return true;
        } catch (e) {}
        try {
            if (node.HasClass && node.HasClass("DraftOption")) return true;
        } catch (e) {}
        try {
            if (node.id && String(node.id).indexOf("DraftOption") === 0) return true;
        } catch (e) {}
        return false;
    }

    function GlutenicCollectDraftOptions(node, depth, out) {
        if (!node || depth > 4) return;
        if (GlutenicIsDraftOption(node)) { out.push(node); return; }
        try {
            var n = node.GetChildCount();
            for (var i = 0; i < n; i++) GlutenicCollectDraftOptions(node.GetChild(i), depth + 1, out);
        } catch (e) {}
    }

    function GlutenicFindDraftOptions() {
        var root = null;
        try { root = FindHudRoot(); } catch (e) { return []; }
        if (!root) return [];
        var container = null;
        try { container = root.FindChildTraverse("OptionsContainer"); } catch (e) {}
        if (!container) {
            try { container = FindByIdRecursive(root, "OptionsContainer", 0); } catch (e) {}
        }
        var out = [];
        if (container) {
            GlutenicCollectDraftOptions(container, 0, out);
            return out;
        }
        for (var k = 1; k <= 3; k++) {
            var card = null;
            try { card = root.FindChildTraverse("DraftOption" + k); } catch (e) {}
            if (card) out.push(card);
        }
        return out;
    }

    function GlutenicSetDraftOverlay(card, corrupted) {
        for (var i = 0; i < GLTN_DRAFT_ICON_IDS.length; i++) {
            var icon = null;
            try { icon = card.FindChildTraverse(GLTN_DRAFT_ICON_IDS[i]); } catch (e) {}
            if (!icon) continue;
            var overlay = null;
            try { overlay = icon.FindChildTraverse(GLTN_DRAFT_OVERLAY_ID); } catch (e) {}
            if (corrupted) {
                if (overlay) continue;
                try {
                    overlay = $.CreatePanel("Panel", icon, GLTN_DRAFT_OVERLAY_ID);
                    overlay.style.width = "100%";
                    overlay.style.height = "100%";
                    overlay.style.backgroundImage = GLTN_DRAFT_FRAME;
                    try { overlay.style.backgroundSize = "100% 100%"; } catch (e) {}
                    try { overlay.style.backgroundRepeat = "no-repeat"; } catch (e) {}
                    try { overlay.style.pointerEvents = "none"; } catch (e) {}
                    GLTN_DRAFT_HAD_OVERLAYS = true;
                } catch (e) {
                    try { if (overlay) overlay.DeleteAsync(0); } catch (e2) {}
                }
            } else if (overlay) {
                try { overlay.DeleteAsync(0); } catch (e) {}
            }
        }
    }

    function GlutenicApplyDraftVisuals() {
        var corrupted = GLTN_DRAFT_VARIANT === "corrupted";
        if (!corrupted && !GLTN_DRAFT_HAD_OVERLAYS) return;
        var cards = GlutenicFindDraftOptions();
        for (var i = 0; i < cards.length; i++) GlutenicSetDraftOverlay(cards[i], corrupted);
        if (!corrupted) GLTN_DRAFT_HAD_OVERLAYS = false;
    }

    DW.registerPanel({
        id: "sb_draft_variants",
        render: function (panel, state, changed) {
            GLTN_DRAFT_VARIANT = (state && state.variant) ? String(state.variant) : "";
            try { GlutenicApplyDraftVisuals(); } catch (e) {}
        },
        onDestroy: function () {
            GLTN_DRAFT_VARIANT = "";
            try { GlutenicApplyDraftVisuals(); } catch (e) {}
        }
    });

    function PollDraftVisuals() {
        try { GlutenicApplyDraftVisuals(); } catch (e) {}
        $.Schedule(0.2, PollDraftVisuals);
    }

    $.Schedule(0.25, PollDraftVisuals);
"""

# Play-page tile that runs `exec glutenic_reconnect.cfg` via CitadelConCommand.
RECONNECT_TILE = b"""var GLUTENIC_TILE_ID = "Option_GlutenicReconnect";
    function injectGlutenicReconnectTile(container) {
        if (!container) return;
        try {
            if (container.FindChildTraverse && container.FindChildTraverse(GLUTENIC_TILE_ID)) return;
            var btn = $.CreatePanel("Button", container, GLUTENIC_TILE_ID);
            btn.AddClass("playoption");
            btn.AddClass("smallButton");
            btn.hittestchildren = false;
            btn.SetPanelEvent("onactivate", function () {
                Msg("exec glutenic_reconnect.cfg");
                $.DispatchEvent("CitadelConCommand", "exec glutenic_reconnect.cfg");
            });
            var bg = $.CreatePanel("Panel", btn, "GLTN_CardBg");
            bg.AddClass("backgroundImg");
            bg.style.backgroundImage = "none";
            bg.style.backgroundColor = "#203932";
            var art = $.CreatePanel("Panel", btn, "GLTN_CardArt");
            art.AddClass("playImage");
            // Build 6913 heroes.vdata maps hero_viper to the kali card.
            art.style.backgroundImage = "url('s2r://panorama/images/heroes/kali_card_psd.vtex')";
            art.style.backgroundSize = "cover";
            art.style.backgroundPosition = "center top";
            var textArea = $.CreatePanel("Panel", btn, "");
            textArea.AddClass("TextArea");
            var titleArea = $.CreatePanel("Panel", textArea, "GLTN_TitleBar");
            titleArea.AddClass("TitleArea");
            $.CreatePanel("Panel", titleArea, "").AddClass("titleBG");
            var titleLbl = $.CreatePanel("Label", titleArea, "GLTN_Title");
            titleLbl.text = "Reconnect Glutenic";
            titleLbl.AddClass("playoptionLabel");
            titleLbl.style.textAlign = "center";
            var descArea = $.CreatePanel("Panel", textArea, "GLTN_Description");
            descArea.AddClass("DescArea");
            $.CreatePanel("Panel", descArea, "").AddClass("titleBG");
            var descLbl = $.CreatePanel("Label", descArea, "");
            descLbl.text = "Rejoin your last Glutenic server";
            descLbl.AddClass("playModeDesc");
            Msg("injected Glutenic reconnect tile");
        } catch (e) {
            Msg("Glutenic reconnect tile error: ", String(e));
        }
    }

    """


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
    shop = (ROOT / "scripts/lootbox_shop.js").read_bytes()
    return patch_script(
        resource,
        [
            (HERO_PICKER, b'if (op === "b") {', b""),
            # Other panels can need reassertion across pawn respawns. The lobby
            # already acquires on open and releases on destroy.
            (
                b"!_cursorClaims.sb_custom_lobby && ",
                b"_cursorApplied && _pollTick % CURSOR_REASSERT_TICKS === 0)",
                b"",
            ),
            (
                shop + b"\n" + DRAFT_VISUALS,
                b"    $.Schedule(0.5, PollSubtitles);\n})();\n",
                b"",
            ),
        ],
    )


def patch_browser(resource: bytes) -> bytes:
    return patch_script(
        resource,
        [
            (RECONNECT_TILE, b"function bindTile(attempt) {", b""),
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
    tests/check_bootstrap.py passes with it.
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
