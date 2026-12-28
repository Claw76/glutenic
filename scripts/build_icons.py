#!/usr/bin/env python3
"""Render the launcher's icons from assets/*.svg. Needs ImageMagick with librsvg.

Up to 32 px the icon is a drawing of its own, without the wheat ear: Windows takes the 32 px image for
title bars and the 128 px one for the taskbar.
"""

from __future__ import annotations

import struct
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "launcher/icons"
# Source drawing, its viewBox width, and the sizes drawn from it.
DRAWINGS = (
    (ROOT / "assets/icon-small.svg", 16, (16, 20, 24, 32)),
    (ROOT / "assets/icon.svg", 64, (48, 64, 128, 256)),
)


def render(svg: Path, view: int, size: int, kind: str) -> bytes:
    # Draw at four times the size, then scale down, so that edges stay even.
    command = ["magick", "-background", "none", "-density", str(96 * 4 * size / view), str(svg)]
    command += ["-resize", f"{size}x{size}!", "-strip", "-depth", "8", f"{kind}:-"]
    return subprocess.run(command, check=True, capture_output=True).stdout


def bitmap(rgba: bytes, size: int) -> bytes:
    """An icon's bitmap: a header, BGRA rows from the bottom up, and a mask that alpha makes unused."""
    header = struct.pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0, 0, 0, 0, 0, 0)
    pixels = bytearray(rgba)
    pixels[0::4], pixels[2::4] = rgba[2::4], rgba[0::4]
    stride = size * 4
    rows = b"".join(pixels[y * stride : (y + 1) * stride] for y in reversed(range(size)))
    return header + rows + bytes((size + 31) // 32 * 4 * size)


def ico(images: list[tuple[int, bytes]]) -> bytes:
    directory = struct.pack("<HHH", 0, 1, len(images))
    offset = len(directory) + 16 * len(images)
    for size, data in images:
        directory += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    return directory + b"".join(data for _, data in images)


def main() -> None:
    images = []
    for svg, view, sizes in DRAWINGS:
        for size in sizes:
            if size == 256:
                data = render(svg, view, size, "png")
                (OUT / "icon-256.png").write_bytes(data)
            else:
                data = bitmap(render(svg, view, size, "rgba"), size)
            images.append((size, data))
    (OUT / "icon.ico").write_bytes(ico(images))


if __name__ == "__main__":
    main()
