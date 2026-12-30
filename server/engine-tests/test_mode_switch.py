"""Run only the standalone SDK mode probe, with no network or production mounts."""

import re

from harness import PROBES, poll, run_probe

PROBE = PROBES / "mode-probe"
EXPECTED = [
    f"[ModeProbe] {i} {event}"
    for i, mode in enumerate(("StreetBrawl", "Normal", "StreetBrawl"))
    for event in (
        f"dl_midtown {mode} PreGameWait safe",
        *(("countdown",) if mode == "Normal" else ()),
        f"broker {i == 2}",
        "start confirmed",
        *(("first wave both teams",) if mode == "Normal" else ()),
        f"dl_midtown {mode} GameInProgress safe",
    )
] + ["[ModeProbe] === DONE ==="]


def verify(name: str) -> None:
    logs, seen = "", []
    for logs, seen in poll(name, "[ModeProbe]", 90):
        if "fatal error" in logs.lower() or "[ModeProbe] FAIL" in logs:
            break
        if seen == EXPECTED:
            print("\n".join(EXPECTED))
            return
        if seen != EXPECTED[: len(seen)]:
            break
    # Never dump raw server logs or connection data.
    errors = [
        re.sub(r"\b\d+(?:\.\d+){3}\b|\b\d{15,}\b|\[[AU]:[^]]+\]", "<redacted>", line)
        for line in logs.splitlines()
        if re.search(r"fatal|error|fail|missing|denied|exception", line, re.IGNORECASE)
        and not re.search(
            r"password|secret|token|GLTN-|connect |sv_pass", line, re.IGNORECASE
        )
    ]
    raise SystemExit(f"Mode probe failed, observed {seen}. Diagnostics: {errors[-6:]}")


if __name__ == "__main__":
    run_probe(
        PROBE,
        verify,
        "citadel_spawn_practice_bots 1\ncitadel_spawn_practice_bots_count 2\n",
    )
