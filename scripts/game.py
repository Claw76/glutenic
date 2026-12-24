"""Copy only files listed in the matching Steam depots into a private server tree."""

import hashlib
import os
import re
import shutil
import subprocess
from pathlib import Path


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


source = find_deadlock()
target = Path(".local/game")
# The server of another checkout has its own copy, so only a container that mounts this one counts.
if subprocess.run(["podman", "container", "exists", "glutenic-brawl"], check=False).returncode != 1:
    mounts = subprocess.check_output(
        ["podman", "inspect", "--type", "container", "-f",
         "{{range .Mounts}}{{println .Source}}{{end}}", "glutenic-brawl"],
        text=True,
    ).split("\n")  # fmt: skip
    # Resolve both, because /home can be a link to /var/home.
    if not any(mounts) or target.resolve() in [Path(mount).resolve() for mount in mounts if mount]:
        raise SystemExit("Stop the server before refreshing the game copy.")
manifest = (source.parents[1] / "appmanifest_1422450.acf").read_text()
tracking = (
    "https://raw.githubusercontent.com/SteamDatabase/GameTracking-Deadlock/master"
)


def fetch(path):
    return subprocess.check_output(
        ["curl", "-fsSL", "--retry", "2", f"{tracking}/{path}"]
    )


files = {}
for depot in (1422451, 1422452, 1422456):
    data = fetch(f"manifests/manifest_{depot}.txt").decode()
    version = re.search(r"Manifest ID / date\s+: (\d+)", data)[1]
    if not re.search(rf'"{depot}"\s*{{\s*"manifest"\s*"{version}"', manifest):
        raise SystemExit(
            f"Steam depot {depot} differs from GameTracking; check for updates."
        )
    for line in data.splitlines():
        fields = line.split(maxsplit=4)
        if len(fields) != 5 or not fields[0].isdigit() or fields[3] == "64":
            continue
        path = Path(fields[4].strip().replace("\\", "/"))
        if path.parts[0] == "game" and ".." not in path.parts:
            files[path] = (int(fields[0]), fields[2])

for required in (
    "game/bin/win64/engine2.dll",
    "game/citadel/maps/dl_midtown.vpk",
    "game/citadel/gameinfo.gi",
):
    if Path(required) not in files:
        raise SystemExit(f"Missing depot entry: {required}")

target.parent.mkdir(mode=0o700, exist_ok=True)
target.mkdir(exist_ok=True)
marker = target / ".ready"
marker.unlink(missing_ok=True)
for old in (target / "game").rglob("*"):
    if old.is_file() and old.relative_to(target) not in files:
        old.unlink()
for path, (size, digest) in files.items():
    src, dst = source / path, target / path
    dst.parent.mkdir(parents=True, exist_ok=True)
    if (
        path == Path("game/citadel/gameinfo.gi")
        and hashlib.sha1(src.read_bytes()).hexdigest() != digest
    ):
        stock = fetch(path).replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
        if hashlib.sha1(stock).hexdigest() != digest:
            raise SystemExit("Stock gameinfo.gi does not match Steam manifest")
        dst.write_bytes(stock)
        continue
    if src.stat().st_size != size:
        raise SystemExit(f"Unexpected size: {src}")
    if (
        dst.exists()
        and dst.stat().st_size == size
        and dst.stat().st_mtime_ns == src.stat().st_mtime_ns
    ):
        continue
    shutil.copy2(src, dst)
marker.touch()
print(f"Staged {len(files)} game files")
