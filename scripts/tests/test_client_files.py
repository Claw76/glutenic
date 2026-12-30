"""Offline unit tests for scripts/client_files.py."""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import client_files

PINS = {"deadworks_commit": "a" * 40, "s2tool_image": "compiler@sha256:1"}
COMPILED = {"panorama/scripts/a.vjs_c": b"a", "panorama/images/flags/b.vtex_c": b"b"}


def write(folder: Path, files: dict[str, bytes]) -> None:
    for name, data in files.items():
        (folder / name).parent.mkdir(parents=True, exist_ok=True)
        (folder / name).write_bytes(data)


def read(folder: Path) -> dict[str, bytes]:
    return {p.relative_to(folder).as_posix(): p.read_bytes() for p in folder.rglob("*") if p.is_file()}


class BuildTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.cache = Path(temporary.name) / "cache"
        self.builds: list[tuple[str, str]] = []

    def build(self, output: dict[str, bytes], pins: dict[str, str] = PINS) -> Path:
        def fetch(commit: str, folder: Path) -> Path:
            write(folder, {
                "panorama/scripts/a.js": b"source",
                "panorama/images/flags/b.png": b"pixels",
                "panorama/images/flags/b.vtex": b"source",
                "panorama/layout/valve.xml": b"not ours",
            })  # fmt: skip
            self.commit = commit
            return folder

        def compile_source(image: str, source: Path, out: Path) -> None:
            self.assertFalse((source / "panorama/layout").exists(), "layouts must stay out")
            self.builds.append((self.commit, image))
            write(out, {**output, "compile.log": b"log"})

        with (
            mock.patch.object(client_files, "fetch_source", fetch),
            mock.patch.object(client_files, "compile_source", compile_source),
        ):
            return client_files.build(pins, self.cache)

    def test_builds_once_for_each_pin(self) -> None:
        folder = self.build(COMPILED)
        self.assertEqual(read(folder), COMPILED)
        self.assertEqual(self.build(COMPILED), folder)
        self.assertEqual(len(self.builds), 1)
        for name in PINS:
            self.assertNotEqual(self.build(COMPILED, {**PINS, name: "other"}), folder)
        self.assertEqual(len(self.builds), 3)

    def test_missing_or_extra_output_is_not_kept(self) -> None:
        script = "panorama/scripts/a.vjs_c"
        for output in ({script: b"a"}, {**COMPILED, "panorama/layout/x.vxml_c": b"x"}, {}):
            with self.assertRaisesRegex(SystemExit, "unexpected compiler output"):
                self.build(output)
            self.assertEqual(list(self.cache.iterdir()), [])


class WriteFilesTests(unittest.TestCase):
    def test_removes_old_files_and_keeps_unchanged_ones(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary)
            write(target, {"old/a": b"1", "same": b"2", "new": b"3"})
            before = (target / "same").stat().st_mtime_ns
            client_files.write_files({"same": b"2", "new": b"4"}, target)
            self.assertEqual(read(target), {"same": b"2", "new": b"4"})
            self.assertEqual((target / "same").stat().st_mtime_ns, before)


if __name__ == "__main__":
    unittest.main()
