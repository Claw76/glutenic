var GLUTENIC_TILE_ID = "Option_GlutenicReconnect";
    function injectGlutenicReconnectTile(container) {
        if (!container) return;
        try {
            if (container.FindChildTraverse && container.FindChildTraverse(GLUTENIC_TILE_ID)) return;
            var btn = $.CreatePanel("Button", container, GLUTENIC_TILE_ID);
            btn.AddClass("playoption");
            btn.AddClass("smallButton");
            btn.hittestchildren = false;
            btn.SetPanelEvent("onactivate", function () {
                $.Msg("exec glutenic_reconnect.cfg");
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
            $.Msg("injected Glutenic reconnect tile");
        } catch (e) {
            $.Msg("Glutenic reconnect tile error: ", String(e));
        }
    }
