import contextlib
import hashlib
import io
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import publish


class PublisherTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.dist = Path(temp.name) / "release # candidate"
        self.dist.mkdir()
        self.commit = "0123456789abcdef0123456789abcdef01234567"
        self.tag = "v8.0.5.2"
        self.assets = []
        for rid, (name, os_name, arch, root) in publish.TARGETS.items():
            path = self.dist / name
            with zipfile.ZipFile(path, "w") as archive:
                archive.writestr(f"{root}/LICENSE.txt", "example")
            self.assets.append({
                "name": name, "rid": rid, "os": os_name, "arch": arch, "assetRoot": root,
                "size": path.stat().st_size, "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
            })
        self.manifest = {
            "product": "v2FlashL", "version": self.tag[1:], "displayVersion": "8.0.5-02", "tag": self.tag,
            "channel": publish.REPO, "commit": self.commit, "dirty": False, "assets": self.assets,
        }
        self.save_manifest()
        self.save_sums()
        (self.dist / publish.NOTES).write_text("# Release notes\n", encoding="utf-8")

    def save_manifest(self):
        (self.dist / publish.MANIFEST).write_text(json.dumps(self.manifest), encoding="utf-8")

    def save_sums(self):
        checksums = "".join(f"{asset['sha256']}  {asset['name']}\n" for asset in self.assets)
        (self.dist / publish.CHECKSUMS).write_text(checksums, encoding="utf-8")

    def fake_gh(self, sha=None, failed_action=None):
        def invoke(cmd, **kwargs):
            self.assertEqual(self.dist, kwargs["cwd"])
            self.assertTrue(kwargs["check"])
            if cmd[1:3] == failed_action:
                raise subprocess.CalledProcessError(1, cmd)
            return subprocess.CompletedProcess(cmd, 0, stdout=(sha or self.commit) + "\n")

        return patch.object(publish.subprocess, "run", side_effect=invoke)

    def test_dry_run_never_executes_gh(self):
        out = io.StringIO()
        with patch.object(publish.subprocess, "run") as run, contextlib.redirect_stdout(out):
            self.assertEqual(0, publish.main(["--dist", str(self.dist), "--dry-run"]))
        run.assert_not_called()
        self.assertIn("no GitHub requests made", out.getvalue())

    def test_dry_run_exits_nonzero_on_bad_input(self):
        (self.dist / publish.NOTES).unlink()
        with patch.object(publish.subprocess, "run") as run, contextlib.redirect_stderr(io.StringIO()) as err:
            self.assertEqual(1, publish.main(["--dist", str(self.dist), "--dry-run"]))
        run.assert_not_called()
        self.assertIn(publish.NOTES, err.getvalue())

    def test_requires_dirty_false_and_full_commit(self):
        for key, value, message in [
            ("dirty", True, "dirty=false"), ("dirty", 0, "dirty=false"),
            ("dirty", None, "dirty=false"), ("commit", "0123456", "full Git commit"),
            ("tag", "v8.0.5.3", "Release tag"), ("version", "8.0.5-02", "four-part version"),
            ("channel", "other/repo", "update channel"),
        ]:
            with self.subTest(key=key, value=value):
                old = self.manifest[key]
                self.manifest[key] = value
                self.save_manifest()
                with self.assertRaisesRegex(publish.ReleaseError, message):
                    publish.validate_handoff(self.dist)
                self.manifest[key] = old

    def test_exactly_one_asset_per_supported_rid(self):
        for entries, error in [
            (self.assets[:-1], "exactly four"),
            (self.assets[:-1] + [self.assets[0]], "duplicate RID"),
            (self.assets[:-1] + [{**self.assets[-1], "rid": "osx-x64"}], "Unknown"),
        ]:
            with self.subTest(error=error):
                self.manifest["assets"] = entries
                self.save_manifest()
                with self.assertRaisesRegex(publish.ReleaseError, error):
                    publish.validate_handoff(self.dist)

    def test_rejects_path_in_manifest_asset_name(self):
        self.assets[0]["name"] = f"../{self.assets[0]['name']}"
        self.save_manifest()
        with self.assertRaisesRegex(publish.ReleaseError, "metadata does not match"):
            publish.validate_handoff(self.dist)

    def test_rejects_asset_with_wrong_size_or_digest(self):
        path = self.dist / self.assets[0]["name"]
        for value, error in [(path.read_bytes() + b"X", "Size mismatch"), (b"X" * path.stat().st_size, "SHA-256 mismatch")]:
            with self.subTest(error=error):
                path.write_bytes(value)
                with self.assertRaisesRegex(publish.ReleaseError, error):
                    publish.validate_handoff(self.dist)

    def test_rejects_non_zip_even_when_hash_matches(self):
        entry = self.assets[0]
        payload = b"not a ZIP"
        (self.dist / entry["name"]).write_bytes(payload)
        entry.update(size=len(payload), sha256=hashlib.sha256(payload).hexdigest())
        self.save_manifest()
        self.save_sums()
        with self.assertRaisesRegex(publish.ReleaseError, "Not a ZIP archive"):
            publish.validate_handoff(self.dist)

    def test_rejects_duplicate_checksum_rows_and_hash_disagreement(self):
        path = self.dist / publish.CHECKSUMS
        original = path.read_text(encoding="utf-8")
        for value, error in [
            (original + original.splitlines()[0] + "\n", "duplicate entry"),
            ("0" * 64 + original[64:], "does not match"),
            ("\n".join(original.splitlines()[:-1]) + "\n", "does not match"),
        ]:
            with self.subTest(error=error):
                path.write_text(value, encoding="utf-8")
                with self.assertRaisesRegex(publish.ReleaseError, error):
                    publish.validate_handoff(self.dist)

    def test_publish_verifies_commit_then_creates_draft_then_promotes(self):
        with self.fake_gh() as run:
            publish.publish(self.dist)
        api, create, promote = [call.args[0] for call in run.call_args_list]
        self.assertEqual(["gh", "api", f"repos/{publish.REPO}/commits/{self.tag}", "--jq", ".sha"], api)
        self.assertEqual(["gh", "release", "create", self.tag], create[:4])
        self.assertEqual([entry["name"] for entry in self.assets] + [publish.CHECKSUMS, publish.MANIFEST], create[4:10])
        self.assertIn("--verify-tag", create)
        self.assertIn("--draft", create)
        self.assertNotIn("--latest", create)
        self.assertEqual(["gh", "release", "edit", self.tag, "--repo", publish.REPO, "--draft=false", "--latest"], promote)

    def test_publish_stops_on_remote_commit_mismatch(self):
        with self.fake_gh(sha="f" * 40) as run:
            with self.assertRaisesRegex(publish.ReleaseError, "Remote .* resolves to"):
                publish.publish(self.dist)
        self.assertEqual(1, run.call_count)

    def test_publish_never_promotes_failed_draft_upload(self):
        with self.fake_gh(failed_action=["release", "create"]) as run:
            with self.assertRaisesRegex(publish.ReleaseError, "draft may remain"):
                publish.publish(self.dist)
        self.assertEqual(2, run.call_count)


if __name__ == "__main__":
    unittest.main()
