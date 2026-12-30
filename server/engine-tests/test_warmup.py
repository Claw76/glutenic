"""Play lobby, warmup, match and /ff with bots in the real plugin, in an isolated offline container."""

from harness import PROBES, console, expect, poll, run_probe

EXPECTED = [
    "CASE long_lobby=no troopers",
    "CASE warmup=ok",
    "CASE equal_start=ok",
    "CASE objectives_back=ok",
    "CASE waves_continue=ok",
    "CASE takeover=ok",
    "CASE catch_up=ok",
    "CASE forfeit=ok",
    "CASE warmup_brawl=ok",
    "CASE street_brawl=ok",
    "CASE brawl_forfeit=ok",
    "CASE start_without_warmup=ok",
    "CASE normal_after_brawl=ok",
    "=== DONE ===",
]


def verify(name: str) -> None:
    expect(name, "status", r"4 bots.*(?s:.*)PreGameWait", timeout=90)
    console(name, "dw_probe_run")
    lines: list[str] = []
    logs = ""
    for logs, tagged in poll(name, "[WarmupProbe] ", 600):
        lines = [line.removeprefix("[WarmupProbe] ") for line in tagged]
        if "fatal error" in logs.lower() or any(x.startswith("FAIL") for x in lines):
            break
        seen = [line for line in lines if line.startswith(("CASE", "==="))]
        if seen == EXPECTED:
            print("\n".join(lines))
            return
    lines += [
        line[line.index("[") :]
        for line in logs.splitlines()
        if any(tag in line for tag in ("[BrawlLobby]", "[Warmup]", "[SoloTeams]", "[MatchEngine]"))
    ]
    print("OBSERVED:", *lines, sep="\n")
    raise SystemExit("Warmup probe failed")


if __name__ == "__main__":
    run_probe(
        PROBES / "warmup-probe",
        verify,
        "citadel_spawn_practice_bots 1\ncitadel_spawn_practice_bots_count 2\n",
        {"STREET_BRAWL": "0", "BRAWL_LOBBY": "1", "BRAWL_VARIANTS": "1"},
    )
