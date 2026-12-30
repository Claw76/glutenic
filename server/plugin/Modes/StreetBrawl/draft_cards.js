    // Glutenic corrupted draft-card overlay. Native draft cards only expose the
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
