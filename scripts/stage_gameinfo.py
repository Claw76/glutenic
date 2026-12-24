"""Stage a patched server gameinfo.gi without touching the read-only game copy.

Adds the Deadworks startup search paths and the network settings for joining over Steam
SDR. The stock file is pinned by its Steam manifest, so any other layout fails.
"""

import argparse
import os
from pathlib import Path

SEARCH_PATHS = """\
\t\t\tGame\t\t\t\tcitadel/deadworks_mods
\t\t\tMod\t\t\t\tcitadel
\t\t\tWrite\t\t\t\tcitadel
\t\t\taddonroot\t\t\tcitadel/deadworks_addons
"""


def render_gameinfo(stock: str, sdr: bool) -> str:
    # (text before the insertion, inserted lines, text after it)
    edits = [("", SEARCH_PATHS, "\t\t\tGame\t\t\t\tcitadel\n")]
    if sdr:
        edits += [
            ("\n\tNetworkSystem\n\t{\n", "\t\tCreateListenSocketP2P\t2\n", ""),
            ("\n\tConVars\n\t{\t \n", '\t\t"net_p2p_listen_dedicated"\t"1"\n', ""),
        ]
    text = stock.replace("\r\n", "\n")
    for before, lines, after in edits:
        if text.count(before + after) != 1:
            raise ValueError(f"Unexpected stock gameinfo.gi near {before + after!r}")
        text = text.replace(before + after, before + lines + after)
    return text.replace("\n", "\r\n")


def stage_gameinfo(source: Path, dest: Path, sdr: bool) -> None:
    patched = render_gameinfo(source.read_bytes().decode(), sdr)
    dest.parent.mkdir(parents=True, exist_ok=True)
    staged = dest.with_name(dest.name + ".staging")
    staged.unlink(missing_ok=True)
    staged.write_bytes(patched.encode())
    staged.chmod(0o644)
    # os.replace replaces the destination symlink itself, never writing through it.
    os.replace(staged, dest)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="stock gameinfo.gi")
    parser.add_argument("dest", type=Path, help="per-server gameinfo.gi")
    args = parser.parse_args()
    stage_gameinfo(args.source, args.dest, sdr=True)
