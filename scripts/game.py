"""Link the installed Deadlock into .local/game, without copying it.

    game.py          Link every file that Steam lists for the installed build
    game.py check    Print the Steam folder, or fail if the links are missing or outdated

Only files from Steam's own lists are linked, so mods and personal settings stay out. The one
real file is gameinfo.gi, because mod managers change it. The server mounts the Steam folder
read-only at the same path, so the links work there too.
"""

from __future__ import annotations

import hashlib
import os
import re
import subprocess
import sys
from collections.abc import Callable
from pathlib import Path

TARGET = Path(__file__).resolve().parents[1] / ".local/game"
DEPOTS = (1422451, 1422452, 1422456)
GAMEINFO = Path("game/citadel/gameinfo.gi")
REQUIRED = (Path("game/bin/win64/engine2.dll"), Path("game/citadel/maps/dl_midtown.vpk"), GAMEINFO)
TRACKING = "https://raw.githubusercontent.com/SteamDatabase/GameTracking-Deadlock/master"

# Size and SHA-1 by path.
Files = dict[Path, tuple[int, str]]


def find_deadlock() -> Path:
    """The Deadlock folder of the local Steam library that has it."""
    if folder := os.environ.get("DEADLOCK_DIR"):
        return Path(folder)
    for steam in (".steam/steam", ".local/share/Steam"):
        libraries = Path.home() / steam / "steamapps/libraryfolders.vdf"
        if not libraries.is_file():
            continue
        for library in re.findall(r'"path"\s+"([^"]+)"', libraries.read_text()):
            if (Path(library) / "steamapps/appmanifest_1422450.acf").is_file():
                return Path(library) / "steamapps/common/Deadlock"
    raise SystemExit("Deadlock not found. Set DEADLOCK_DIR to its folder in Steam.")


def installed_manifests(source: Path) -> list[str]:
    """Steam's version of each depot. They change with every update."""
    path = source.parents[1] / "appmanifest_1422450.acf"
    text = path.read_text() if path.is_file() else ""
    found = [re.search(rf'"{depot}"\s*{{\s*"manifest"\s*"(\d+)"', text) for depot in DEPOTS]
    if not all(found):
        raise SystemExit(f"Steam does not list an installed Deadlock in {path}")
    return [match[1] for match in found]


def check(target: Path = TARGET) -> Path:
    """The Steam folder that the links lead to."""
    marker = target / ".ready"
    lines = marker.read_text().splitlines() if marker.is_file() else []
    if not lines:
        raise SystemExit("Run mise run game first")
    source = Path(lines[0])
    if installed_manifests(source) != lines[1:]:
        raise SystemExit("Steam updated Deadlock. Run mise run game again")
    return source


def fetch(path: str) -> bytes:
    return subprocess.check_output(["curl", "-fsSL", "--retry", "2", f"{TRACKING}/{path}"])


def parse_manifest(data: str) -> tuple[str, Files]:
    version = re.search(r"Manifest ID / date\s+: (\d+)", data)[1]
    files: Files = {}
    for line in data.splitlines():
        fields = line.split(maxsplit=4)
        if len(fields) != 5 or not fields[0].isdigit() or fields[3] == "64":
            continue
        path = Path(fields[4].strip().replace("\\", "/"))
        if path.parts[0] == "game" and ".." not in path.parts:
            files[path] = (int(fields[0]), fields[2])
    return version, files


def stock_gameinfo(source: Path, digest: str, download: Callable[[str], bytes]) -> bytes:
    for data in (
        (source / GAMEINFO).read_bytes,
        lambda: download(GAMEINFO.as_posix()).replace(b"\r\n", b"\n").replace(b"\n", b"\r\n"),
    ):
        if hashlib.sha1(stock := data()).hexdigest() == digest:
            return stock
    raise SystemExit("Stock gameinfo.gi does not match Steam manifest")


def link_game(source: Path, target: Path, files: Files, gameinfo: bytes) -> None:
    """Make the target show exactly these files. Replaces a full copy from older versions."""
    for path, (size, _) in files.items():
        if path != GAMEINFO and (source / path).stat().st_size != size:
            raise SystemExit(f"Unexpected size: {source / path}")
    for folder, _, names in os.walk(target / "game"):
        for name in names:
            old = Path(folder) / name
            if old.relative_to(target) not in files:
                old.unlink()
    for path in files:
        link = target / path
        if link.is_symlink() and path != GAMEINFO and link.readlink() == source / path:
            continue
        link.parent.mkdir(parents=True, exist_ok=True)
        # Never write through an old link into the Steam folder.
        link.unlink(missing_ok=True)
        if path == GAMEINFO:
            link.write_bytes(gameinfo)
        else:
            link.symlink_to(source / path)


def refuse_running_server(target: Path) -> None:
    """The server of another checkout has its own links, so only one that mounts these counts."""
    if subprocess.run(["podman", "container", "exists", "glutenic-brawl"], check=False).returncode == 1:
        return
    mounts = subprocess.check_output(
        ["podman", "inspect", "--type", "container", "-f",
         "{{range .Mounts}}{{println .Source}}{{end}}", "glutenic-brawl"],
        text=True,
    ).split("\n")  # fmt: skip
    # Resolve both, because /home can be a link to /var/home.
    if not any(mounts) or target.resolve() in [Path(mount).resolve() for mount in mounts if mount]:
        raise SystemExit("Stop the server before refreshing the game links.")


def main() -> None:
    # Podman mounts this folder, so it must not be a link itself.
    source = find_deadlock().resolve()
    refuse_running_server(TARGET)
    installed = installed_manifests(source)
    files: Files = {}
    for depot, manifest in zip(DEPOTS, installed, strict=True):
        version, listed = parse_manifest(fetch(f"manifests/manifest_{depot}.txt").decode())
        if version != manifest:
            raise SystemExit(f"Steam depot {depot} differs from GameTracking; check for updates.")
        files |= listed
    for required in REQUIRED:
        if required not in files:
            raise SystemExit(f"Missing depot entry: {required}")

    gameinfo = stock_gameinfo(source, files[GAMEINFO][1], fetch)
    TARGET.parent.mkdir(mode=0o700, exist_ok=True)
    TARGET.mkdir(exist_ok=True)
    marker = TARGET / ".ready"
    marker.unlink(missing_ok=True)
    link_game(source, TARGET, files, gameinfo)
    marker.write_text("\n".join([str(source), *installed]) + "\n")
    print(f"Linked {len(files)} game files from {source}")


if __name__ == "__main__":
    match sys.argv[1:]:
        case []:
            main()
        case ["check"]:
            print(check())
        case _:
            raise SystemExit(__doc__)
