"""Offline unit tests for scripts/check_updates.py."""

from __future__ import annotations

import sys
import unittest
import urllib.error
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))

import check_updates
from check_updates import (
    LATEST_RELEASE,
    STEAM_INF,
    Page,
    check,
    parse_build,
    parse_release,
)

PINS = {"deadlock_build": 100, "deadworks_version": "v1.2.3"}


def pages(build: str = "100", tag: str = "tag/v1.2.3") -> dict[str, Page]:
    return {
        STEAM_INF: (STEAM_INF, f"ClientVersion={build}\r\nServerVersion=1\r\n"),
        LATEST_RELEASE: (f"https://example.test/releases/{tag}", "<html>"),
    }


class CheckUpdatesTests(unittest.TestCase):
    def test_parsers_read_only_the_expected_field(self) -> None:
        self.assertEqual(parse_build(("", "ServerVersion=2\nClientVersion=100\n")), 100)
        self.assertEqual(parse_release(("https://example.test/releases/tag/v1.2.3", "")), "v1.2.3")
        for text in ("", "ServerVersion=100\n", "ClientVersion=\n", "ClientVersion=10x\n"):
            with self.subTest(text=text), self.assertRaises(ValueError):
                parse_build(("", text))
        # GitHub redirects here when a repository has no release.
        with self.assertRaises(ValueError):
            parse_release(("https://example.test/releases", "releases/tag/v9.9.9"))

    def test_exit_code_and_lines(self) -> None:
        for source, expected, words in (
            (pages(), 0, ("100 is current", "v1.2.3 is current")),
            (pages(build="101"), 1, ("pinned 100, latest 101", "is current")),
            (pages(tag="tag/v1.3.0"), 1, ("is current", "pinned v1.2.3, latest v1.3.0")),
            (pages(build="?"), 2, ("check failed", "is current")),
            (pages(build="101", tag=""), 2, ("latest 101", "check failed")),
        ):
            with self.subTest(expected=expected, words=words):
                code, lines = check(PINS, source.__getitem__)
                self.assertEqual((code, len(lines)), (expected, 2))
                for line, word in zip(lines, words, strict=True):
                    self.assertIn(word, line)

    def test_network_errors_and_missing_pins_fail_the_check(self) -> None:
        def offline(_url: str) -> Page:
            raise urllib.error.URLError("offline")

        self.assertEqual(check(PINS, offline)[0], 2)
        self.assertEqual(check({}, pages().__getitem__)[0], 2)

    def test_every_check_names_a_real_pin(self) -> None:
        compat = check_updates.load_compat()
        for _name, key, _url, _parse in check_updates.CHECKS:
            self.assertIn(key, compat)


if __name__ == "__main__":
    unittest.main()
