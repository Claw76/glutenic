"""Join test: the whole plugin serves its content through a real, temporary OpenTunnel address.

Runs an isolated server with network access and Steam SDR, and deletes the tunnel at the end.
The launcher's code downloads the content and builds a pack, but no Deadlock client connects.
"""

import hashlib
import json
import re
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from harness import LOCAL, ROOT, console, expect, hot_reload, load_compat, run_probe
from test_content import launcher_test, through_host
from test_reload_state import NEW, PROBE

TUNNEL = LOCAL / "opentunnel/opentunnel.exe"
KEYS = r"Z:\data\server\game\bin\win64\configs\opentunnel"
CONTENT = "data/server/game/citadel/deadworks_mods"
INVITE = r"GLTN((?:-[A-Z2-7]{4}){3})-[A-Z2-7]"


def fetch(url: str, attempts: int = 20) -> bytes:
    """Read a public URL. A new tunnel can need a moment before its name resolves everywhere."""
    for attempt in range(attempts):
        try:
            request = urllib.request.Request(url, headers={"User-Agent": "glutenic-test/1"})
            with urllib.request.urlopen(request, timeout=20) as response:
                return response.read()
        except (urllib.error.URLError, TimeoutError) as exc:
            if isinstance(exc, urllib.error.HTTPError) and exc.code == 404:
                raise
            problem = exc
            if attempt + 1 < attempts:
                time.sleep(2)
    raise SystemExit(f"The public address does not work: {problem}")


def processes(name: str, pattern: str) -> list[str]:
    """Container process IDs whose command line matches."""
    listing = subprocess.check_output(["podman", "top", name, "pid", "args"], text=True)
    return [line.split()[0] for line in listing.splitlines() if re.search(pattern, line)]


def check_downloads(name: str, base: str) -> None:
    manifest = json.loads(fetch(f"{base}/manifest.json"))
    steam_id = re.search(r"steamid\s*:\s*(\[A:1:\d+:\d+\])", console(name, "status"))[1]
    recipe = fetch(f"{base}/recipe.json")
    pinned = load_compat()["deadlock_build"]
    if (
        manifest["connect"] != steam_id
        or manifest["game_build"] != pinned
        # Harbor is offered but not in use, so launchers get it in the background.
        or manifest["maps_in_use"] != ["dl_midtown"]
        # run_probe sets a password. The manifest says so without revealing it.
        or manifest["password_required"] is not True
        or manifest["recipe"] != {"sha256": hashlib.sha256(recipe).hexdigest(), "size": len(recipe)}
    ):
        raise SystemExit("The manifest does not describe this server")
    if list(json.loads(recipe).get("maps", {})) != ["dl_harbor"]:
        raise SystemExit("The recipe does not contain the enabled map")
    files = json.loads(recipe)["files"]
    # There are hundreds of small files. The server answers at most 32 requests at once.
    with ThreadPoolExecutor(8) as pool:
        contents = list(pool.map(lambda file: fetch(f"{base}/files/{file['sha256']}"), files.values()))
    for (path, file), data in zip(files.items(), contents, strict=True):
        if hashlib.sha256(data).hexdigest() != file["sha256"] or len(data) != file["size"]:
            raise SystemExit(f"{path} is damaged")
    try:
        fetch(f"{base}/files/{'0' * 64}")
    except urllib.error.HTTPError:
        pass
    else:
        raise SystemExit("Unknown files must return 404")
    print(f"PASS manifest, recipe and {len(files)} files over HTTPS")


