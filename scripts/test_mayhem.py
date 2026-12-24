"""Verify Total Mayhem on fresh Midtown loads in one offline process."""

from test_mode_switch import ROOT, poll, run_probe

PROFILES = (
    "baseline_off",
    "regular_only",
    "defaults",
    "reported",
    "custom",
    "baseline_after_off",
)
EXPECTED = [
    f"PROFILE {profile} {event}"
    for profile in PROFILES
    for event in (
        "PreGameWait safe",
        f"GameInProgress safe mayhem={not profile.startswith('baseline')}",
        "PASS ",
    )
]
REQUIRED = (
    "DEAD_BEGIN",
    "DEAD_END",
    "RESPAWN_OK",
    "CC_GUARD_OK",
    "LATE_JOIN_OK",
    "SCOPED_MAYHEM_OK",
    "REPLAN_OK",
    "baseline_off MEASURE seven_cd=",
    "reported MEASURE seven_cd=",
    "=== DONE ===",
)


def verify(name: str) -> None:
    lines, observed = [], []
    for logs, tagged in poll(name, "[MayhemProbe] ", 240):
        lines = [line.removeprefix("[MayhemProbe] ") for line in tagged]
        dead, ended, _ = logs.partition("[MayhemProbe] DEAD_BEGIN")[2].partition(
            "[MayhemProbe] DEAD_END"
        )
        if ended and "ModifierOverride:" in dead:
            raise SystemExit("Mayhem reapplied modifiers while Haze was dead")
        if "fatal error" in logs.lower() or any(
            s in logs for s in ("[MayhemProbe] FAIL", "[Mayhem] Error")
        ):
            break
        observed = [
            marker for line in lines for marker in EXPECTED if line.startswith(marker)
        ]
        if observed != EXPECTED[: len(observed)]:
            break
        if "=== DONE ===" in lines:
            if observed != EXPECTED or not all(
                any(line.startswith(m) for line in lines) for m in REQUIRED
            ):
                break
            for line in lines:
                if " PASS " in line or line.startswith(REQUIRED):
                    print(line)
            return
    fail_lines = [line for line in lines if "FAIL" in line or "MEASURE" in line]
    raise SystemExit(
        f"Mayhem probe failed. Confirmed markers: {observed}. Diagnostics: {fail_lines[-10:]}"
    )


if __name__ == "__main__":
    run_probe(ROOT / "scripts/mayhem-probe", verify)
