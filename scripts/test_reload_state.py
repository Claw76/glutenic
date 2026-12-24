"""Hot-reload the plugin code in an isolated offline server and compare its state.

Uses a separate probe assembly built from src/, a private copy of the game and no
network. Bots stand in for players, so client panels still need a real client.
"""

import json
import re
import subprocess
import time
from base64 import b64decode
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor

import hot_reload
from compat import ROOT
from status import _console as console
from test_mode_switch import LOCAL, run_probe

PROBE = ROOT / "scripts/reload-probe"
NEW = PROBE / "obj/new-build/ReloadProbe.dll"


def expect(name: str, command: str, pattern: str, timeout: float = 25) -> str:
    """Repeat a read-only command until its output matches."""
    deadline = time.monotonic() + timeout
    output = ""
    while time.monotonic() < deadline:
        try:
            output = console(name, *command.split())
        except RuntimeError as exc:
            output = str(exc)
        if re.search(pattern, output):
            return output
        time.sleep(0.5)
    raise SystemExit(f"{command}: expected {pattern!r}, got {output[-600:]!r}")


def state(name: str) -> dict:
    text = expect(name, "dw_probe_state", r"(?s)build=.*pawns.*saved .*\] end")
    head = re.search(
        r"build=(\w+) clock=(\S+) state=(\w+) troopers=(\w+) first=(\S+)", text
    )
    return {
        "build": head[1],
        "clock": float(head[2]),
        "engine": head.groups()[2:],
        "pawns": re.search(r"pawns (.*)", text)[1],
        "saved": json.loads(b64decode("".join(re.findall(r"saved (\S+)", text)))),
    }


def same(label: str, before: dict, after: dict, build: str) -> None:
    for key in ("engine", "pawns", "saved"):
        if before[key] != after[key]:
            raise SystemExit(f"{label}: {key} changed\n{before[key]}\n{after[key]}")
    if after["build"] != build:
        raise SystemExit(f"{label}: expected {build} build, got {after['build']}")
    elapsed = after["clock"] - before["clock"]
    if before["saved"]["Lobby"]["Phase"] == 2 and not 0 < elapsed < 30:
        raise SystemExit(f"{label}: match clock moved by {elapsed}")
    print(f"PASS {label}")


def reloader(name: str) -> tuple[Callable[[bytes], None], bytes, bytes]:
    live = LOCAL / name / "plugins/ReloadProbe.dll"

    def reload(dll: bytes) -> None:
        path = LOCAL / name / "next.dll"
        path.write_bytes(dll)
        print(hot_reload.hot_reload(name, live, path, hot_reload.source_schema()))

    return reload, live.read_bytes(), NEW.read_bytes()


def finish(name: str) -> None:
    logs = hot_reload._logs(name, "1h")
    # Also counts map changes, which the engine does not log as a host activation.
    loads = logs.count("[BrawlLobby] New map startup")
    errors = re.findall(r"\[(?:Mayhem|BrawlVariants)\] \w*(?:Error|Exception).*|Unhandled.*|AccessViolation.*", logs)
    if loads != 1 or errors:
        raise SystemExit(f"map loads={loads} errors={errors[:3]}")


def check_brawl(name: str) -> None:
    reload, _old, new = reloader(name)
    expect(name, "status", r"2 bots.*(?s:.*)PreGameWait", timeout=50)
    expect(name, "dw_reloadstatus", r"ready schema=\d+ phase=Lobby")
    for command in (
        "dw_probe_seat",
        "dw_variants amber vanilla",
        "dw_rarecorruption",
        "dw_start",
    ):
        console(name, *command.split())
    expect(name, "dw_reloadstatus", r"ready schema=\d+ phase=InMatch")
    expect(name, "dw_probe_items", "items ok=True")
    time.sleep(1)
    before = state(name)
    draft = before["saved"]["Match"]["Draft"]
    if len(draft["ProcessedItems"]) != 2 or not draft["CorruptionRolls"]:
        raise SystemExit(f"Street Brawl setup failed: {draft}")
    reload(new)
    after = state(name)
    kept = after["saved"]["Match"]["Draft"]
    # Bots keep drafting, so allow new items but no lost or repeated ones.
    for slot, items in draft["ProcessedItems"].items():
        if not set(items) <= set(kept["ProcessedItems"][slot]):
            raise SystemExit(f"Street Brawl items were forgotten in slot {slot}")
    if not draft["CorruptionRolls"].items() <= kept["CorruptionRolls"].items():
        raise SystemExit("Corruption rolls were forgotten")
    if (after["build"], after["saved"]["Lobby"]) != ("new", before["saved"]["Lobby"]):
        raise SystemExit(f"Street Brawl lobby changed: {after}")
    finish(name)
    print("PASS Street Brawl items, corruption rolls and variants")


