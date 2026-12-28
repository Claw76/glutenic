"""Play one Free For All with bots in the real plugin, in an isolated offline container."""

from status import _console as console
from test_mode_switch import ROOT, poll, run_probe
from test_reload_state import expect

EXPECTED = [
    "CASE solo_teams=",
    "CASE late_join=10",
    "CASE mayhem=ok",
    "CASE everyone_hurts_everyone=ok",
    "CASE lootbox=ok",
    "CASE gun_kill_scores=ok",
    "CASE respawns_at_shop=ok",
    "CASE fights_after_respawn=ok",
    "CASE no_objectives=ok",
    "CASE restored=ok",
    "CASE kill_limit_wins=ok",
    "CASE safe=ok",
    "=== DONE ===",
]


def verify(name: str) -> None:
    expect(name, "status", r"6 bots.*(?s:.*)PreGameWait", timeout=60)
    console(name, "dw_lootboxes", "on")
    console(name, "dw_mayhem", "on")
    console(name, "dw_ffa", "3")
    expect(name, "dw_probe_seat", "seated=5 mode=Free For All ready=True")
    console(name, "dw_start")
    expect(name, "dw_reloadstatus", r"ready schema=\d+ phase=InMatch")
    console(name, "dw_probe_run")
    lines: list[str] = []
    logs = ""
    for logs, tagged in poll(name, "[FfaProbe] ", 180):
        lines = [line.removeprefix("[FfaProbe] ") for line in tagged]
        if "fatal error" in logs.lower() or "[FreeForAll] Error" in logs or any(x.startswith("FAIL") for x in lines):
            break
        seen = [line for line in lines if line.startswith(("CASE", "==="))]
        if len(seen) == len(EXPECTED) and all(map(str.startswith, seen, EXPECTED)):
            print("\n".join(lines))
            return
    lines += [line[line.index("[FreeForAll]") :] for line in logs.splitlines() if "[FreeForAll]" in line]
    print("OBSERVED:", *lines, sep="\n")
    raise SystemExit("Free For All probe failed")


if __name__ == "__main__":
    run_probe(
        ROOT / "scripts/free-for-all-probe",
        verify,
        "citadel_spawn_practice_bots 1\ncitadel_spawn_practice_bots_count 3\n",
        {"STREET_BRAWL": "0", "BRAWL_LOBBY": "1"},
    )
