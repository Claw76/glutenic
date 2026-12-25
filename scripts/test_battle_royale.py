"""Play one Battle Royale with bots in the real plugin, in an isolated offline container."""

from status import _console as console
from test_mode_switch import ROOT, poll, run_probe
from test_reload_state import expect

EXPECTED = [
    "CASE started=ok",
    "CASE solo_teams=5,6,7,8",
    "CASE wooden_crate=no item",
    "CASE tough_crate_item=",
    "CASE everyone_hurts_everyone=ok",
    "CASE shops_open=8",
    "CASE no_objectives=ok",
    "CASE eliminated=ok",
    "CASE restored_and_stays_out=ok",
    "CASE last_survivor_wins=ok",
    "CASE safe=ok",
    "=== DONE ===",
]


def verify(name: str) -> None:
    expect(name, "status", r"4 bots.*(?s:.*)PreGameWait", timeout=60)
    console(name, "dw_mode", "royale")
    expect(name, "dw_probe_seat", "seated=4 mode=Battle Royale alone refused=True ready=True")
    console(name, "dw_start")
    expect(name, "dw_reloadstatus", r"ready schema=\d+ phase=InMatch")
    console(name, "dw_probe_run")
    lines: list[str] = []
    for logs, tagged in poll(name, "[RoyaleProbe] ", 180):
        lines = [line.removeprefix("[RoyaleProbe] ") for line in tagged]
        if "fatal error" in logs.lower() or "[BattleRoyale] Error" in logs or any(x.startswith("FAIL") for x in lines):
            break
        seen = [line for line in lines if line.startswith(("CASE", "==="))]
        if len(seen) == len(EXPECTED) and all(map(str.startswith, seen, EXPECTED)):
            print("\n".join(lines))
            return
    lines += [line[line.index("[BattleRoyale]") :] for line in logs.splitlines() if "[BattleRoyale]" in line]
    print("OBSERVED:", *lines, sep="\n")
    raise SystemExit("Battle Royale probe failed")


if __name__ == "__main__":
    run_probe(
        ROOT / "scripts/battle-royale-probe",
        verify,
        "citadel_spawn_practice_bots 1\ncitadel_spawn_practice_bots_count 2\n",
        {"STREET_BRAWL": "0", "BRAWL_LOBBY": "1"},
    )
