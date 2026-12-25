"""Offline unit tests for scripts/check_repo.py."""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))

from check_repo import hook_problem


class HookTests(unittest.TestCase):
    def test_only_copies_with_the_hook_file_need_it(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            hook, installed = Path(temp, "hook"), Path(temp, "installed")
            self.assertIsNone(hook_problem(hook, installed))
            hook.write_text("new")
            self.assertIn("install -m 755", hook_problem(hook, installed) or "")
            installed.write_text("new")
            self.assertIsNotNone(hook_problem(hook, installed), "not executable")
            installed.chmod(0o755)
            self.assertIsNone(hook_problem(hook, installed))
            installed.write_text("old")
            self.assertIsNotNone(hook_problem(hook, installed))


if __name__ == "__main__":
    unittest.main()
