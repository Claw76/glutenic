"""Link an invented game folder. No Steam, network or Valve files needed."""

import hashlib
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import game

STOCK = b"stock\r\ninfo\r\n"
MANIFEST = """\
Manifest ID / date     : 77 / 01/01/2026 00:00:00
          Size Chunks File SHA                                 Flags Name
             5      1 aa                                           0 game\\citadel\\maps\\my map.vpk
             0      0 bb                                          64 game\\citadel\\maps
            12      1 cc                                           0 game\\citadel\\gameinfo.gi
             3      1 dd                                           0 other\\file
             3      1 ee                                           0 game\\..\\escape
"""


class LinkTests(unittest.TestCase):
    def setUp(self) -> None:
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        library = Path(temp.name).resolve() / "steamapps"
        self.source, self.target = library / "common/Deadlock", Path(temp.name) / "links"
        self.map = Path("game/citadel/maps/my map.vpk")
        for path, data in {
            self.map: b"12345",
            game.GAMEINFO: b"changed by a mod manager",
            Path("game/citadel/cfg/autoexec.cfg"): b"personal",
            Path("game/citadel/addons/mod.vpk"): b"mod",
        }.items():
            (self.source / path).parent.mkdir(parents=True, exist_ok=True)
            (self.source / path).write_bytes(data)
        self.manifest = library / "appmanifest_1422450.acf"
        self.install("77")
        self.files = game.parse_manifest(MANIFEST)[1]

    def install(self, version: str) -> None:
        self.manifest.write_text(
            "".join(f'"{depot}"\n{{\n"manifest" "{version}"\n}}\n' for depot in game.DEPOTS)
        )

    def link(self) -> None:
        self.target.mkdir(exist_ok=True)
        game.link_game(self.source, self.target, self.files, STOCK)

    def listing(self) -> list[Path]:
        return sorted(p.relative_to(self.target) for p in self.target.rglob("*") if not p.is_dir())

    def test_manifest(self) -> None:
        version, files = game.parse_manifest(MANIFEST)
        self.assertEqual(version, "77")
        self.assertEqual(files, {self.map: (5, "aa"), game.GAMEINFO: (12, "cc")})

    def test_links_only_listed_files(self) -> None:
        self.link()
        self.assertEqual(self.listing(), sorted(self.files))
        self.assertEqual((self.target / self.map).readlink(), self.source / self.map)
        info = self.target / game.GAMEINFO
        self.assertFalse(info.is_symlink())
        self.assertEqual(info.read_bytes(), STOCK)

    def test_replaces_old_copies_and_never_touches_steam(self) -> None:
        for path, data in {self.map: b"copy", Path("game/old.dll"): b"old"}.items():
            (self.target / path).parent.mkdir(parents=True, exist_ok=True)
            (self.target / path).write_bytes(data)
        info = self.target / game.GAMEINFO
        info.symlink_to(self.source / game.GAMEINFO)
        self.link()
        self.link()
        self.assertEqual(self.listing(), sorted(self.files))
        self.assertEqual((self.target / self.map).read_bytes(), b"12345")
        self.assertEqual((self.source / self.map).read_bytes(), b"12345")
        self.assertEqual((self.source / game.GAMEINFO).read_bytes(), b"changed by a mod manager")

    def test_wrong_size_changes_nothing(self) -> None:
        self.link()
        (self.source / self.map).write_bytes(b"half")
        (self.target / "game/keep").touch()
        with self.assertRaises(SystemExit):
            self.link()
        self.assertTrue((self.target / "game/keep").exists())

    def test_stock_gameinfo(self) -> None:
        digest = hashlib.sha1(STOCK).hexdigest()
        self.assertEqual(game.stock_gameinfo(self.source, digest, lambda _: b"stock\ninfo\n"), STOCK)
        with self.assertRaises(SystemExit):
            game.stock_gameinfo(self.source, digest, lambda _: b"other")
        (self.source / game.GAMEINFO).write_bytes(STOCK)
        self.assertEqual(game.stock_gameinfo(self.source, digest, lambda _: self.fail()), STOCK)

    def test_check(self) -> None:
        self.link()
        marker = self.target / ".ready"
        # Empty is what older versions wrote next to a full copy.
        for text in (None, ""):
            if text is not None:
                marker.write_text(text)
            with self.assertRaisesRegex(SystemExit, "Run mise run game first"):
                game.check(self.target)
        marker.write_text(f"{self.source}\n77\n77\n77\n")
        self.assertEqual(game.check(self.target), self.source)
        self.install("78")
        with self.assertRaisesRegex(SystemExit, "Steam updated Deadlock"):
            game.check(self.target)
        self.manifest.unlink()
        with self.assertRaisesRegex(SystemExit, "does not list"):
            game.check(self.target)


if __name__ == "__main__":
    unittest.main()