def check(name: str) -> None:
    plugins = LOCAL / name / "plugins"
    live = plugins / "ReloadProbe.dll"
    started = time.monotonic()
    invite = re.search(INVITE, expect(name, "dw_invite", INVITE, timeout=240))
    print(f"PASS invite after {time.monotonic() - started:.0f} s")
    # What the launcher does with this invite, except for maps, installing and starting the game.
    pack = LOCAL / name / "launcher.vpk"
    started = time.monotonic()
    launcher_test("builds_a_pack_from_a_real_server", pack, GLUTENIC_TEST_INVITE=invite[0])
    seconds = time.monotonic() - started
    print(f"PASS launcher built a pack of {pack.stat().st_size} bytes from the invite in {seconds:.0f} s")
    base = f"https://g.{invite[1].replace('-', '').lower()}.opentunnel.xyz"
    check_downloads(name, base)

    # A build that nobody checked must not be offered, and its tunnel must be gone.
    hot_reload.install(name, live, NEW.read_bytes(), keep=False)
    if "off" not in expect(name, "dw_invite", r"\[Join\]") or processes(name, r"opentunnel.* serve"):
        raise SystemExit("An unapproved plugin build is still offered")
    print("PASS unapproved build is refused")

    subprocess.run(
        ["bash", "scripts/host", "approve", plugins, LOCAL / name / CONTENT], cwd=ROOT, check=True
    )
    hot_reload.install(name, live, NEW.read_bytes(), keep=False)
    again = re.search(INVITE, expect(name, "dw_invite", INVITE, timeout=60))
    if again[0] != invite[0]:
        raise SystemExit("The invite changed after a hot reload")
    if len(found := processes(name, r"opentunnel.* serve")) != 1:
        raise SystemExit(f"Expected one tunnel process, found {len(found)}")
    check_downloads(name, base)
    print("PASS same invite and one tunnel process after a hot reload")

    logs = hot_reload._logs(name, "1h")
    if re.search(r"GLTN-|opentunnel\.xyz", logs):
        raise SystemExit("The server log contains the invite")
    print("PASS invite is not in the server log")


def crash_and_clean_up(name: str) -> None:
    """Kill the game, check that the tunnel stops with it, then delete the tunnel."""
    game = r"deadworks\.exe.* -dedicated"
    pids = processes(name, game)
    subprocess.run(["podman", "exec", name, "bash", "-c", f"kill -9 {' '.join(pids)}"], check=True)
    time.sleep(3)
    # A running plugin would create a new tunnel right after we delete this one.
    if not pids or processes(name, game):
        raise SystemExit("The game is still running; the temporary tunnel was not deleted")
    left = processes(name, r"opentunnel.* serve")
    profile = (LOCAL / name / "configs/opentunnel/profile").read_text().strip()
    environment = [f"XDG_{key}_HOME={KEYS}\\{key.lower()}" for key in ("DATA", "CONFIG", "STATE")]
    environment.append(f"XDG_RUNTIME_DIR={KEYS}\\run")
    subprocess.run(
        ["podman", "exec", *(arg for value in environment for arg in ("-e", value)), name,
         "wine", r"Z:\glutenic\opentunnel.exe", "--profile", profile, "delete", "--yes"],
        check=True, timeout=30, stdout=subprocess.DEVNULL,
    )  # fmt: skip
    print("PASS temporary tunnel deleted")
    if left:
        raise SystemExit("The tunnel kept running after the server crashed")
    print("PASS tunnel stops when the server crashes")


def verify(name: str) -> None:
    try:
        check(name)
    except BaseException:
        print("\n".join(x for x in hot_reload._logs(name, "1h").splitlines() if re.match(r"\[(Join|Tunnel|Content|Reload)\]", x)))
        raise
    finally:
        crash_and_clean_up(name)


if __name__ == "__main__":
    if not TUNNEL.is_file():
        raise SystemExit("Run mise run opentunnel first")
    # Two builds that differ only in their build ID.
    subprocess.run(["dotnet", "build", PROBE, "-c", "Release", "-p:DefineConstants=NEW_BUILD"], check=True)
    NEW.parent.mkdir(exist_ok=True)
    NEW.write_bytes((PROBE / "bin/Release/net10.0/ReloadProbe.dll").read_bytes())
    subprocess.run(["dotnet", "build", PROBE, "-c", "Release"], check=True)
    with tempfile.TemporaryDirectory(dir=LOCAL) as directory:
        run_probe(
            PROBE,
            verify,
            env={
                "STREET_BRAWL": "1",
                "BRAWL_LOBBY": "1",
                "BRAWL_VARIANTS": "1",
                "GLUTENIC_MAPS": "dl_harbor",
            },
            build=False,
            podman_args=through_host(Path(directory), TUNNEL),
            online=True,
        )
    print("=== DONE ===")
