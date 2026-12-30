"""Unit tests for the live plugin swap: when it is allowed and how it rolls back."""

from __future__ import annotations

import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))

import hot_reload
from status import CONTAINER, StatusError

IDLE = "players  : 0 humans, 0 bots (0 max) (hibernating)\n"
BUSY = "players  : 2 humans, 0 bots (0 max) (not hibernating)\n"


class HotReloadTests(unittest.TestCase):
    def keeps_state(self, reply: str, players: str = BUSY, names: str = CONTAINER) -> bool:
        return hot_reload.keeps_state(
            CONTAINER,
            3,
            podman=lambda *_args: names,
            console=lambda _name, command: players if command == "status" else reply,
        )

    def test_running_match_needs_matching_state_support(self) -> None:
        self.assertTrue(self.keeps_state("[Reload] ready schema=3 phase=InMatch"))
        for reply in (
            "[Reload] ready schema=2 phase=InMatch",
            "Unknown command: dw_reloadstatus",
            "[Reload] blocked schema=3 reason=match is starting",
        ):
            with self.subTest(reply=reply), self.assertRaises(StatusError):
                self.keeps_state(reply)

    def test_empty_server_may_change_schema(self) -> None:
        self.assertFalse(self.keeps_state("Unknown command", IDLE))
        self.assertFalse(self.keeps_state("[Reload] ready schema=2 phase=Lobby", IDLE))
        with self.assertRaises(StatusError):
            self.keeps_state("", IDLE, names="other")

    def swap(self, outcomes: dict[bytes, str], ready: bool = True) -> tuple[str, bytes]:
        """Run a swap where each installed DLL produces the given log."""
        with tempfile.TemporaryDirectory() as raw:
            live, built = Path(raw) / "live.dll", Path(raw) / "built.dll"
            live.write_bytes(b"old")
            built.write_bytes(b"new")
            try:
                result = hot_reload.hot_reload(
                    CONTAINER,
                    live,
                    built,
                    3,
                    logs=lambda _name, _since: outcomes[live.read_bytes()],
                    podman=lambda *_args: CONTAINER,
                    console=lambda _name, command: IDLE
                    if command == "status"
                    else "[Reload] ready schema=3 phase=InMatch" * ready,
                )
            except hot_reload.ReloadError as exc:
                result = f"error: {exc}"
            return result, live.read_bytes()

    def test_swap_reports_restored_state_or_rolls_back(self) -> None:
        good = "[Reload] Restored Normal phase=InMatch players=2\n[Glutenic] Reloaded\n"
        failed = "[PluginLoader] Failed to reload StreetBrawl.dll: boom\n"
        self.assertEqual(self.swap({b"new": good}), (good.splitlines()[0], b"new"))

        for broken in (failed, "[Reload] Not restored: schema 1\n[Glutenic] Reloaded\n"):
            result, live = self.swap({b"new": broken, b"old": good})
            self.assertEqual(live, b"old")
            self.assertIn("previous plugin is back", result)

        result, _ = self.swap({b"new": failed, b"old": failed})
        self.assertIn("also failed", result)
        self.assertEqual(
            self.swap({b"new": "[Glutenic] Reloaded\n"}, ready=False),
            ("Loaded with default settings", b"new"),
        )

    def test_changed_item_data_needs_a_restart(self) -> None:
        for code, stderr in ((0, ""), (1, "glutenic-host: This build changes item data\n")):
            result = subprocess.CompletedProcess([], code, "", stderr)
            with (
                self.subTest(code=code),
                mock.patch.object(hot_reload.subprocess, "run", return_value=result),
            ):
                if code:
                    with self.assertRaisesRegex(StatusError, "^This build changes"):
                        hot_reload.approve(Path("a.dll"), Path("content"), Path("b.dll"))
                else:
                    hot_reload.approve(Path("a.dll"), Path("content"), Path("b.dll"))

    def test_changed_libraries_need_a_restart(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            built, live = Path(raw, "built/Mod.dll"), Path(raw, "live/Mod.dll")
            for path in (built, live):
                path.parent.mkdir()
                path.write_bytes(path.parent.name.encode())
                path.with_name("Library.dll").write_bytes(b"same")
            ok = subprocess.CompletedProcess([], 0, "", "")
            with mock.patch.object(hot_reload.subprocess, "run", return_value=ok):
                hot_reload.approve(built, Path("content"), live)
                built.with_name("Library.dll").write_bytes(b"changed")
                with self.assertRaisesRegex(StatusError, "^Library.dll changed"):
                    hot_reload.approve(built, Path("content"), live)

    def test_schema_is_read_from_the_plugin_source(self) -> None:
        self.assertGreaterEqual(hot_reload.source_schema(), 1)


if __name__ == "__main__":
    unittest.main()
