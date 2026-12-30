"""Read VPK v2 files. Game data is handled in server/content/."""

from __future__ import annotations

import struct
import zlib
from collections.abc import Iterator
from pathlib import Path

VPK_MAGIC = 0x55AA1234
INLINE_ARCHIVE = 0x7FFF


def _vpk_entries(tree: bytes) -> Iterator[tuple[str, int, bytes, int, int, int]]:
    pos = 0

    def text() -> str:
        nonlocal pos
        start, pos = pos, tree.index(b"\0", pos) + 1
        return tree[start : pos - 1].decode()

    for ext in iter(text, ""):
        for folder in iter(text, ""):
            for name in iter(text, ""):
                crc, preload, archive, offset, length, end = struct.unpack_from(
                    "<IHHIIH", tree, pos
                )
                if end != 0xFFFF:
                    raise ValueError(f"unexpected VPK entry terminator {end:#x}")
                pos += 18 + preload
                path = f"{name}.{ext}" if folder == " " else f"{folder}/{name}.{ext}"
                yield path, crc, tree[pos - preload : pos], archive, offset, length
    if pos != len(tree):
        raise ValueError("trailing bytes in VPK tree")


def read_vpk(path: Path, *names: str) -> dict[str, bytes]:
    """Read all files, or only `names`, verifying every CRC."""
    files: dict[str, bytes] = {}
    with path.open("rb") as directory:
        try:
            magic, version, tree_size = struct.unpack_from("<3I", directory.read(28))
            if (magic, version) != (VPK_MAGIC, 2):
                raise ValueError("not a VPK v2 file")
            for name, crc, preload, archive, offset, length in _vpk_entries(
                directory.read(tree_size)
            ):
                if names and name not in names:
                    continue
                if archive == INLINE_ARCHIVE:
                    directory.seek(28 + tree_size + offset)
                    data = preload + directory.read(length)
                else:
                    part = path.name.replace("_dir.vpk", f"_{archive:03d}.vpk")
                    with path.with_name(part).open("rb") as file:
                        file.seek(offset)
                        data = preload + file.read(length)
                if zlib.crc32(data) != crc:
                    raise ValueError(f"CRC mismatch for {name}")
                if name in files:
                    raise ValueError(f"duplicate VPK entry {name}")
                files[name] = data
        except (ValueError, struct.error) as exc:
            raise ValueError(f"{path}: {exc}") from exc
    if missing := set(names) - set(files):
        raise ValueError(f"{path} is missing {', '.join(sorted(missing))}")
    return files
