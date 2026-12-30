"""Unit tests for scripts/status.py and scripts/host deploy."""

from __future__ import annotations

import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))

import status

CONSOLE_OUTPUT = """\
Server:  Running [192.0.2.1:27015]
hostname : Glutenic Street Brawl
steamid  : [A:1:123456789:12345] (90000000000000000)
players  : 2 humans, 1 bots (0 max) (hibernating)
loaded spawngroup(  1)  : SV:  [1: dl_midtown | main lump | mapload]
Game State: 6 (PreGameWait)
#end
"""


class StatusTests(unittest.TestCase):
    def probe(self, configured: str | None, actual: str) -> str:
        with tempfile.TemporaryDirectory() as raw:
            path = Path(raw) / "password"
            if configured is not None:
                path.write_text(f"{configured}\n")
            return status.probe(
                path,
                podman=lambda *args: "true\n",
                console=lambda _name, command: CONSOLE_OUTPUT
                if command == "status"
                else f"sv_password = {actual}\n",
            )

    def test_probe_reads_console_and_checks_password(self) -> None:
        line = (
            "Steam SDR [A:1:123456789:12345] Glutenic Street Brawl dl_midtown "
            "2 humans (1 bots) state=6 (PreGameWait); "
        )
        self.assertEqual(self.probe("secret", "secret"), line + "password set")
        self.assertEqual(self.probe(None, ""), line + "no password")
        for configured, actual in (("secret", "other"), ("secret", ""), (None, "secret")):
            with (
                self.subTest(configured=configured, actual=actual),
                self.assertRaisesRegex(status.StatusError, "does not match"),
            ):
                self.probe(configured, actual)

    def test_require_idle_only_allows_stopped_or_empty_servers(self) -> None:
        def check(players: str, names: str = f"other\n{status.CONTAINER}\n") -> str:
            return status.require_idle(
                podman=lambda *args: names,
                console=lambda _name, *command: players,
            )

        self.assertIn("stopped", check("", names="glutenic-brawl-probe\n"))
        self.assertIn(
            "empty", check("players  : 0 humans, 0 bots (0 max) (hibernating)\n")
        )
        for players in (
            "players  : 1 humans, 0 bots (0 max) (hibernating)\n",
            "players  : 0 humans, 1 bots (0 max) (hibernating)\n",
            "players  : 0 humans, 0 bots (0 max) (not hibernating)\n",
            "",
        ):
            with self.subTest(players=players), self.assertRaises(status.StatusError):
                check(players)

        def broken(*_args: str) -> str:
            raise status.StatusError("podman ps failed")

        with self.assertRaises(status.StatusError):
            status.require_idle(podman=broken)

    def test_host_deploy_keeps_live_plugin_when_server_is_occupied(self) -> None:
        for humans, expected in ((1, "live"), (0, "new")):
            with self.subTest(humans=humans), tempfile.TemporaryDirectory() as raw:
                root = Path(raw)
                (root / "scripts").symlink_to(ROOT / "scripts")
                built = root / "server/plugin/bin/Release/net10.0/StreetBrawl.dll"
                live = root / ".local/plugins/StreetBrawl.dll"
                for path, text in ((built, "new"), (live, "live")):
                    path.parent.mkdir(parents=True)
                    path.write_text(text)
                    for library in ("Glutenic.Content.dll", "ZstdSharp.dll"):
                        path.with_name(library).write_text(text)
                podman = root / "bin/podman"
                podman.parent.mkdir()
                podman.write_text(
                    "#!/bin/sh\n"
                    f'[ "$1" = ps ] && echo {status.CONTAINER} && exit\n'
                    f'echo "players : {humans} humans, 0 bots (0 max) (hibernating)"\n'
                )
                podman.chmod(0o755)
                result = subprocess.run(
                    ["bash", "scripts/host", "deploy"],
                    cwd=root,
                    env=dict(os.environ, PATH=f"{podman.parent}:{os.environ['PATH']}"),
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(result.returncode, 1 if humans else 0, result.stderr)
                self.assertEqual(live.read_text(), expected)
                for library in ("Glutenic.Content.dll", "ZstdSharp.dll"):
                    self.assertEqual(live.with_name(library).read_text(), expected)

    def test_stopped_container_reports_stopped(self) -> None:
        with self.assertRaisesRegex(status.StatusError, "Server stopped"):
            status.probe(podman=lambda *args: "false\n")


if __name__ == "__main__":
    unittest.main()
