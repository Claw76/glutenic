"""Read pinned Deadlock/Deadworks/client compatibility versions from compat.json."""

import json
import sys
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[1]
COMPAT_PATH = ROOT / "compat.json"


def load_compat(path: Path = COMPAT_PATH) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8"))


if __name__ == "__main__":
    print(load_compat()[sys.argv[1]])
