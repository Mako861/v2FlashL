import contextlib
import hashlib
import io
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
import urllib.error
import urllib.parse
from unittest.mock import patch
import zipfile

import publish


class PublisherTests(unittest.TestCase):
    def setUp(self):
        guard = patch.object(publish.urllib.request, "urlopen", side_effect=AssertionError("Unexpected network request"))
        guard.start()
        self.addCleanup(guard.stop)
        self.backend_patch = patch.object(publish, "choose_backend", side_effect=lambda dist: publish.GhBackend(dist, "gh"))
        self.backend_patch.start()
        self.addCleanup(self.backend_patch.stop)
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
            "product": "v2Flux", "version": self.tag[1:], "displayVersion": "8.0.5-02", "tag": self.tag,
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

    def test_gh_output_is_read_as_utf8_independent_of_locale(self):
        completed = subprocess.CompletedProcess(["gh"], 0, stdout='{"body":"Правила v2Flux"}', stderr="")
        with patch.object(publish.subprocess, "run", return_value=completed) as run:
            output = publish.run_gh(["api", "repos/example/releases"], self.dist, capture=True)
        self.assertIn("Правила v2Flux", output)
        self.assertEqual("utf-8", run.call_args.kwargs.get("encoding"))
        self.assertEqual("replace", run.call_args.kwargs.get("errors"))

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

    def release_fake(self, exists=False, draft=True, initial=None, drop=(), sizes=None, digests=None):
        state = {"exists": exists, "draft": draft, "assets": dict(initial or {})}
        digests = digests or {}
        sizes = sizes or {}

        def release():
            return {"id": 7, "tag_name": self.tag, "draft": state["draft"],
                    "upload_url": f"https://uploads.github.com/repos/{publish.REPO}/releases/7/assets{{?name,label}}",
                    "assets": [{"id": i, "name": name, "size": size, "state": "uploaded",
                                **({"digest": digests[name]} if name in digests else {})}
                               for i, (name, size) in enumerate(state["assets"].items(), 1)]}

        def invoke(cmd, **kwargs):
            self.assertEqual(self.dist, kwargs["cwd"])
            self.assertTrue(kwargs["check"])
            if cmd[1:3] == ["api", f"repos/{publish.REPO}/commits/{self.tag}"]:
                output = self.commit + "\n"
            elif "--slurp" in cmd:
                output = json.dumps([[release()] if state["exists"] else []])
            elif cmd[1:4] == ["api", "--method", "POST"] and cmd[4].endswith("/releases"):
                state["exists"], state["draft"] = True, True
                output = json.dumps(release())
            elif "--input" in cmd:
                name = cmd[cmd.index("--input") + 1]
                self.assertEqual(Path(name).name, name)
                if name not in drop:
                    state["assets"][name] = sizes.get(name, (self.dist / name).stat().st_size)
                output = "{}"
            elif cmd[1:4] == ["api", "--method", "DELETE"]:
                asset_id = int(cmd[4].rsplit("/", 1)[-1])
                del state["assets"][list(state["assets"])[asset_id - 1]]
                output = ""
            elif cmd[1:4] == ["api", "--method", "PATCH"]:
                state["draft"] = False
                output = "{}"
            elif cmd[1:3] in (["api", f"repos/{publish.REPO}/releases/7"], ["api", f"repos/{publish.REPO}/releases/tags/{self.tag}"]):
                if "/tags/" in cmd[2] and state["draft"]:
                    raise subprocess.CalledProcessError(1, cmd, stderr="HTTP 404")
                output = json.dumps(release())
            else:
                self.fail(f"Unexpected command: {cmd}")
            return subprocess.CompletedProcess(cmd, 0, stdout=output)
        return state, patch.object(publish.subprocess, "run", side_effect=invoke)

    def test_publish_verifies_commit_then_creates_draft_then_promotes(self):
        state, fake = self.release_fake()
        with fake as run:
            publish.publish(self.dist)
        commands = [call.args[0] for call in run.call_args_list]
        self.assertEqual(["gh", "api", f"repos/{publish.REPO}/commits/{self.tag}", "--jq", ".sha"], commands[0])
        self.assertEqual(["gh", "api", "--method", "POST"], commands[2][:4])
        self.assertIn("draft=true", commands[2])
        self.assertEqual([entry["name"] for entry in self.assets] + [publish.CHECKSUMS, publish.MANIFEST],
                         [cmd[cmd.index("--input") + 1] for cmd in commands if "--input" in cmd])
        self.assertTrue(any(cmd[1:4] == ["api", "--method", "PATCH"] for cmd in commands))
        self.assertEqual(["gh", "api", f"repos/{publish.REPO}/releases/tags/{self.tag}"], commands[-1])
        self.assertFalse(state["draft"])

    def test_missing_remote_assets_block_publication(self):
        missing = [self.assets[0]["name"], self.assets[2]["name"]]
        state, fake = self.release_fake(drop=missing)
        with fake as run, self.assertRaises(publish.ReleaseError) as error:
            publish.publish(self.dist)
        for name in missing:
            self.assertIn(name, str(error.exception))
        self.assertTrue(state["draft"])
        self.assertFalse(any(c.args[0][1:4] == ["api", "--method", "PATCH"] for c in run.call_args_list))

    def test_remote_wrong_size_blocks_publication(self):
        name = self.assets[0]["name"]
        state, fake = self.release_fake(sizes={name: 1})
        with fake as run, self.assertRaisesRegex(publish.ReleaseError, "size mismatch.*" + name):
            publish.publish(self.dist)
        self.assertTrue(state["draft"])
        self.assertFalse(any(c.args[0][1:4] == ["api", "--method", "PATCH"] for c in run.call_args_list))

    def test_repair_draft_uploads_only_bad_assets_then_promotes(self):
        names = [entry["name"] for entry in self.assets] + [publish.CHECKSUMS, publish.MANIFEST]
        missing, wrong = names[:2]
        initial = {name: (self.dist / name).stat().st_size for name in names[1:]}
        initial[wrong] = 1
        state, fake = self.release_fake(exists=True, initial=initial)
        with fake as run, contextlib.redirect_stdout(io.StringIO()) as out:
            self.assertEqual(0, publish.main(["--dist", str(self.dist), "--repair"]))
        self.assertEqual([missing, wrong], [c.args[0][c.args[0].index("--input") + 1] for c in run.call_args_list if "--input" in c.args[0]])
        self.assertIn("REPAIR PLAN", out.getvalue())
        self.assertFalse(state["draft"])

    def test_repair_published_does_not_change_latest(self):
        state, fake = self.release_fake(exists=True, draft=False)
        with fake as run:
            publish.publish(self.dist, repair=True)
        self.assertFalse(state["draft"])
        self.assertFalse(any(c.args[0][1:4] == ["api", "--method", "PATCH"] for c in run.call_args_list))

    def test_verify_release_is_read_only_and_reports_missing(self):
        state, fake = self.release_fake(exists=True, draft=False)
        with fake as run, contextlib.redirect_stderr(io.StringIO()) as err:
            self.assertEqual(1, publish.main(["--dist", str(self.dist), "--verify-release"]))
        self.assertIn(self.assets[0]["name"], err.getvalue())
        self.assertEqual(1, run.call_count)
        self.assertIn("--slurp", run.call_args.args[0])
        self.assertEqual({}, state["assets"])

    def test_transient_upload_is_retried_but_bounded(self):
        cmd_error = subprocess.CalledProcessError(1, ["gh"], stderr="HTTP 503 Service Unavailable")
        with patch.object(publish.subprocess, "run", side_effect=cmd_error) as run, patch.object(publish.time, "sleep"):
            with self.assertRaisesRegex(publish.ReleaseError, "after 3 attempt"):
                publish.retry_upload(self.assets[0]["name"], lambda: publish.run_gh(["api", "upload"], self.dist, capture=True))
        self.assertEqual(3, run.call_count)

    def test_verify_complete_release_is_read_only(self):
        names = [entry["name"] for entry in self.assets] + [publish.CHECKSUMS, publish.MANIFEST]
        initial = {name: (self.dist / name).stat().st_size for name in names}
        state, fake = self.release_fake(exists=True, draft=False, initial=initial)
        with fake as run, contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(0, publish.main(["--dist", str(self.dist), "--verify-release"]))
        self.assertEqual(1, run.call_count)
        self.assertFalse(state["draft"])

    def test_verify_rejects_draft_release(self):
        names = [entry["name"] for entry in self.assets] + [publish.CHECKSUMS, publish.MANIFEST]
        initial = {name: (self.dist / name).stat().st_size for name in names}
        state, fake = self.release_fake(exists=True, draft=True, initial=initial)
        with fake as run, contextlib.redirect_stderr(io.StringIO()) as err:
            self.assertEqual(1, publish.main(["--dist", str(self.dist), "--verify-release"]))
        self.assertIn("draft", err.getvalue())
        self.assertTrue(state["draft"])

    def test_verify_rejects_remote_digest_mismatch(self):
        names = [entry["name"] for entry in self.assets] + [publish.CHECKSUMS, publish.MANIFEST]
        initial = {name: (self.dist / name).stat().st_size for name in names}
        badges = {self.assets[0]["name"]: "sha256:" + "0" * 64}
        digests = {name: "sha256:" + (self.assets[0]["sha256"] if name == self.assets[0]["name"] else "0" * 64) for name in names}
        digests.update(badges)
        state, fake = self.release_fake(exists=True, draft=False, initial=initial, digests=digests)
        with fake, contextlib.redirect_stderr(io.StringIO()) as err:
            self.assertEqual(1, publish.main(["--dist", str(self.dist), "--verify-release"]))
        self.assertIn("SHA-256 mismatch", err.getvalue())

    def test_verify_accepts_missing_digests_with_warning(self):
        names = [entry["name"] for entry in self.assets] + [publish.CHECKSUMS, publish.MANIFEST]
        initial = {name: (self.dist / name).stat().st_size for name in names}
        state, fake = self.release_fake(exists=True, draft=False, initial=initial)
        with fake, contextlib.redirect_stderr(io.StringIO()) as err:
            self.assertEqual(0, publish.main(["--dist", str(self.dist), "--verify-release"]))
        self.assertIn("did not report asset digests", err.getvalue())

    def test_publish_stops_on_remote_commit_mismatch(self):
        with self.fake_gh(sha="f" * 40) as run:
            with self.assertRaisesRegex(publish.ReleaseError, "Remote .* resolves to"):
                publish.publish(self.dist)
        self.assertEqual(1, run.call_count)

    def test_publish_never_promotes_failed_draft_upload(self):
        state, fake = self.release_fake()
        original = fake.kwargs["side_effect"]
        def fail_upload(cmd, **kwargs):
            if "--input" in cmd:
                raise subprocess.CalledProcessError(1, cmd, stderr="permission denied")
            return original(cmd, **kwargs)
        with patch.object(publish.subprocess, "run", side_effect=fail_upload) as run:
            with self.assertRaisesRegex(publish.ReleaseError, "Upload failed"):
                publish.publish(self.dist)
        self.assertFalse(any(c.args[0][1:4] == ["api", "--method", "PATCH"] for c in run.call_args_list))

    def test_existing_complete_draft_reused_without_upload(self):
        names = [entry["name"] for entry in self.assets] + [publish.CHECKSUMS, publish.MANIFEST]
        state, fake = self.release_fake(exists=True, initial={name: (self.dist / name).stat().st_size for name in names})
        with fake as run:
            publish.publish(self.dist)
        commands = [c.args[0] for c in run.call_args_list]
        self.assertFalse(any("--input" in cmd for cmd in commands))
        self.assertFalse(any(cmd[1:4] == ["api", "--method", "POST"] for cmd in commands))
        self.assertFalse(state["draft"])


