import gzip
import hashlib
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import prepare_inputs as inputs


class ReleaseInputsTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.content = b"release fixture"
        self.sha = hashlib.sha256(self.content).hexdigest()
        self.url = "https://example.invalid/release.zip"

    def fetch(self, argv, **_):
        Path(argv[argv.index("--output") + 1]).write_bytes(self.content)

    def test_bad_cache_is_replaced_and_valid_cache_needs_no_network(self):
        cached = self.root / self.sha
        cached.write_bytes(b"corrupt")
        with patch.object(inputs.subprocess, "run", side_effect=self.fetch) as run:
            self.assertEqual(inputs.download(self.url, self.sha, self.root), cached)
            self.assertEqual(inputs.download(self.url, self.sha, self.root), cached)
            self.assertEqual(run.call_count, 1)
        self.assertEqual(cached.read_bytes(), self.content)

    def test_bad_download_never_becomes_cache_entry(self):
        expected = "0" * 64
        with patch.object(inputs.subprocess, "run", side_effect=self.fetch):
            with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
                inputs.download(self.url, expected, self.root)
        self.assertFalse((self.root / expected).exists())

    def test_extraction_selects_exact_member(self):
        source = self.root / "input.zip"
        with zipfile.ZipFile(source, "w") as archive:
            archive.writestr("dir/tool", self.content)
            archive.writestr("other/tool", "not selected")
        output = self.root / "out" / "tool"
        inputs.copy_asset(source, output, "dir/tool")
        self.assertEqual(output.read_bytes(), self.content)
        with self.assertRaisesRegex(ValueError, "exactly one member"):
            inputs.copy_asset(source, output, "tool")

    def test_gzip_extraction_preserves_content(self):
        source = self.root / "input.gz"
        source.write_bytes(gzip.compress(self.content))
        output = self.root / "output"
        inputs.copy_asset(source, output, "gzip")
        self.assertEqual(output.read_bytes(), self.content)
