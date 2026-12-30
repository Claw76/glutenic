    // Transport only. Build directly in CitadelHudHeroShop so the engine owns
    // shop visibility, keyboard shortcuts, cancel handling and cursor lifetime.
    var lootbox = null;
    var lootboxGeneration = 0;
    var lootboxEnabled = false;
    var lootboxChannel = "sb_lootbox_native";
    var cream = "#fff1d2", mint = "#8ff1bc", muted = "#b5b8aa";
    var categories = ["Weapon", "Vitality", "Spirit"];
    var accents = ["#ffc377", "#a4db78", "#d0a6ff"];

    function shopPanel(parent, type, id, styles) {
        var p = $.CreatePanel(type, parent, id);
        for (var key in styles) p.style[key] = styles[key];
        return p;
    }

    function shopLabel(parent, text, size, color, width) {
        var p = shopPanel(parent, "Label", "", {
            fontSize: size + "px", fontWeight: "bold", color: color,
            verticalAlign: "center", width: width || "fit-children"
        });
        p.hittest = false;
        p.text = text;
        return p;
    }

    function shopRow(parent, height) {
        return shopPanel(parent, "Panel", "", {
            flowChildren: "right", width: "100%", height: height + "px"
        });
    }

    function shopButton(parent, id, text, width, color, action) {
        var p = shopPanel(parent, "Button", id, {
            width: width + "px", height: "42px", verticalAlign: "center",
            marginRight: "8px",
            borderRadius: "3px"
        });
        var label = shopLabel(p, text, 17, muted);
        label.style.horizontalAlign = "center";
        function enable(value) {
            p.enabled = !!value;
            p.style.backgroundColor = value ? color : "#343a36";
            label.style.color = value ? "#152321" : muted;
        }
        enable(action);
        if (action) {
            p.SetPanelEvent("onactivate", function () { if (p.enabled) action(); });
            p.SetPanelEvent("onmouseover", function () { p.style.brightness = "1.25"; });
            p.SetPanelEvent("onmouseout", function () { p.style.brightness = "1"; });
        }
        return enable;
    }

    function shopBoxes(parent, boxes, s) {
        shopLabel(parent, "DRAW ONE ITEM", 19, muted);
        for (var tier = 1; tier <= 5; tier++) {
            var group = boxes.filter(function (b) { return b.tier === tier; });
            if (!group.length) continue;
            var row = shopRow(parent, 90);
            shopLabel(row, "TIER " + tier, 23, cream, "102px");
            shopLabel(row, group[0].cost + " souls", 19, mint, "116px");
            group.forEach(function (b) {
                var name = b.type === null ? "Any type" : categories[b.type];
                var caption = b.reason || b.count + " items";
                var enable = shopButton(row, "Draw" + tier + name.replace(" ", ""),
                    name + "  ·  " + caption, b.type === null ? 576 : 187,
                    accents[b.type] || cream, function () {
                        if (b.type === null) DW.send(lootboxChannel, "buy", b.tier);
                        else DW.send(lootboxChannel, "buy", b.tier, b.type);
                    });
                s.refresh.push(function (view) { enable(!b.reason && b.count > 0 && view.souls >= b.cost); });
            });
        }
        shopLabel(parent, "Take your draw, reroll once for half price, or decline for a 50% refund.", 18, muted);
    }

    function shopOffer(parent, o, s) {
        var heading = shopRow(parent, 105);
        if (o.icon) {
            var image = shopPanel(heading, "Image", "", {
                width: "82px", height: "82px", marginRight: "18px", verticalAlign: "center"
            });
            image.SetImage(o.icon);
        }
        shopLabel(heading, o.name, 36, cream, "500px");
        shopLabel(heading, o.type + "  /  Tier " + o.tier, 21, accents[categories.indexOf(o.type)] || mint);
        if (o.description !== o.effects) shopLabel(parent, o.description, 21, cream, "800px");
        shopLabel(parent, o.effects, 18, muted, "800px");
        shopLabel(shopRow(parent, 64), "Spent " + o.spent + " souls   /   Decline costs " + o.net +
            " net" + (o.used ? "   /   Reroll fee " + o.reroll + " is non-refundable" : ""), 18, mint);
        var take = shopRow(parent, 60);
        if (o.slots === null) {
            shopButton(take, "Take", "Take item", 240, mint, function () { DW.send(lootboxChannel, "take"); });
        } else {
            shopLabel(take, o.slots.length ? "Take and imbue" : "No compatible ability", 22, cream, "220px");
            o.slots.forEach(function (n) {
                shopButton(take, "Imbue" + n, "Ability " + n, 125, mint,
                    function () { DW.send(lootboxChannel, "take", n); });
            });
        }
        var actions = shopRow(parent, 60);
        shopButton(actions, "Decline", "Decline   +" + o.refund, 220, cream,
            function () { DW.send(lootboxChannel, "decline"); });
        var reroll = shopButton(actions, "Reroll", o.used ? "Reroll used" : "Reroll   −" + o.reroll, 220, cream,
            function () { DW.send(lootboxChannel, "reroll"); });
        var reason = shopLabel(actions, "", 17, muted, "350px");
        s.refresh.push(function (view) {
            reroll(view.offer.canReroll);
            reason.text = view.offer.reason || "";
        });
    }

    function renderShop(view) {
        var s = lootbox;
        if (!s || !s.open) return;
        s.balance.text = view.souls + " SOULS";
        // Income ticks should not replace a button under the pointer.
        var o = view.offer;
        var key = JSON.stringify([view.owned, view.capacity, view.items, view.boxes,
            o && [o.name, o.icon, o.type, o.tier, o.description, o.effects, o.spent,
                o.net, o.used, o.reroll, o.refund, o.slots]]);
        if (s.key !== key) {
            rebuildShop(s, view);
            s.key = key;
        }
        s.status.text = view.status || view.pool + " pool";
        s.refresh.forEach(function (update) { update(view); });
    }

    function rebuildShop(s, view) {
        s.refresh = [];
        s.body.RemoveAndDeleteChildren();
        var row = shopRow(s.body, 595);
        var left = shopPanel(row, "Panel", "", { flowChildren: "down", width: "835px",
            height: "100%", padding: "12px 0px", overflow: "squish scroll" });
        if (view.offer) shopOffer(left, view.offer, s);
        else shopBoxes(left, view.boxes, s);
        var right = shopPanel(row, "Panel", "", { flowChildren: "down", width: "375px",
            height: "100%", padding: "10px", backgroundColor: "#ffffff08", overflow: "squish scroll" });
        shopLabel(right, "INVENTORY   " + view.owned + " / " + view.capacity, 21, cream);
        shopLabel(right, "Sell for half the box price", 17, muted);
        view.items.forEach(function (item) {
            var line = shopRow(right, 50);
            shopLabel(line, item.name, 17, cream, "210px");
            shopButton(line, "Sell_" + item.id, "Sell  +" + item.refund, 128, mint,
                function () { DW.send(lootboxChannel, "sell", item.id); });
        });
        s.status = shopLabel(s.body, "", 18, muted, "100%");
    }

    function exitShop() {
        if (!lootbox) return;
        $.DispatchEvent("CitadelExitUpgradeShop", lootbox.shop);
    }

    function unmountShop() {
        var s = lootbox;
        lootbox = null;
        if (!s) return;
        try { s.page.DeleteAsync(0); } catch (e) {}
        s.hidden.forEach(function (h) {
            try {
                h.panel.style.opacity = h.opacity;
                h.panel.visible = h.visible;
            } catch (e) {}
        });
    }

    function mountShop(shop, stock) {
        var s = lootbox = { shop: shop, stock: stock, hidden: [], open: false };
        // Build 6913: #Shop includes navigation, builds, search and item lists.
        // Leave the GlobalClassListener and the root's oncancel intact.
        [stock, shop.FindChildTraverse("EnterPurchasePrompt") ||
            FindByIdRecursive(shop, "EnterPurchasePrompt", 0)].forEach(function (p) {
            if (!p) return;
            s.hidden.push({ panel: p, visible: p.visible, opacity: p.style.opacity || "" });
            // Native refreshes can set visible between polls.
            p.style.opacity = "0";
            p.visible = false;
        });
        s.page = shopPanel(shop, "Panel", "LootboxStore", {
            width: "1260px", height: "780px", horizontalAlign: "center", verticalAlign: "center",
            backgroundColor: "#121c1bfa", padding: "18px 24px", flowChildren: "down",
            borderTop: "3px solid #8ff1bc"
        });
        var header = shopRow(s.page, 78);
        shopLabel(header, "LOOTBOXES", 40, cream, "805px");
        s.balance = shopLabel(header, "", 25, mint, "250px");
        shopButton(header, "CloseShop", "Close   ×", 140, cream, exitShop);
        s.body = shopPanel(s.page, "Panel", "", { flowChildren: "down", width: "100%", height: "660px" });
    }

    function pollShop(generation) {
        if (generation !== lootboxGeneration) return;
        try {
            if (lootbox && (!lootbox.shop.IsValid() || !lootbox.stock.IsValid() || !lootbox.page.IsValid()))
                unmountShop();
            if (!lootbox) {
                var root = FindHudRoot();
                var shop = root && (root.FindChildTraverse("CitadelHudHeroShop") ||
                    FindByIdRecursive(root, "CitadelHudHeroShop", 0));
                var stock = shop && (shop.FindChildTraverse("Shop") || FindByIdRecursive(shop, "Shop", 0));
                if (stock) mountShop(shop, stock);
            }
            var s = lootbox;
            if (s) {
                s.hidden.forEach(function (h) {
                    if (h.panel.IsValid() && h.panel.visible) h.panel.visible = false;
                });
                var open = s.shop.BHasClass ? s.shop.BHasClass("gShopOpen") : s.shop.HasClass("gShopOpen");
                if (s.open !== open) {
                    s.open = open;
                    s.key = null;
                    s.body.RemoveAndDeleteChildren();
                    s.balance.text = "";
                    if (open) shopLabel(s.body, "Loading shop…", 22, muted);
                    DW.send(lootboxChannel, open ? "open" : "close");
                }
            }
        } catch (e) {
            unmountShop();
            WarnThrottled("lootbox", "native shop unavailable: " + String(e));
        }
        $.Schedule(lootbox ? 0.1 : 0.5, function () { pollShop(generation); });
    }

    function stopShop() {
        lootboxEnabled = false;
        ++lootboxGeneration;
        unmountShop();
    }

    DW.registerPanel({
        id: lootboxChannel,
        render: function (panel, state) {
            if (state.enabled !== "1") stopShop();
            else if (!lootboxEnabled) {
                lootboxEnabled = true;
                pollShop(lootboxGeneration);
            }
        },
        onRaw: function (panel, payload) {
            if (payload === "close") exitShop();
            else if (payload === "open") {
                if (lootbox && !lootbox.open) $.DispatchEvent("CitadelConCommand", "open_item_shop");
            } else renderShop(JSON.parse(payload));
        },
        onDestroy: stopShop
    });
