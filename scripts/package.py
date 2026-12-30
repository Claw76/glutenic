"""Collect finished builds into the files of a release.

    package.py ready <tag>     Check that this commit can become the release with this tag
    package.py collect <out>   Copy programs, notices and the server archive into a folder
    package.py list <folder>   Write release.json, which the launcher's updater reads

Signing happens later, in the protected part of the release workflow.
"""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

from compat import load_compat

ROOT = Path(__file__).resolve().parents[1]
WINDOWS, LINUX = "x86_64-pc-windows-msvc", "x86_64-unknown-linux-gnu"
OPENTUNNEL = ROOT / ".local/opentunnel"
# Release files by the name that the launcher looks for.
FILES = {
    "linux-x86_64": "glutenic-launcher-linux-x86_64",
    "windows-x86_64": "glutenic-launcher-windows-x86_64.exe",
    "server-windows-x86_64": "glutenic-server-windows-x86_64.zip",
    "notices": "THIRD-PARTY-NOTICES.txt",
}
LICENSE_NAMES = ("licen", "copying", "notice", "copyright", "unlicense", "ofl")


def ready(tag: str) -> None:
    version = load_compat()["launcher_version"]
    if tag != f"v{version}":
        raise SystemExit(f"The tag is {tag}, but launcher_version is {version}")
    keys = (ROOT / "launcher/release-keys.txt").read_text().splitlines()
    if len([line for line in keys if line and not line.startswith("#")]) < 2:
        raise SystemExit("launcher/release-keys.txt needs two keys: run mise run release-keys")


def license_files(manifest: Path) -> list[Path]:
    """Licenses inside a crate, or those of the repository it comes from."""
    folder = manifest.parent
    found = [
        path
        for path in sorted(folder.rglob("*"))
        if path.is_file()
        and path.suffix not in {".rs", ".json", ".toml", ".js", ".ts", ".py"}
        and any(word in path.name.lower() for word in LICENSE_NAMES)
        and "target" not in path.relative_to(folder).parts
    ]
    if any(path.parent == folder for path in found):
        return found
    for parent in folder.parents:
        shared = sorted(path for path in parent.glob("LICEN*") if path.is_file())
        if shared:
            return found + shared
        if (parent / "Cargo.lock").exists() or (parent / ".git").exists():
            break
    return found


def crate_licenses(directory: Path, root: str, target: str) -> dict[str, list[str]]:
    """License texts of all crates in a program, with the crates that use each one."""
    metadata = json.loads(
        subprocess.run(
            ["cargo", "metadata", "--locked", "--format-version=1", f"--filter-platform={target}"],
            cwd=directory,
            check=True,
            capture_output=True,
        ).stdout
    )
    packages = {package["id"]: package for package in metadata["packages"]}
    depends = {
        node["id"]: [
            dep["pkg"] for dep in node["deps"] if any(kind["kind"] is None for kind in dep["dep_kinds"])
        ]
        for node in metadata["resolve"]["nodes"]
    }
    start = next(key for key, package in packages.items() if package["name"] == root)
    texts: dict[str, list[str]] = {}
    seen, todo = {start}, [start]
    while todo:
        current = todo.pop()
        todo += (new := set(depends[current]) - seen)
        seen |= new
        package = packages[current]
        if current == start:
            continue
        found = [
            path.read_text(encoding="utf-8", errors="replace").strip()
            for path in license_files(Path(package["manifest_path"]))
        ]
        if not found and not package["license"]:
            raise SystemExit(f"{package['name']} {package['version']} has no license")
        # Some authors only name the license. Its text is in this file from other crates.
        authors = ", ".join(package["authors"]) or "not named"
        source = package["repository"] or package["homepage"]
        stated = f"License: {package['license']}\nAuthors: {authors}\nSource: {source}"
        for text in found or [stated]:
            texts.setdefault(text, []).append(f"{package['name']} {package['version']}")
    return texts


