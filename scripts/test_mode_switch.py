"""Run only the standalone SDK mode probe, with no network or production mounts.

Other probes share `run_probe`. Only test_join.py uses it online.
"""

import re
import shutil
import subprocess
import tempfile
import time
from collections.abc import Callable, Iterator
from pathlib import Path

from compat import ROOT, load_compat
from game import check as steam_folder
from stage_gameinfo import stage_gameinfo

LOCAL = ROOT / ".local"
PROBE = ROOT / "scripts/mode-probe"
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


def poll(name: str, tag: str, timeout: float) -> Iterator[tuple[str, list[str]]]:
    """Yield the log and its tagged lines every second until the container stops."""
    deadline = time.monotonic() + timeout
    running = "true"
    while running == "true" and time.monotonic() < deadline:
        running = subprocess.check_output(
            ["podman", "inspect", "-f", "{{.State.Running}}", name], text=True
        ).strip()
        logs = subprocess.check_output(
            ["podman", "logs", name],
            stderr=subprocess.STDOUT,
            text=True,
            errors="replace",
        )
        yield (
            logs,
            [line[line.index(tag) :].strip() for line in logs.splitlines() if tag in line],
        )
        time.sleep(1)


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


def run_probe(
    project: Path,
    check: Callable[[str], None],
    config: str = "",
    env: dict[str, str] | None = None,
    build: bool = True,
    podman_args: tuple[str, ...] = (),
    online: bool = False,
    sdr: bool = False,
) -> None:
    if build:
        subprocess.run(["dotnet", "build", project, "-c", "Release"], check=True)
    with tempfile.TemporaryDirectory(prefix=f"{project.name}-", dir=LOCAL) as directory:
        temp = Path(directory)
        name = temp.name
        for folder in ("steam/home", "data/home", "plugins", "configs", "maps", "logs"):
            (temp / folder).mkdir(parents=True)
        for folder in ("data/wineprefix", "steam/redist"):
            subprocess.run(
                ["cp", "-a", "--reflink=auto", LOCAL / folder, temp / folder],
                check=True,
            )
        # The plugin and the libraries it was built with.
        for dll in (project / "bin/Release/net10.0").glob("*.dll"):
            shutil.copyfile(dll, temp / "plugins" / dll.name)
        shutil.copyfile(
            ROOT / "server/deadworks.jsonc", temp / "configs/deadworks.jsonc"
        )
        (temp / "configs/server.cfg").write_text("sv_hibernate_when_empty 0\n" + config)
        citadel = temp / "data/server/game/citadel"
        for folder in ("deadworks_mods", "deadworks_addons"):
            (citadel / folder).mkdir(parents=True)
        stage_gameinfo(
            LOCAL / "game/game/citadel/gameinfo.gi", citadel / "gameinfo.gi", sdr=online or sdr
        )

        # Only links and gameinfo.gi. The files stay in the Steam folder, which is mounted
        # read-only below. Never relabel that folder with :Z or :z.
        steam = steam_folder()
        subprocess.run(["cp", "-a", LOCAL / "game", temp / "steam/game"], check=True)
        command = [
            "podman",
            "run",
            "-d",
            "--name",
            name,
            *(() if online else ("--network=none",)),
            "--pull=never",
            "--security-opt",
            "label=disable",
            "-v",
            f"{steam}:{steam}:ro",
            "--userns=keep-id:uid=1000,gid=1000",
            "--user",
            "1000:1000",
            "-e",
            "SERVER_MAP=dl_midtown",
            "-e",
            "SERVER_PASSWORD=" + "a" * 24,
            "-e",
            "AUTO_UPDATE=0",
            "-e",
            "DEADWORKS_VERSION=image",
        ]
        for key, value in (env or {}).items():
            command.extend(["-e", f"{key}={value}"])
        for folder in ("steam", "data", "plugins", "configs", "maps", "logs"):
            command.extend(["-v", f"{temp / folder}:/{folder}:Z"])
        command.extend(podman_args)
        command.append(str(load_compat()["deadworks_image"]))
        subprocess.run(command, check=True, stdout=subprocess.DEVNULL)
        try:
            check(name)
        finally:
            subprocess.run(
                ["podman", "rm", "-f", name], check=True, stdout=subprocess.DEVNULL
            )


if __name__ == "__main__":
    run_probe(
        PROBE,
        verify,
        "citadel_spawn_practice_bots 1\ncitadel_spawn_practice_bots_count 2\n",
    )
