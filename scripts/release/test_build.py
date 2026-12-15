import pathlib
import sys
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))

import build  # noqa: E402


class ReleaseNotesTests(unittest.TestCase):
    assets = [
        {"name": "v2FlashL-windows-64-desktop.zip"},
        {"name": "v2FlashL-windows-arm64-desktop.zip"},
        {"name": "v2FlashL-linux-64.zip"},
        {"name": "v2FlashL-linux-arm64.zip"},
    ]

    def test_single_header_and_one_list_entry_per_asset(self):
        notes = build.release_notes("8.0.5-07", "8.0.5.7", "8.0.5", self.assets)

        self.assertEqual(1, notes.count("# v2Flux"))
        self.assertEqual(4, notes.count("- `"))
        for asset in self.assets:
            self.assertIn(f"- `{asset['name']}`", notes)

    def test_header_precedes_the_list(self):
        notes = build.release_notes("8.0.5-07", "8.0.5.7", "8.0.5", self.assets)

        self.assertTrue(notes.startswith("# v2Flux 8.0.5-07 (8.0.5.7)\n"))
        self.assertLess(notes.index("# v2Flux"), notes.index("- `"))


if __name__ == "__main__":
    unittest.main()
