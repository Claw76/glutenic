"""Check in the engine that the game uses the content that both sides build.

One server starts through glutenic-host under Wine. Another starts with the pack that the
launcher builds from the same recipe. Both run offline with bots. This cannot show what a
real client does with the same data.
"""

import os
import re
import shutil
import subprocess
import tempfile
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from compat import ROOT, load_compat
from test_mode_switch import LOCAL, poll, run_probe

PROBE = ROOT / "scripts/content-probe"

ENTRYPOINT = "/usr/local/bin/entrypoint.sh"
START = 'wine deadworks.exe "${args[@]}"'
AFTER_CRASH = '[ "$rc" = "0" ] || sleep 1'
RUN = r'wine "Z:\glutenic\glutenic-host.exe" run --server "Z:\data\server" -- "${args[@]}"'
ITEM = re.compile(r"\[ContentProbe\] (\w+) item before=\d+ with=(\d+) after=(\d+)")


def verify(name: str) -> None:
    logs = check_content(name)
    if not 0 <= logs.find("[Content] Wrote") < logs.find("Host activate"):
        raise SystemExit("The game started before its content was written")


def check_content(name: str) -> str:
    logs, seen = "", []
    for logs, seen in poll(name, "[ContentProbe]", 90):
        text = "\n".join(seen)
        if "=== DONE ===" in text or "FAIL" in text or "glutenic-host:" in logs:
            break
    print("\n".join([x for x in logs.splitlines() if "[Content]" in x or "glutenic-host:" in x] + seen))
    # Compare with the value after removal: the bot can level up in between.
    health = {match[1]: int(match[2]) - int(match[3]) for match in map(ITEM.match, seen) if match}
    if (
        "fatal error" in logs.lower()
        or not seen
        or seen[-1] != "[ContentProbe] === DONE ==="
        or seen[0] != "[ContentProbe] haze ability 2 ability_glutenic_probe"
        or (health.get("stock"), health.get("new")) != (210, 1234)
        # The game varies Corrupted bonuses. Without our data this item would get none.
        or health.get("corrupted", 0) <= 210
    ):
        raise SystemExit(f"Content probe failed: {health}")
    return logs


def launcher_test(name: str, pack: Path, **env: str | Path) -> None:
    """Let the launcher's own code build a pack from the installed game files."""
    environment = {key: str(value) for key, value in env.items()}
    subprocess.run(
        ["cargo", "test", "--quiet", "--lib", f"server::tests::{name}", "--", "--exact", "--ignored"],
        cwd=ROOT / "launcher",
        env={**os.environ, "GLUTENIC_TEST_GAME": str(LOCAL / "game/game"),
             "GLUTENIC_TEST_PACK": str(pack), **environment},
        check=True,
    )  # fmt: skip
    if not pack.is_file():
        raise SystemExit(f"The launcher test {name} did not run")


def launcher_pack(directory: Path) -> tuple[str, ...]:
    """Podman arguments that start the game with the launcher's pack instead of the host's."""
    subprocess.run(["dotnet", "build", PROBE, "-c", "Release"], check=True)
    content, pack = directory / "content", directory / "launcher.vpk"
    plugins = PROBE / "bin/Release/net10.0"
    # The probe plugin offers no maps, so ignore a setting from the shell.
    subprocess.run(
        ["bash", "scripts/host", "content", plugins, content],
        cwd=ROOT,
        env={**os.environ, "GLUTENIC_MAPS": ""},
        check=True,
    )
    launcher_test("builds_a_pack_from_host_output", pack, GLUTENIC_TEST_CONTENT=content)
    return ("-v", f"{pack}:/data/server/game/citadel/deadworks_mods/pak01_dir.vpk:ro,Z")


def through_host(directory: Path, *extra: Path) -> tuple[str, ...]:
    """Podman arguments that put glutenic-host in front of deadworks.exe, as on Windows."""
    host = directory / "host"
    # The same single file that a release contains.
    subprocess.run(["mise", "run", "host-windows"], cwd=ROOT, check=True)
    shutil.copytree(ROOT / "host/bin/publish", host)
    for path in extra:
        shutil.copy(path, host)
    script = subprocess.check_output(
        ["podman", "run", "--rm", "--network=none", "--entrypoint", "cat",
         load_compat()["deadworks_image"], ENTRYPOINT],
        text=True,
    )  # fmt: skip
    if script.count(START) != 2 or script.count(AFTER_CRASH) != 1:
        raise SystemExit("The image starts Deadworks differently; review the entrypoint")
    entrypoint = directory / "entrypoint.sh"
    # Stay up for a while after a crash, so a probe can look at what is left.
    entrypoint.write_text(script.replace(START, RUN).replace(AFTER_CRASH, "sleep 45"))
    entrypoint.chmod(0o755)
    return ("-v", f"{host}:/glutenic:ro,Z", "-v", f"{entrypoint}:{ENTRYPOINT}:ro,Z")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir=LOCAL) as temp, ThreadPoolExecutor() as pool:
        packed, hosted = launcher_pack(Path(temp)), through_host(Path(temp))

        def probe(check: Callable[[str], object], podman_args: tuple[str, ...]) -> None:
            run_probe(
                PROBE,
                check,
                "citadel_spawn_practice_bots 1\ncitadel_spawn_practice_bots_count 2\n",
                build=False,
                podman_args=podman_args,
                # glutenic-host refuses a gameinfo.gi without the network settings.
                sdr=podman_args is hosted,
            )

        runs = {"glutenic-host": pool.submit(probe, verify, hosted),
                "launcher": pool.submit(probe, check_content, packed)}  # fmt: skip
        for source, run in runs.items():
            run.result()
            print(f"PASS the game uses the content built by {source}")
