if (panelId === "sb_custom_lobby" && op === "r" && rawAfterOp === "open_picker") {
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
