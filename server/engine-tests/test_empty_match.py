"""Check in isolated offline servers what happens after the last player left a match.

The probe imitates the player's disconnect and connect events. Hibernation, timers and map
changes are real. That a real client returns to its match still needs a real client.
"""

import re
import time
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor

from harness import LOCAL, console, expect, hot_reload, run_probe
from status import require_idle
from test_reload_state import NEW, PROBE, build

GRACE_MS = 180_000


def wait_state(name: str, command: str = "dw_probe_wait", pattern: str = "") -> dict:
    text = expect(name, command, rf"\[EmptyProbe\] .*{pattern}.* end")
    line = re.findall(r"\[EmptyProbe\] (.*) end", text)[-1]
    fields = dict(field.split("=") for field in line.split())
    return fields | {
        key: float(fields[key]) for key in ("real", "curtime", "timers", "deadline")
    }


def player(name: str, action: str) -> dict:
    # Not through expect(), which could repeat the event.
    console(name, "dw_probe_player", action)
    return wait_state(name)


def require(label: str, ok: bool, *details: object) -> None:
    if not ok:
        raise SystemExit(f"{label}: {details}")
    print(f"PASS {label}", flush=True)


def warmup_off(name: str) -> None:
    """These tests count map loads. test_warmup.py covers the warmup."""
    for _ in range(2):
        if "OFF" in console(name, "dw_probe_warmup_off"):
            return
    raise SystemExit("The warmup did not turn off")


def start_match(name: str) -> None:
    expect(name, "status", r"2 bots.*(?s:.*)PreGameWait", timeout=60)
    warmup_off(name)
    console(name, "dw_probe_seat")
    console(name, "dw_start")
    expect(name, "dw_reloadstatus", r"ready schema=\d+ phase=InMatch")
    left = player(name, "leave")
    require(
        "bots do not keep the match, but it waits 3 minutes",
        left["phase"] == "InMatch"
        and 0 < GRACE_MS - (left["deadline"] - left["real"]) < 5000,
        left,
    )


def hibernate(name: str) -> None:
    console(name, "sv_hibernate_when_empty", "1")
    expect(name, "status", r"0 humans, 0 bots.*\(hibernating\)")
    print("PASS waiting server is idle:", require_idle(name), flush=True)


def require_loads(name: str, loads: int) -> None:
    logs = hot_reload._logs(name, "1h")
    found = logs.count("[BrawlLobby] New map startup")
    errors = re.findall(r"(?i)unhandled.*|accessviolation.*|fatal error.*", logs)
    require(f"{loads} map loads", found == loads and not errors, found, errors[:3])


def check_hibernation(name: str) -> None:
    start_match(name)
    hibernate(name)
    back = player(name, "connect")
    require(
        "connecting in time keeps the hibernating match",
        back["phase"] == "InMatch" and back["changing"] == "False" and back["deadline"],
        back,
    )
    before = player(name, "skip")
    time.sleep(12)
    after = wait_state(name)
    require(
        "hibernation stops timers but not CurTime",
        after["timers"] == before["timers"]
        and after["curtime"] - before["curtime"] > 10,
        before,
        after,
    )
    require(
        "an overdue match stays while the server hibernates",
        after["real"] > after["deadline"] and after["phase"] == "InMatch",
        after,
    )
    require_loads(name, 1)
    console(name, "dw_probe_player", "connect")
    wait_state(name, pattern="phase=Lobby changing=False deadline=0")
    player(name, "connect")
    time.sleep(3)
    require_loads(name, 2)


def check_awake(name: str) -> None:
    start_match(name)
    console(name, "dw_rematch")
    wait_state(name, pattern="phase=Lobby changing=False deadline=0")
    require("/end cancels the wait", True)
    # The bots return after the map change.
    start_match(name)
    player(name, "skip")
    wait_state(name, pattern="phase=Lobby changing=False deadline=0")
    require("the wait ends by itself while the server is awake", True)
    time.sleep(3)
    require_loads(name, 3)


def check_hot_reload(name: str) -> None:
    start_match(name)
    before = wait_state(name)
    live = LOCAL / name / "plugins/ReloadProbe.dll"
    old = live.read_bytes()
    print(hot_reload.hot_reload(name, live, NEW, hot_reload.source_schema()))
    after = wait_state(name)
    require(
        "a hot reload keeps the deadline",
        after["build"] == "new" and after["deadline"] == before["deadline"] > 0,
        before,
        after,
    )
    hibernate(name)
    live.write_bytes(old)
    time.sleep(5)
    require("a new DLL does not load in hibernation", wait_state(name)["build"] == "new")
    console(name, "sv_hibernate_when_empty", "0")
    after = wait_state(name, pattern="build=old")
    require("it loads on wake-up", after["deadline"] == before["deadline"], after)
    player(name, "skip")
    wait_state(name, pattern="phase=Lobby changing=False deadline=0")
    require_loads(name, 2)


if __name__ == "__main__":
    build()

    def run(check: Callable[[str], None]) -> None:
        run_probe(
            PROBE,
            check,
            "citadel_spawn_practice_bots 1\ncitadel_spawn_practice_bots_count 1\n",
            {"STREET_BRAWL": "0", "BRAWL_LOBBY": "1", "BRAWL_VARIANTS": "1"},
            build=False,
        )

    with ThreadPoolExecutor() as pool:
        for result in [
            pool.submit(run, check)
            for check in (check_hibernation, check_awake, check_hot_reload)
        ]:
            result.result()
    print("=== DONE ===")
