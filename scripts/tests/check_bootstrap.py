"""Run the patched client scripts in Node. mise run check-client writes them first."""

import struct
import subprocess
from pathlib import Path

SCRIPTS = Path(__file__).resolve().parents[2] / ".local/client-files/panorama/scripts"

PRELUDE = r"""
const vm = require("node:vm");
const assert = require("node:assert/strict");
let script = require("node:fs").readFileSync(0, "utf8");

function makePanel(type, parent, id) {
    const children = [];
    const panel = {
        paneltype: type,
        id: id || "",
        style: {},
        classes: [],
        _children: children,
        IsValid: () => true,
        AddClass: c => panel.classes.push(c),
        SetPanelEvent: (name, fn) => { panel[name] = fn; },
        RemoveAndDeleteChildren: () => { children.length = 0; },
        SetImage: src => { panel.src = src; },
        GetParent: () => parent,
        GetChildCount: () => children.length,
        GetChild: i => children[i],
        GetAttributeString: (key, fallback) => panel["attr_" + key] ?? fallback,
        SetAttributeString: (key, value) => { panel["attr_" + key] = String(value); },
        FindChildTraverse: target => {
            for (const c of children) {
                const found = c.id === target ? c : c.FindChildTraverse(target);
                if (found) return found;
            }
            return null;
        },
        DeleteAsync: () => {
            const siblings = parent ? parent._children : [];
            if (siblings.includes(panel)) siblings.splice(siblings.indexOf(panel), 1);
        },
    };
    if (parent) parent._children.push(panel);
    return panel;
}
"""


def run(name: str, test: str) -> None:
    """Run shipped script code in Node with the Panorama calls recorded."""
    resource = (SCRIPTS / f"{name}.vjs_c").read_bytes()
    offset, size = struct.unpack_from("<II", resource, 32)
    script = resource[32 + offset :]
    assert len(script) == size
    assert len(resource) == struct.unpack_from("<I", resource)[0]
    subprocess.run(["node", "-e", PRELUDE + test], input=script, check=True)


# The wire dispatcher and poll loop.
run(
    "dw_bootstrap",
    r"""
function boot(panel) {
    const events = [];
    const $ = {
        DispatchEvent: (...args) => events.push(args),
        Schedule() {}, Msg() {}, GetContextPanel: () => panel,
    };
    vm.runInNewContext(script.replace("$.Schedule(0.5, PollSubtitles);",
        "$.route = RouteMessage; $.poll = PollSubtitles;"), { $ });
    events.length = 0;
    return {
        events,
        $,
        send: (...args) => $.route(["sb_custom_lobby", ...args].join("\x1f")),
    };
}
{
    const b = boot(null);
    b.send("m", "1");
    for (let i = 0; i < 16; i++) b.$.poll();
    b.send("d");
    b.send("r", "open_picker");
    b.send("m", "1");
    assert.deepEqual(b.events, [
        ["CitadelConCommand", "hud_free_cursor 1"],
        ["CitadelConCommand", "hud_free_cursor -1"],
        // With no HUD panel tree in this VM, the picker falls back to the
        // zero-flag client command.
        ["CitadelConCommand", "citadel_open_hero_selection"],
        ["CitadelConCommand", "hud_free_cursor 1"],
    ]);
}
{
    const root = makePanel("Panel", null);
    const esc = makePanel("CitadelHudEscapeMenu", root, "escape-menu");
    const b = boot(root);
    b.send("r", "open_picker");
    assert.equal(b.events.length, 1);
    assert.equal(b.events[0][0], "CitadelEscapeMenuChangeHero");
    assert.equal(b.events[0][1], esc);
}
""",
)