def check_normal(name: str) -> None:
    reload, old, new = reloader(name)
    expect(name, "status", r"2 bots.*(?s:.*)PreGameWait", timeout=50)
    expect(name, "dw_reloadstatus", r"ready schema=\d+ phase=Lobby")
    for command in (
        "dw_probe_seat",
        "dw_mayhem on",
        "dw_probe_seat",
        "dw_mayhem amber ultimate 0.5",
        "dw_lootboxes brawl tier",
        "dw_ccguard",
        "dw_christmas",
        "dw_preset save Probe",
    ):
        console(name, *command.split())
    before = state(name)
    lobby = before["saved"]["Lobby"]
    if not (lobby["Mayhem"] and lobby["Lootboxes"] and lobby["CcProtection"]):
        raise SystemExit(f"Lobby setup failed: {lobby}")
    expect(name, "dw_host", "no lobby host yet")
    expect(name, f"dw_host #{lobby['Members'][0]['Slot']}", "Bots cannot be the lobby host")
    reload(new)
    same("lobby settings and roster", before, state(name), "new")

    # The new build reads the file that the old one wrote.
    for command in (
        "dw_ccguard",
        "dw_christmas",
        "dw_lootboxes off",
        "dw_mayhem amber ultimate 1",
        "dw_mayhem fire 3",
    ):
        console(name, *command.split())
    changed = state(name)["saved"]["Lobby"]
    if changed["Lootboxes"] or changed["CcProtection"] or changed == lobby:
        raise SystemExit(f"Lobby changes failed: {changed}")
    expect(name, "dw_preset list", r"Presets \(1/20\)(?s:.*)probe")
    console(name, "dw_preset", "load", "PROBE")
    same("preset restores every setting", before, state(name), "new")

    console(name, "dw_start")
    expect(name, "dw_reloadstatus", r"ready schema=\d+ phase=InMatch")
    time.sleep(3)
    shop = expect(name, "dw_probe_shop", "shop ok=")
    if "shop ok=True" not in shop:
        raise SystemExit(shop[-600:])
    time.sleep(1)
    before = state(name)
    players = before["saved"]["Match"]["Shop"]["Players"].values()
    if not (
        any(p["Offer"] and p["Offer"]["RerollUsed"] for p in players)
        and any(p["BoxPrices"] for p in players)
        and re.search(r"mayhem=1(\+1)+ .*mayhem=1(\+1)+", before["pawns"])
    ):
        raise SystemExit(f"Match setup failed: {before}")
    reload(old)
    same("running match", before, state(name), "old")

    # A broken build must leave the match on the previous plugin.
    before = state(name)
    try:
        reload(b"not a plugin")
    except hot_reload.ReloadError as exc:
        print(exc)
    else:
        raise SystemExit("A broken DLL was accepted")
    same("rollback after a broken build", before, state(name), "old")

    decline = expect(name, "dw_probe_decline", "decline ")
    if "Ok = True" not in decline:
        raise SystemExit(decline[-600:])
    print("PASS restored offer can be declined")
    finish(name)
    print("PASS one map load, no gameplay errors")


def build() -> None:
    subprocess.run(
        ["dotnet", "build", PROBE, "-c", "Release", "-p:DefineConstants=NEW_BUILD"],
        check=True,
    )
    NEW.parent.mkdir(exist_ok=True)
    NEW.write_bytes((PROBE / "bin/Release/net10.0/ReloadProbe.dll").read_bytes())
    subprocess.run(["dotnet", "build", PROBE, "-c", "Release"], check=True)


if __name__ == "__main__":
    build()

    def run(scenario: tuple[Callable[[str], None], str]) -> None:
        check, brawl = scenario
        run_probe(
            PROBE,
            check,
            "citadel_spawn_practice_bots 1\ncitadel_spawn_practice_bots_count 1\n",
            {"STREET_BRAWL": brawl, "BRAWL_LOBBY": "1", "BRAWL_VARIANTS": "1"},
            build=False,
        )

    with ThreadPoolExecutor() as pool:
        for result in [pool.submit(run, s) for s in ((check_normal, "0"), (check_brawl, "1"))]:
            result.result()
    print("=== DONE ===")
