"""Run standalone Lootbox purchase/resale probe in an isolated offline container."""

import re

from test_mode_switch import ROOT, poll, run_probe

EXPECTED = [
    "[LootboxProbe] CASE item_data=ok",
    "[LootboxProbe] CASE safe_pregame=true",
    "[LootboxProbe] CASE native_purchase_control=ok",
    "[LootboxProbe] CASE native_undo_control_refund=800",
    "[LootboxProbe] CASE native_purchase_blocked=ok",
    "[LootboxProbe] CASE lootbox_buy_charge=800",
    "[LootboxProbe] CASE lootbox_take_ordinary=ok",
    "[LootboxProbe] CASE lootbox_resale_cap=400",
    "[LootboxProbe] CASE lootbox_imbue=ok",
    "[LootboxProbe] CASE lootbox_native_undo_cap=400",
    "[LootboxProbe] CASE lootbox_decline_net=400",
    "[LootboxProbe] CASE lootbox_reroll_net=1600",
    "[LootboxProbe] CASE safe_final=true",
    "[LootboxProbe] === DONE ===",
]


def verify(name: str) -> None:
    logs, seen = "", []
    for logs, seen in poll(name, "[LootboxProbe]", 120):
        if "fatal error" in logs.lower() or "[LootboxProbe] FAIL" in logs or "[Lootbox] ERROR" in logs:
            break
        if seen == EXPECTED:
            print("\n".join(seen))
            return
    details = [
        line[line.index("[Lootbox") :].strip()
        for line in logs.splitlines()
        if re.search(r"\[Lootbox(Proof|Probe)?\]", line)
    ]
    print("OBSERVED:", *details[-80:], sep="\n")
    raise SystemExit(f"Lootbox probe failed, observed {len(seen)} markers: {seen}")


if __name__ == "__main__":
    run_probe(
        ROOT / "scripts/lootbox-probe",
        verify,
        "citadel_spawn_practice_bots 1\ncitadel_spawn_practice_bots_count 2\n",
        {"STREET_BRAWL": "0", "BRAWL_LOBBY": "0"},
    )