class RestTests(unittest.TestCase):
    save_manifest = PublisherTests.save_manifest
    save_sums = PublisherTests.save_sums

    def setUp(self):
        PublisherTests.setUp(self)
        self.backend_patch.stop()
        self.find_patch = patch.object(publish, "find_gh", return_value=None)
        self.find_patch.start()
        self.addCleanup(self.find_patch.stop)
        self.env_patch = patch.dict(publish.os.environ, {"GH_TOKEN": "test-secret-token", "GITHUB_TOKEN": ""})
        self.env_patch.start()
        self.addCleanup(self.env_patch.stop)

    def rest_fake(self, drop=(), retry=False, error_token=False, missing_published=False):
        state = {"exists": False, "draft": True, "assets": {}, "calls": [], "failed": False}
        class Response(io.BytesIO):
            pass
        def invoke(request):
            method, url = request.get_method(), request.full_url
            state["calls"].append((method, url))
            self.assertEqual("Bearer test-secret-token", request.get_header("Authorization"))
            def error(code, message):
                raise urllib.error.HTTPError(url, code, "error", {}, io.BytesIO(message.encode()))
            if error_token:
                error(403, "failure test-secret-token")
            if url.endswith("/commits/" + self.tag):
                result = {"sha": self.commit}
            elif method == "GET" and ("/releases?" in url or url.endswith("/releases/7") or "/releases/tags/" in url):
                if "/releases/tags/" in url and (state["draft"] or missing_published):
                    error(404, "not found")
                release = {"id": 7, "tag_name": self.tag, "draft": state["draft"],
                           "upload_url": f"https://uploads.github.com/repos/{publish.REPO}/releases/7/assets{{?name,label}}",
                           "assets": [{"name": name, "size": size, "id": i, "state": "uploaded"}
                                      for i, (name, size) in enumerate(state["assets"].items(), 1)]}
                result = ([release] if state["exists"] else []) if "/releases?" in url else release
            elif method == "POST" and url.endswith("/releases"):
                data = json.loads(request.data)
                self.assertEqual(self.tag, data["tag_name"])
                self.assertTrue(data["draft"])
                state["exists"] = True
                result = {"id": 7, "tag_name": self.tag, "draft": True, "assets": [],
                          "upload_url": f"https://uploads.github.com/repos/{publish.REPO}/releases/7/assets{{?name,label}}"}
            elif method == "POST" and url.startswith("https://uploads.github.com/"):
                self.assertFalse(isinstance(request.data, bytes))
                name = urllib.parse.parse_qs(urllib.parse.urlsplit(url).query)["name"][0]
                if retry and not state["failed"]:
                    state["failed"] = True
                    error(503, "temporary")
                size = sum(len(chunk) for chunk in iter(lambda: request.data.read(8192), b""))
                if name not in drop:
                    state["assets"][name] = size
                result = {"name": name}
            elif method == "PATCH":
                self.assertEqual({"draft": False, "make_latest": "true"}, json.loads(request.data))
                self.assertEqual(6, len(state["assets"]))
                state["draft"] = False
                result = {}
            else:
                self.fail(f"Unexpected request: {method} {url}")
            return Response(json.dumps(result).encode())
        return state, patch.object(publish.urllib.request, "urlopen", side_effect=invoke)

    def test_rest_create_retry_verify_then_patch(self):
        state, fake = self.rest_fake(retry=True)
        out, err = io.StringIO(), io.StringIO()
        with fake, patch.object(publish.time, "sleep"), contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            self.assertEqual(0, publish.main(["--dist", str(self.dist), "--publish"]))
        self.assertIn("REST API", err.getvalue())
        self.assertNotIn("test-secret-token", out.getvalue() + err.getvalue())
        self.assertFalse(state["draft"])
        self.assertEqual(7, sum(method == "POST" and "uploads.github.com" in url for method, url in state["calls"]))
        self.assertEqual(["PATCH", "GET", "GET"], [method for method, _ in state["calls"][-3:]])

    def test_rest_missing_asset_never_patches(self):
        state, fake = self.rest_fake(drop=[self.assets[0]["name"]])
        with fake, contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(1, publish.main(["--dist", str(self.dist), "--publish"]))
        self.assertNotIn("PATCH", [method for method, _ in state["calls"]])

    def test_rest_verify_incomplete_is_read_only(self):
        state, fake = self.rest_fake()
        state["exists"] = True
        with fake, contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(1, publish.main(["--dist", str(self.dist), "--verify-release"]))
        self.assertEqual(["GET"], [method for method, _ in state["calls"]])

    def test_draft_tag_endpoint_404_then_reuse_by_list(self):
        state, fake = self.rest_fake()
        state["exists"] = True
        names = [entry["name"] for entry in self.assets] + [publish.CHECKSUMS, publish.MANIFEST]
        state["assets"] = {name: (self.dist / name).stat().st_size for name in names}
        with fake, contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaisesRegex(publish.ReleaseError, "not found yet"):
                publish.RestBackend(self.dist, "test-secret-token").published(self.tag)
            self.assertEqual(0, publish.main(["--dist", str(self.dist), "--publish"]))
        self.assertFalse(any(method == "POST" for method, _ in state["calls"]))
        self.assertTrue(any("/releases?" in url for _, url in state["calls"]))
        self.assertFalse(state["draft"])

    def test_repair_uses_list_and_release_id(self):
        state, fake = self.rest_fake()
        state["exists"] = True
        with fake, contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(0, publish.main(["--dist", str(self.dist), "--repair"]))
        self.assertTrue(any("/releases?" in url for _, url in state["calls"]))
        self.assertTrue(any(method == "PATCH" and url.endswith("/releases/7") for method, url in state["calls"]))

    def test_duplicate_drafts_are_rejected(self):
        backend = publish.RestBackend(self.dist, "token")
        releases = [{"id": 7, "tag_name": self.tag}, {"id": 8, "tag_name": self.tag}]
        with patch.object(backend, "request", return_value=releases):
            with self.assertRaisesRegex(publish.ReleaseError, "7, 8"):
                backend.find(self.tag)

    def test_published_tag_missing_after_promotion(self):
        state, fake = self.rest_fake(missing_published=True)
        with fake, contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()) as err:
            self.assertEqual(1, publish.main(["--dist", str(self.dist), "--publish"]))
        self.assertIn("not found yet", err.getvalue())
        self.assertFalse(state["draft"])

    def test_pagination_discovers_later_draft(self):
        backend = publish.RestBackend(self.dist, "token")
        target = {"id": 7, "tag_name": self.tag, "draft": True, "assets": []}
        with patch.object(backend, "request", side_effect=[[{"id": n, "tag_name": "other"} for n in range(100)], [target]]) as request:
            self.assertEqual(7, backend.find(self.tag)["id"])
        self.assertEqual(2, request.call_count)

    def test_rest_error_redacts_token(self):
        state, fake = self.rest_fake(error_token=True)
        out, err = io.StringIO(), io.StringIO()
        with fake, contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            self.assertEqual(1, publish.main(["--dist", str(self.dist), "--verify-release"]))
        self.assertNotIn("test-secret-token", out.getvalue() + err.getvalue())
        self.assertIn("[redacted]", err.getvalue())

    def test_missing_backend_clear_error(self):
        with patch.dict(publish.os.environ, {"GH_TOKEN": "", "GITHUB_TOKEN": ""}), contextlib.redirect_stderr(io.StringIO()) as err:
            self.assertEqual(1, publish.main(["--dist", str(self.dist), "--verify-release"]))
        self.assertIn("GH_TOKEN", err.getvalue())
        self.assertNotIn("Traceback", err.getvalue())

    def test_find_gh_override_and_path(self):
        self.find_patch.stop()
        with patch.dict(publish.os.environ, {"GH_PATH": "override"}), patch.object(publish.os.path, "isfile", return_value=True), patch.object(publish.shutil, "which", return_value="path-gh") as which:
            self.assertEqual("override", publish.find_gh())
            which.assert_not_called()
        with patch.dict(publish.os.environ, {"GH_PATH": "invalid"}), patch.object(publish.os.path, "isfile", return_value=False), patch.object(publish.shutil, "which", return_value="path-gh"):
            self.assertEqual("path-gh", publish.find_gh())

    def test_find_gh_windows_typical_paths(self):
        self.find_patch.stop()
        env = {"GH_PATH": "", "ProgramFiles": "PF", "ProgramFiles(x86)": "", "LOCALAPPDATA": "", "ProgramData": "", "USERPROFILE": ""}
        with patch.dict(publish.os.environ, env), patch.object(publish.os, "name", "nt"), patch.object(publish.shutil, "which", return_value=None), patch.object(publish.os.path, "isfile", return_value=True):
            self.assertEqual(publish.os.path.join("PF", "GitHub CLI", "gh.exe"), publish.find_gh())

    def test_gh_auth_failure_has_path(self):
        self.find_patch.stop()
        with patch.object(publish, "find_gh", return_value="some-gh"), patch.object(publish, "run_gh", side_effect=publish.ReleaseError("failure test-secret-token")):
            with self.assertRaises(publish.ReleaseError) as error:
                publish.choose_backend(self.dist)
        self.assertIn("some-gh", str(error.exception))
        self.assertIn("gh auth login", str(error.exception))
        self.assertNotIn("test-secret-token", str(error.exception))


if __name__ == "__main__":
    unittest.main()