# The draft-card frame overlay and the native Lootbox shop.
run(
    "dw_bootstrap",
    r"""
script = script
    .replace("$.Schedule(0.5, PollSubtitles);", "$.route = RouteMessage; $.poll = PollSubtitles;")
    .replace("$.Schedule(0.25, PollDraftVisuals);", "$.draftPoll = PollDraftVisuals;");
const root = makePanel("Panel", null, "HudRoot");
const container = makePanel("Panel", root, "OptionsContainer");
const card = makePanel("CitadelItemDraftOption", container, "DraftOption1");
const icons = ["Item", "BonusItem1", "BonusItem2"].map((id) => makePanel("Image", card, id));
const calls = [];
let tick;
const $ = {
    DispatchEvent(...args) { calls.push(args); },
    Schedule(delay, fn) { if (delay === 0.1) tick = fn; },
    Msg() {},
    GetContextPanel: () => root,
    CreatePanel: (type, parent, id) => makePanel(type, parent, id),
};
vm.runInNewContext(script, { $ });

function setVariant(variant) {
    $.route(["sb_draft_variants", "s", "variant", variant].join("\x1f"));
}

setVariant("corrupted");
$.draftPoll();
for (const icon of icons) {
    const overlay = icon.FindChildTraverse("GlutenicCorruptedSwirl");
    assert.ok(overlay, "corrupted variant must overlay every draft icon");
    assert.equal(overlay.style.width, "100%");
    assert.equal(overlay.style.height, "100%");
    assert.equal(overlay.style.backgroundSize, "100% 100%");
    assert.match(overlay.style.backgroundImage, /item_frame_corrupted_psd\.vtex/);
}
$.draftPoll();
assert.equal(
    icons[0]._children.filter((c) => c.id === "GlutenicCorruptedSwirl").length,
    1,
    "polling must not duplicate the overlay"
);

setVariant("vanilla");
$.draftPoll();
for (const icon of icons) {
    assert.equal(icon.FindChildTraverse("GlutenicCorruptedSwirl"), null);
}

setVariant("enhanced");
$.draftPoll();
assert.equal(icons[0].FindChildTraverse("GlutenicCorruptedSwirl"), null);

const shop = makePanel("CitadelHudHeroShop", root, "CitadelHudHeroShop");
const stock = makePanel("Panel", shop, "Shop");
const prompt = makePanel("Panel", shop, "EnterPurchasePrompt");
prompt.visible = false;
stock.visible = true;
let open = false;
shop.BHasClass = cls => cls === "gShopOpen" && open;
const mode = value => $.route(["sb_lootbox_native","s","enabled",value].join("\x1f"));
const raw = data => $.route(["sb_lootbox_native","r",JSON.stringify(data)].join("\x1f"));
const find = id => shop.FindChildTraverse(id);
const view = {souls: 1000, owned: 0, capacity: 9, pool: "Random", items: [],
    boxes: [{tier: 1, cost: 800, count: 15, type: null}, {tier: 2, cost: 1600, count: 8, type: 0}]};
calls.length = 0;
mode("1");
assert.equal(stock.visible, false, "hide entire shop before the first open");
assert.equal(find("LootboxStore").GetParent(), shop);
assert.equal(calls.length, 0);
open = true;
stock.visible = true; // Engine refresh must not restore the stock browser.
assert.equal(stock.style.opacity, "0");
tick();
assert.equal(stock.visible, false);
tick();
assert.deepEqual(calls, [["CitadelConCommand","dw_ui sb_lootbox_native|open"]]);
find("CloseShop").onactivate();
assert.deepEqual(calls.at(-1), ["CitadelExitUpgradeShop", shop]);
open = false;
tick();
assert.deepEqual(calls.at(-1), ["CitadelConCommand","dw_ui sb_lootbox_native|close"]);
raw(view);
assert.equal(find("Draw1Anytype"), null);
open = true;
tick();
raw(view);
const buy = find("Draw1Anytype");
const page = find("LootboxStore");
const sent = calls.length;
mode("1");
tick();
assert.equal(find("LootboxStore"), page, "duplicate enable must preserve the open page");
assert.equal(calls.length, sent, "duplicate enable must not reopen the shop");
assert.equal(find("Draw2Weapon").enabled, false);
raw({...view, souls: 1050});
assert.equal(find("Draw1Anytype"), buy);
raw({...view, souls: 1600});
assert.equal(find("Draw1Anytype"), buy);
assert.equal(find("Draw2Weapon").enabled, true);
buy.onactivate();
assert.equal(calls.at(-1)[1], "dw_ui sb_lootbox_native|buy|1");
const offer = {name:"Echo Shard", type:"Spirit", tier:4, slots:[1,3], canReroll:true,
    description:"Triggers on cast", effects:"Cooldown", spent:6400, refund:3200, net:3200, reroll:3200};
raw({...view, boxes:null, offer});
const imbue = find("Imbue3");
raw({...view, boxes:null, offer:{...offer, canReroll:false, reason:"Need 50 more souls."}});
raw({...view, boxes:null, offer:{...offer, canReroll:false, reason:"Need 45 more souls."}});
assert.equal(find("Imbue3"), imbue);
assert.equal(find("Reroll").enabled, false);
assert.equal(find("Take"), null);
assert.equal(find("Imbue2"), null);
find("Imbue3").onactivate();
assert.equal(calls.at(-1)[1], "dw_ui sb_lootbox_native|take|3");
raw({...view, boxes:null, offer:{...offer, slots:null}});
find("Take").onactivate();
assert.equal(calls.at(-1)[1], "dw_ui sb_lootbox_native|take");
open = false;
tick();
assert.equal(stock.visible, false);
assert.ok(!calls.some(c => String(c[1]).includes("hud_free_cursor")));
mode("0");
assert.equal(stock.style.opacity, "");
assert.equal(stock.visible, true);
assert.equal(prompt.visible, false);
assert.equal(find("LootboxStore"), null);
calls.length = 0;
tick();
assert.equal(calls.length, 0);
""",
)