def notices() -> str:
    """Everything that a release contains and we did not write."""
    texts: dict[str, set[str]] = {}
    programs = [
        (ROOT / "launcher", "glutenic-launcher", LINUX),
        (ROOT / "launcher", "glutenic-launcher", WINDOWS),
        (OPENTUNNEL / "source", "opentunnel-cli", WINDOWS),
    ]
    for program in programs:
        for text, users in crate_licenses(*program).items():
            texts.setdefault(text, set()).update(users)
    dotnet = Path(
        os.environ.get("DOTNET_ROOT") or Path(shutil.which("dotnet") or "").resolve().parent
    )
    for name, path in {
        "Deadworks": ROOT / "third_party/deadworks/LICENSE",
        "Deadworks client scripts": ROOT / "third_party/deadworks/client-bootstrap-LICENSE.txt",
        "OpenTunnel": ROOT / "third_party/opentunnel/LICENSE",
        "ZstdSharp": ROOT / "third_party/zstdsharp/LICENSE",
        "Zstandard, which ZstdSharp is ported from": ROOT / "third_party/zstdsharp/LICENSE-zstd",
        ".NET runtime, in glutenic-host": dotnet / "LICENSE.txt",
        ".NET runtime components, in glutenic-host": dotnet / "ThirdPartyNotices.txt",
    }.items():
        texts.setdefault(path.read_text(encoding="utf-8-sig").strip(), set()).add(name)
    intro = (
        "Glutenic is licensed under the AGPL-3.0; see LICENSE and NOTICE.md in its source code.\n"
        "It contains the following software from others."
    )
    parts = [intro]
    for text, users in sorted(texts.items(), key=lambda item: sorted(item[1])):
        parts.append(", ".join(sorted(users)) + "\n\n" + text)
    return ("\n\n" + "=" * 80 + "\n\n").join(parts) + "\n"


def collect(out: Path) -> None:
    out.mkdir(parents=True)
    release = ROOT / "launcher/target"
    shutil.copy2(release / "release/glutenic-launcher", out / FILES["linux-x86_64"])
    shutil.copy2(release / WINDOWS / "release/glutenic-launcher.exe", out / FILES["windows-x86_64"])
    if b"vcruntime140" in (out / FILES["windows-x86_64"]).read_bytes().lower():
        raise SystemExit("The Windows launcher needs VCRUNTIME140.dll; see launcher/.cargo/config.toml")
    (out / FILES["notices"]).write_text(notices(), encoding="utf-8")

    plugins = ROOT / "server/plugin/bin/Release/net10.0"
    contents = {
        "opentunnel.exe": OPENTUNNEL / "opentunnel.exe",
        "README.md": ROOT / "README.md",
        "HOSTING.md": ROOT / "HOSTING.md",
        "LICENSE": ROOT / "LICENSE",
        "NOTICE.md": ROOT / "NOTICE.md",
        "THIRD-PARTY-NOTICES.txt": out / FILES["notices"],
        "game/bin/win64/configs/deadworks.jsonc": ROOT / "server/config/deadworks.jsonc",
    }
    for name in ("StreetBrawl.dll", "Glutenic.Content.dll", "ZstdSharp.dll"):
        contents[f"game/bin/win64/managed/plugins/{name}"] = plugins / name
    host = ROOT / "server/host/bin/publish"
    contents |= {path.relative_to(host).as_posix(): path for path in host.rglob("*") if path.is_file()}
    with zipfile.ZipFile(out / FILES["server-windows-x86_64"], "w", zipfile.ZIP_DEFLATED) as archive:
        for name, path in sorted(contents.items()):
            archive.write(path, name)


def write_list(folder: Path) -> None:
    files = {}
    for key, name in FILES.items():
        data = (folder / name).read_bytes()
        files[key] = {"name": name, "size": len(data), "sha256": hashlib.sha256(data).hexdigest()}
    release = {
        "product": "glutenic-launcher",
        "version": load_compat()["launcher_version"],
        "files": files,
    }
    (folder / "release.json").write_text(json.dumps(release, indent=2) + "\n")


if __name__ == "__main__":
    match sys.argv[1:]:
        case ["ready", tag]:
            ready(tag)
        case ["collect", folder]:
            collect(Path(folder))
        case ["list", folder]:
            write_list(Path(folder))
        case _:
            raise SystemExit(__doc__)
