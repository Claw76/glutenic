"""Runs a probe plugin in an isolated Deadworks server without production mounts.

All engine tests share it. Only test_join.py uses it online.
"""

import re
import shutil
import subprocess
import sys
import tempfile
import time
from collections.abc import Callable, Iterator
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
# The tests use the operating scripts too. Import this module before them.
sys.path.insert(0, str(ROOT / "scripts"))

import hot_reload  # noqa: F401 - for the tests
from compat import load_compat
from game import check as steam_folder
from stage_gameinfo import stage_gameinfo
from status import _console as console

LOCAL = ROOT / ".local"
PROBES = Path(__file__).resolve().parent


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
            ROOT / "server/config/deadworks.jsonc", temp / "configs/deadworks.jsonc"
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
