"""Unit tests for safe static extraction and pinning in scripts/stage_harbor.py."""

import hashlib
import json
import lzma
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))

from stage_harbor import VPK_V2_MAGIC, HarborStageError, lzma2_filters, stage_harbor


def zlb_stream(data: bytes, prop: int = 0x10) -> bytes:
    packer = lzma.LZMACompressor(lzma.FORMAT_RAW, filters=lzma2_filters(prop))
    return b"zlb\x1a" + bytes([prop]) + packer.compress(data) + packer.flush()


class StageHarborTests(unittest.TestCase):
    def test_stages_only_the_pinned_vpk_from_the_installer(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            vpk = VPK_V2_MAGIC + b"vwrld_c\0maps/dl_harbor\0world\0synthetic"
            decoy = zlb_stream(b"not a vpk payload")
            exe = b"MZP\0" + bytes(64) + decoy + b"PADDING" + zlb_stream(vpk)
            archive = root / "dl_harbor_test.zip"
            with zipfile.ZipFile(archive, "w") as file:
                file.writestr("Client-Setup.exe", exe)
            pin = {
                "version": "2.3",
                "archive_file_id": 1865267,
                "archive_filename": archive.name,
                "archive_size_bytes": archive.stat().st_size,
                "archive_sha256": hashlib.sha256(archive.read_bytes()).hexdigest(),
                "client_vpk_size": len(vpk),
                "client_vpk_sha256": hashlib.sha256(vpk).hexdigest(),
            }

            def stage(**changes: str) -> Path:
                compat = {"deadlock_build": 6913, "maps": {"dl_harbor": pin | changes}}
                (root / "compat.json").write_text(json.dumps(compat))
                return stage_harbor(root, archive)

            staged = stage()
            self.assertEqual(staged, root / ".local/maps/dl_harbor.vpk")
            self.assertEqual(staged.read_bytes(), vpk)

            staged.unlink()
            for field in ("archive_sha256", "client_vpk_sha256"):
                with self.subTest(field), self.assertRaises(HarborStageError):
                    stage(**{field: "0" * 64})
                self.assertFalse(staged.exists())


if __name__ == "__main__":
    unittest.main()
