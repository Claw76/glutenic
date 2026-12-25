"""Offline tests for scripts/release_keys.sh with a fake minisign, so no real key is created."""

from __future__ import annotations

import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[1] / "scripts/release_keys.sh"
MINISIGN = """#!/usr/bin/env bash
[[ -z ${FAIL_BACKUP:-} || $3 != */backup.pub ]] || exit 1
printf 'comment\\nPUBLIC-%s\\n' "$3" > "$3"
printf secret > "$5"
"""


class ReleaseKeysTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.temp)
        self.root = self.temp / "repo"
        for folder in ("repo/scripts", "repo/launcher", "bin"):
            (self.temp / folder).mkdir(parents=True)
        shutil.copy(SCRIPT, self.root / "scripts")
        self.keys = self.root / "launcher/release-keys.txt"
        self.keys.write_text("# header\n")
        fake = self.temp / "bin/minisign"
        fake.write_text(MINISIGN)
        fake.chmod(0o755)

    def run_script(self, *args: str, **env: str) -> subprocess.CompletedProcess[str]:
        path = f"{self.temp / 'bin'}:{os.environ['PATH']}"
        return subprocess.run(
            ["bash", str(self.root / "scripts/release_keys.sh"), *args],
            env={**os.environ, "PATH": path, "HOME": str(self.temp), **env},
            capture_output=True,
            text=True,
            check=False,
        )

    def public(self) -> list[str]:
        return [line for line in self.keys.read_text().splitlines() if not line.startswith("#")]

    def test_first_keys_and_replacement(self) -> None:
        old, new = self.temp / "old", self.temp / "new"
        self.assertNotEqual(self.run_script("--replace", str(new)).returncode, 0)
        self.assertEqual(self.run_script(str(old)).returncode, 0)
        first = self.public()
        self.assertEqual(first, [f"PUBLIC-{old}/release.pub", f"PUBLIC-{old}/backup.pub"])

        refused = self.run_script(str(new))
        self.assertNotEqual(refused.returncode, 0)
        self.assertIn("--replace", refused.stderr)
        # The old folder still has the leaked key.
        self.assertNotEqual(self.run_script("--replace", str(old)).returncode, 0)
        self.assertEqual(self.public(), first)

        replaced = self.run_script("--replace", str(new))
        self.assertEqual(replaced.returncode, 0, replaced.stderr)
        self.assertIn("OLD backup key", replaced.stdout)
        self.assertEqual(self.public(), [f"PUBLIC-{new}/release.pub", f"PUBLIC-{new}/backup.pub"])
        self.assertTrue(self.keys.read_text().startswith("# header\n"))
        self.assertTrue((old / "backup.key").exists())

    def test_failure_keeps_the_old_keys(self) -> None:
        self.assertEqual(self.run_script(str(self.temp / "old")).returncode, 0)
        before = self.keys.read_text()
        failed = self.run_script("--replace", str(self.temp / "new"), FAIL_BACKUP="1")
        self.assertNotEqual(failed.returncode, 0)
        self.assertEqual(self.keys.read_text(), before)

    def test_refuses_a_folder_in_the_repository(self) -> None:
        self.assertNotEqual(self.run_script(str(self.root / "keys")).returncode, 0)
        self.assertEqual(self.public(), [])


if __name__ == "__main__":
    unittest.main()
