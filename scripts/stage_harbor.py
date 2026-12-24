"""Safely fetch, verify, extract and stage the pinned dl_harbor map VPK.

Never executes the downloaded installer. Checks the archive against its compat.json
pin, statically decodes the Inno Setup LZMA2 stream that holds dl_harbor.vpk, checks
the map's own pin and stages it in .local/maps.
"""

import argparse
import hashlib
import lzma
import subprocess
import zipfile
from pathlib import Path

from compat import load_compat

VPK_V2_MAGIC = b"\x34\x12\xaa\x55\x02\x00\x00\x00"
ZLB_MAGIC = b"zlb\x1a"


class HarborStageError(RuntimeError):
    pass


def matches_pin(path: Path, size: int, sha256: str) -> bool:
    if path.stat().st_size != size:
        return False
    with path.open("rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest() == sha256


def lzma2_filters(prop: int) -> list[dict[str, int]]:
    size = 0xFFFFFFFF if prop == 40 else (2 | (prop & 1)) << (prop // 2 + 11)
    return [{"id": lzma.FILTER_LZMA2, "dict_size": size}]


def find_vpk_stream(exe: bytes) -> tuple[int, lzma.LZMADecompressor]:
    """Scan the installer's LZMA2 streams for the one holding dl_harbor.vpk."""
    pos = -1
    while (pos := exe.find(ZLB_MAGIC, pos + 1, -1)) >= 0:
        prop, start = exe[pos + 4], pos + 5
        if prop > 40:
            continue
        probe, stream = (
            lzma.LZMADecompressor(lzma.FORMAT_RAW, filters=lzma2_filters(prop))
            for _ in range(2)
        )
        try:
            head = probe.decompress(exe[start : start + 65536], max_length=128)
        except lzma.LZMAError:
            continue
        if head.startswith(VPK_V2_MAGIC) and b"maps/dl_harbor" in head:
            return start, stream
    raise HarborStageError("Could not locate dl_harbor.vpk inside the installer")


def stage_harbor(
    root: Path, archive: Path | None = None, download: bool = False
) -> Path:
    compat = load_compat(root / "compat.json")
    pin = compat["maps"]["dl_harbor"]
    vpk_pin = pin["client_vpk_size"], pin["client_vpk_sha256"]
    maps = root / ".local/maps"
    vpk = maps / "dl_harbor.vpk"
    if not vpk.is_file() or not matches_pin(vpk, *vpk_pin):
        archive = archive or maps / "harbor/raw" / pin["archive_filename"]
        if not archive.is_file():
            if not download:
                raise HarborStageError(
                    f"Harbor archive missing at {archive}. Use --download or --archive."
                )
            archive.parent.mkdir(parents=True, exist_ok=True)
            url = f"https://gamebanana.com/dl/{pin['archive_file_id']}"
            subprocess.run(
                ["curl", "-fSL", "-C", "-", "--retry", "5", "-o", archive, url],
                check=True,
            )
        if not matches_pin(archive, pin["archive_size_bytes"], pin["archive_sha256"]):
            raise HarborStageError(f"{archive} does not match its compat.json pin")
        with zipfile.ZipFile(archive) as file:
            exe = file.read("Client-Setup.exe")
        start, stream = find_vpk_stream(exe)
        maps.mkdir(parents=True, exist_ok=True)
        staged = vpk.with_suffix(".tmp")
        try:
            with staged.open("wb") as out:
                for offset in range(start, len(exe), 1024 * 1024):
                    out.write(stream.decompress(exe[offset : offset + 1024 * 1024]))
                    if stream.eof:
                        break
            if not matches_pin(staged, *vpk_pin):
                raise HarborStageError("Extracted dl_harbor.vpk does not match its pin")
            staged.replace(vpk)
        finally:
            staged.unlink(missing_ok=True)
    print(f"Staged verified {vpk} (v{pin['version']})")
    return vpk


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, help="pre-downloaded archive")
    parser.add_argument("--download", action="store_true", help="download if missing")
    args = parser.parse_args()
    stage_harbor(Path(__file__).resolve().parents[1], args.archive, args.download)