# The Play-page reconnect tile.
run(
    "dw_serverbrowser",
    r"""
function runBrowser(setupTree) {
    const dispatched = [];
    const scheduled = [];
    const ctx = makePanel("Panel", null, "PlayPageRoot");
    setupTree(ctx);
    const $ = {
        DispatchEvent: (...args) => dispatched.push(args),
        Schedule: (_delay, fn) => scheduled.push(fn),
        Msg() {},
        GetContextPanel: () => ctx,
        CreatePanel: (type, parent, id) => makePanel(type, parent, id),
    };
    vm.runInNewContext(script, { $ });
    while (scheduled.length > 0) scheduled.shift()();
    return { ctx, dispatched };
}

function checkReconnect(tile, dispatched) {
    assert.equal(tile.hittestchildren, false);
    assert.match(tile.FindChildTraverse("GLTN_CardArt").style.backgroundImage, /heroes\/kali_card_psd\.vtex/);
    for (const [id, area, label] of [
        ["GLTN_TitleBar", "TitleArea", "playoptionLabel"],
        ["GLTN_Description", "DescArea", "playModeDesc"],
    ]) {
        const panel = tile.FindChildTraverse(id);
        assert.ok(panel.classes.includes(area));
        assert.equal(panel.style.padding, undefined);
        assert.equal(panel.style.backgroundColor, undefined);
        const [bg, text] = panel._children;
        assert.ok(bg.classes.includes("titleBG"));
        assert.ok(text.classes.includes(label));
        assert.ok(text.text.length > 0);
    }
    assert.equal(tile.FindChildTraverse("GLTN_Title").text, "Reconnect Glutenic");
    for (let i = 0; i < 2; i++) {
        tile.onactivate();
        assert.deepEqual(dispatched.splice(0), [
            ["CitadelConCommand", "exec glutenic_reconnect.cfg"],
        ]);
    }
}

// Native Play-page tile path.
{
    const { ctx, dispatched } = runBrowser((root) => {
        const row = makePanel("Panel", root, "SubModesContainerTop");
        const tile = makePanel("Button", row, "Option_DeadworksServers");
        makePanel("Panel", tile, "DWB_CardBg");
    });
    const reconnect = ctx.FindChildTraverse("Option_GlutenicReconnect");
    assert.ok(reconnect, "native Play page must inject Option_GlutenicReconnect");
    assert.deepEqual(reconnect.classes, ["playoption", "smallButton"]);
    checkReconnect(reconnect, dispatched);
}

// Fallback Play-page tile path (without Option_DeadworksServers pre-existing).
{
    const { ctx, dispatched } = runBrowser((root) => {
        makePanel("Panel", root, "SubModesContainerTop");
    });
    const reconnect = ctx.FindChildTraverse("Option_GlutenicReconnect");
    assert.ok(reconnect, "fallback Play page must inject Option_GlutenicReconnect");
    checkReconnect(reconnect, dispatched);
}
""",
)
