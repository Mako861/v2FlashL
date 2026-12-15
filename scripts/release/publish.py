#!/usr/bin/env python3
"""Validate and publish a complete v2Flux release handoff using GitHub CLI or GitHub REST API."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
import zipfile
import urllib.error
import urllib.parse
import urllib.request


REPO = "Mako861/v2Flux"
MANIFEST = "release-manifest.json"
CHECKSUMS = "SHA256SUMS.txt"
NOTES = "RELEASE_NOTES.md"
# Filename and extraction directory are part of the GUI updater's contract.
TARGETS = {
    "win-x64": ("v2FlashL-windows-64-desktop.zip", "windows", "x64", "v2FlashL-windows-64"),
    "win-arm64": ("v2FlashL-windows-arm64-desktop.zip", "windows", "arm64", "v2FlashL-windows-arm64"),
    "linux-x64": ("v2FlashL-linux-64.zip", "linux", "x64", "v2FlashL-linux-64"),
    "linux-arm64": ("v2FlashL-linux-arm64.zip", "linux", "arm64", "v2FlashL-linux-arm64"),
}
VERSION_RE = re.compile(r"[0-9]+(?:\.[0-9]+){3}")
SHA256_RE = re.compile(r"[0-9a-f]{64}")
COMMIT_RE = re.compile(r"[0-9a-f]{40}")


class ReleaseError(Exception):
    pass


def require_file(dist, name):
    path = dist / name
    if path.is_symlink() or not path.is_file() or path.stat().st_size == 0:
        raise ReleaseError(f"Expected a non-empty regular handoff file: {name}")
    return path


def unique_fields(pairs):
    fields = {}
    for key, value in pairs:
        if key in fields:
            raise ReleaseError(f"Duplicate JSON field in {MANIFEST}: {key}")
        fields[key] = value
    return fields


def validate_checksums(path, expected):
    observed = {}
    for line in path.read_text(encoding="utf-8").splitlines():
        match = re.fullmatch(r"([0-9a-f]{64})  ([^/\\]+)", line)
        if not match:
            raise ReleaseError(f"Malformed entry in {CHECKSUMS}")
        digest, name = match.groups()
        if name in observed or name not in expected:
            raise ReleaseError(f"Unexpected or duplicate entry in {CHECKSUMS}: {name}")
        observed[name] = digest
    if observed != expected:
        raise ReleaseError(f"{CHECKSUMS} does not match {MANIFEST}")


def validate_handoff(dist):
    manifest_path = require_file(dist, MANIFEST)
    sums_path = require_file(dist, CHECKSUMS)
    require_file(dist, NOTES)
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"), object_pairs_hook=unique_fields)
    if not isinstance(manifest, dict) or manifest.get("product") != "v2Flux" or manifest.get("channel") != REPO:
        raise ReleaseError(f"Unexpected product or update channel in {MANIFEST}")
    version = manifest.get("version")
    if not isinstance(version, str) or not VERSION_RE.fullmatch(version):
        raise ReleaseError(f"Expected a four-part version in {MANIFEST}")
    if manifest.get("tag") != f"v{version}":
        raise ReleaseError(f"Release tag must equal v{version}")
    if manifest.get("dirty") is not False:
        raise ReleaseError(f"{MANIFEST} must explicitly report dirty=false")
    commit = manifest.get("commit")
    if not isinstance(commit, str) or not COMMIT_RE.fullmatch(commit):
        raise ReleaseError(f"Expected a full Git commit SHA in {MANIFEST}")

    assets = manifest.get("assets")
    if not isinstance(assets, list) or len(assets) != len(TARGETS):
        raise ReleaseError(f"{MANIFEST} must contain exactly four ZIPs (one per supported RID)")
    hashes = {}
    entries = {}
    for item in assets:
        if not isinstance(item, dict):
            raise ReleaseError(f"Invalid asset entry in {MANIFEST}")
        rid = item.get("rid")
        if not isinstance(rid, str) or rid not in TARGETS or rid in entries:
            raise ReleaseError(f"Unknown or duplicate RID in {MANIFEST}: {rid!r}")
        name, os_name, arch, root = TARGETS[rid]
        if (item.get("name"), item.get("os"), item.get("arch"), item.get("assetRoot")) != (name, os_name, arch, root):
            raise ReleaseError(f"Asset metadata does not match {rid}: expected {name}")
        size = item.get("size")
        digest = item.get("sha256")
        if type(size) is not int or size <= 0 or not isinstance(digest, str) or not SHA256_RE.fullmatch(digest):
            raise ReleaseError(f"Invalid size or SHA-256 in {MANIFEST}: {name}")
        entries[rid] = size
        hashes[name] = digest

    validate_checksums(sums_path, hashes)
    names = []
    for rid, (name, *_rest) in TARGETS.items():
        path = require_file(dist, name)
        if path.stat().st_size != entries[rid]:
            raise ReleaseError(f"Size mismatch: {name}")
        digest = hashlib.sha256()
        with path.open("rb") as asset:
            for block in iter(lambda: asset.read(1024 * 1024), b""):
                digest.update(block)
        if digest.hexdigest() != hashes[name]:
            raise ReleaseError(f"SHA-256 mismatch: {name}")
        if not zipfile.is_zipfile(path):
            raise ReleaseError(f"Not a ZIP archive: {name}")
        names.append(name)
    return version, commit, names


def run_gh(args, dist, capture=False, executable="gh"):
    try:
        return subprocess.run(
            [executable, *args], cwd=dist, check=True, text=True,
            encoding="utf-8", errors="replace", capture_output=capture,
            env={**os.environ, "GH_PROMPT_DISABLED": "1"},
        ).stdout
    except FileNotFoundError as exc:
        raise ReleaseError("GitHub CLI (gh) is required for remote release operations; install gh and authenticate first") from exc
    except subprocess.CalledProcessError as exc:
        message = f"gh {args[0]} {args[1]} failed (exit {exc.returncode})"
        if exc.stderr and exc.stderr.strip():
            detail = exc.stderr.strip()
            for token in (os.environ.get("GH_TOKEN"), os.environ.get("GITHUB_TOKEN")):
                if token:
                    detail = detail.replace(token, "[redacted]")
            message += f": {detail}"
        if args[:2] in (["release", "create"], ["release", "edit"]):
            message += "; inspect the release state (a draft may remain) before retrying"
        raise ReleaseError(message) from exc


def release_problems(dist, release, names):
    # ZIP sizes come from the already validated manifest; metadata files are compared
    # against their local sizes because they are not entries in that manifest.
    manifest = json.loads((dist / MANIFEST).read_text(encoding="utf-8"))
    expected = {item["name"]: item["size"] for item in manifest["assets"]}
    expected.update({name: (dist / name).stat().st_size for name in (CHECKSUMS, MANIFEST)})
    hashes = {item["name"]: item["sha256"] for item in manifest["assets"]}
    for name in (CHECKSUMS, MANIFEST):
        hashes[name] = hashlib.sha256((dist / name).read_bytes()).hexdigest()
    remote = {}
    digest_checked = 0
    for item in release["assets"]:
        if not isinstance(item, dict) or not isinstance(item.get("name"), str):
            raise ReleaseError("Invalid asset in GitHub release response")
        remote.setdefault(item["name"], []).append(item)
    problems = []
    for name in (*names, CHECKSUMS, MANIFEST):
        matches = remote.get(name, [])
        if not matches:
            problems.append((name, f"missing asset: {name}"))
        elif len(matches) != 1:
            problems.append((name, f"duplicate asset: {name}"))
        elif type(matches[0].get("size")) is not int or matches[0]["size"] != expected[name]:
            problems.append((name, f"size mismatch: {name} (remote {matches[0].get('size')!r}, expected {expected[name]})"))
        elif matches[0].get("state", "uploaded") != "uploaded":
            problems.append((name, f"asset not uploaded: {name} (state {matches[0]['state']!r})"))
        else:
            digest = matches[0].get("digest")
            if isinstance(digest, str):
                digest_checked += 1
                actual = digest[7:] if digest.lower().startswith("sha256:") else None
                if actual is None or not SHA256_RE.fullmatch(actual) or actual != hashes[name]:
                    problems.append((name, f"SHA-256 mismatch: {name} (remote {digest!r}, expected sha256:{hashes[name]})"))
    if digest_checked == 0:
        print("Warning: GitHub did not report asset digests; only names, sizes and states were verified.", file=sys.stderr)
    return problems


def validate_release(release):
    if (not isinstance(release, dict) or type(release.get("id")) is not int
            or type(release.get("draft")) is not bool or not isinstance(release.get("assets"), list)):
        raise ReleaseError("Invalid GitHub release response: expected id, draft and assets")
    return release


def select_release(releases, tag, missing_ok):
    matches = [r for r in releases if isinstance(r, dict) and r.get("tag_name") == tag]
    if len(matches) > 1:
        raise ReleaseError(f"Multiple releases for {tag}: ids " + ", ".join(str(r.get("id")) for r in matches))
    if not matches:
        if missing_ok:
            return None
        raise ReleaseError(f"Release {tag} not found on GitHub")
    return validate_release(matches[0])


def retry_upload(name, action):
    transient = re.compile(r"(?i)\b(?:429|500|502|503|504)\b|timed?\s*out|timeout|connection (?:reset|refused|closed)|unexpected eof|temporary|rate limit|network")
    for attempt in range(1, 4):
        try:
            action()
            return
        except ReleaseError as exc:
            if attempt == 3 or not transient.search(str(exc)):
                raise ReleaseError(f"Upload failed for {name} after {attempt} attempt(s); release state must be inspected: {exc}") from exc
            print(f"Temporary upload error for {name}; retry {attempt + 1}/3")
            time.sleep(attempt)


def upload_endpoint(release, name):
    url = release.get("upload_url", "").split("{", 1)[0]
    parsed = urllib.parse.urlsplit(url)
    expected = f"/repos/{REPO}/releases/{release['id']}/assets"
    if parsed.scheme != "https" or parsed.netloc != "uploads.github.com" or parsed.path != expected or parsed.query or parsed.fragment:
        raise ReleaseError("Invalid GitHub release upload URL")
    return url + "?" + urllib.parse.urlencode({"name": name})


class GhBackend:
    def __init__(self, dist, executable):
        self.dist = dist
        self.executable = executable

    def api(self, args):
        output = run_gh(["api", *args], self.dist, capture=True, executable=self.executable)
        try:
            return json.loads(output) if output else {}
        except (TypeError, ValueError) as exc:
            raise ReleaseError("Invalid JSON in GitHub API response") from exc

    def commit(self, tag):
        return run_gh(["api", f"repos/{REPO}/commits/{tag}", "--jq", ".sha"], self.dist, capture=True, executable=self.executable).strip()

    def find(self, tag, missing_ok=False):
        pages = self.api(["--paginate", "--slurp", f"repos/{REPO}/releases?per_page=100"])
        if not isinstance(pages, list) or not all(isinstance(page, list) for page in pages):
            raise ReleaseError("Invalid GitHub release list response")
        return select_release([release for page in pages for release in page], tag, missing_ok)

    def create(self, tag, version):
        return validate_release(self.api(["--method", "POST", f"repos/{REPO}/releases", "-F", f"tag_name={tag}", "-F", f"name=v2Flux {version}", "-F", "draft=true", "-F", "prerelease=false", "-F", f"body=@{NOTES}"]))

    def refetch(self, release):
        return validate_release(self.api([f"repos/{REPO}/releases/{release['id']}"]))

    def upload(self, release, name):
        for asset in release["assets"]:
            if asset.get("name") == name:
                if type(asset.get("id")) is not int:
                    raise ReleaseError(f"Cannot replace {name}: missing GitHub asset id")
                self.api(["--method", "DELETE", f"repos/{REPO}/releases/assets/{asset['id']}"])
        url = upload_endpoint(release, name)
        retry_upload(name, lambda: self.api(["--method", "POST", "-H", "Content-Type: application/octet-stream", "--input", name, url]))

    def promote(self, release):
        self.api(["--method", "PATCH", f"repos/{REPO}/releases/{release['id']}", "-F", "draft=false", "-f", "make_latest=true"])

    def published(self, tag):
        try:
            return validate_release(self.api([f"repos/{REPO}/releases/tags/{tag}"]))
        except ReleaseError as exc:
            if isinstance(exc.__cause__, subprocess.CalledProcessError) and re.search(r"\b404\b", str(exc)):
                raise ReleaseError(f"Published release for tag {tag} not found yet") from exc
            raise


class RestBackend:
    API = "https://api.github.com"

    def __init__(self, dist, token):
        self.dist = dist
        self.token = token

    def redact(self, text):
        for token in (self.token, os.environ.get("GH_TOKEN"), os.environ.get("GITHUB_TOKEN")):
            if token:
                text = text.replace(token, "[redacted]")
        return text

    def request(self, method, url, payload=None, file_path=None, missing_ok=False):
        headers = {"Authorization": f"Bearer {self.token}", "Accept": "application/vnd.github+json",
                   "X-GitHub-Api-Version": "2022-11-28", "User-Agent": "v2flashl-release"}
        data = None
        if payload is not None:
            data = json.dumps(payload).encode("utf-8")
            headers["Content-Type"] = "application/json"
        if file_path is not None:
            headers.update({"Content-Type": "application/octet-stream", "Content-Length": str(file_path.stat().st_size)})
        try:
            if file_path is not None:
                # urllib/http.client reads file-like request bodies in bounded chunks.
                with file_path.open("rb") as stream:
                    request = urllib.request.Request(url, data=stream, headers=headers, method=method)
                    with urllib.request.urlopen(request) as response:
                        raw = response.read()
            else:
                request = urllib.request.Request(url, data=data, headers=headers, method=method)
                with urllib.request.urlopen(request) as response:
                    raw = response.read()
        except urllib.error.HTTPError as exc:
            if exc.code == 404 and missing_ok:
                return None
            detail = exc.read().decode("utf-8", errors="replace")
            detail = self.redact(detail)
            raise ReleaseError(f"GitHub API HTTP {exc.code}: {detail}") from exc
        except (urllib.error.URLError, OSError, ValueError) as exc:
            raise ReleaseError(f"GitHub API request failed: {self.redact(str(exc))}") from exc
        if not raw:
            return {}
        try:
            return json.loads(raw)
        except (ValueError, UnicodeDecodeError) as exc:
            raise ReleaseError("Invalid JSON in GitHub API response") from exc

    def commit(self, tag):
        result = self.request("GET", f"{self.API}/repos/{REPO}/commits/{urllib.parse.quote(tag, safe='')}")
        if not isinstance(result, dict) or not isinstance(result.get("sha"), str):
            raise ReleaseError("Invalid GitHub commit response")
        return result["sha"]

    def find(self, tag, missing_ok=False):
        releases = []
        page = 1
        while True:
            batch = self.request("GET", f"{self.API}/repos/{REPO}/releases?per_page=100&page={page}")
            if not isinstance(batch, list):
                raise ReleaseError("Invalid GitHub release list response")
            releases.extend(batch)
            if len(batch) < 100:
                break
            page += 1
        return select_release(releases, tag, missing_ok)

    def create(self, tag, version):
        return validate_release(self.request("POST", f"{self.API}/repos/{REPO}/releases", payload={
            "tag_name": tag, "name": f"v2Flux {version}",
            "body": (self.dist / NOTES).read_text(encoding="utf-8"), "draft": True, "prerelease": False}))

    def refetch(self, release):
        return validate_release(self.request("GET", f"{self.API}/repos/{REPO}/releases/{release['id']}"))

    def upload(self, release, name):
        for asset in release["assets"]:
            if asset.get("name") == name:
                asset_id = asset.get("id")
                if type(asset_id) is not int:
                    raise ReleaseError(f"Cannot replace {name}: missing GitHub asset id")
                self.request("DELETE", f"{self.API}/repos/{REPO}/releases/assets/{asset_id}")
        url = upload_endpoint(release, name)
        retry_upload(name, lambda: self.request("POST", url, file_path=self.dist / name))

    def promote(self, release):
        self.request("PATCH", f"{self.API}/repos/{REPO}/releases/{release['id']}", payload={"draft": False, "make_latest": "true"})

    def published(self, tag):
        result = self.request("GET", f"{self.API}/repos/{REPO}/releases/tags/{urllib.parse.quote(tag, safe='')}", missing_ok=True)
        if result is None:
            raise ReleaseError(f"Published release for tag {tag} not found yet")
        return validate_release(result)


def find_gh():
    override = os.environ.get("GH_PATH")
    if override and os.path.isfile(override):
        return override
    found = shutil.which("gh")
    if found:
        return found
    if os.name == "nt":
        candidates = (("ProgramFiles", ("GitHub CLI", "gh.exe")),
                      ("ProgramFiles(x86)", ("GitHub CLI", "gh.exe")),
                      ("LOCALAPPDATA", ("GitHub CLI", "gh.exe")),
                      ("LOCALAPPDATA", ("Programs", "GitHub CLI", "gh.exe")),
                      ("ProgramData", ("chocolatey", "bin", "gh.exe")),
                      ("USERPROFILE", ("scoop", "shims", "gh.exe")))
        for variable, parts in candidates:
            base = os.environ.get(variable)
            if base:
                path = os.path.join(base, *parts)
                if os.path.isfile(path):
                    return path
    return None


def choose_backend(dist):
    executable = find_gh()
    if executable:
        try:
            run_gh(["auth", "status"], dist, capture=True, executable=executable)
        except ReleaseError as exc:
            safe_path = executable
            for token in (os.environ.get("GH_TOKEN"), os.environ.get("GITHUB_TOKEN")):
                if token:
                    safe_path = safe_path.replace(token, "[redacted]")
            raise ReleaseError(f"gh found at {safe_path}, but not authenticated; run gh auth login") from exc
        print("Using GitHub CLI (gh) backend.", file=sys.stderr)
        return GhBackend(dist, executable)
    token = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN")
    if token:
        print("Using GitHub REST API backend.", file=sys.stderr)
        return RestBackend(dist, token)
    raise ReleaseError("Remote release operations require GitHub CLI (gh): install and authenticate gh, or set GH_TOKEN with Contents: read/write permissions")


def publish(dist, dry_run=False, expect_tag=None, verify_release=False, repair=False):
    version, commit, names = validate_handoff(dist)
    tag = f"v{version}"
    if expect_tag is not None and tag != expect_tag:
        raise ReleaseError(f"Requested tag {expect_tag!r} does not match artifact tag {tag}")
    if dry_run:
        print(f"DRY RUN: validated {tag} ({commit}) for {REPO}; no GitHub requests made.")
        for name in (*names, CHECKSUMS, MANIFEST):
            print(f"  {name}")
        print("Publishing will verify the remote tag, upload to a draft, verify assets, then mark the release latest.")
        return

    backend = choose_backend(dist)

    if verify_release:
        release = backend.find(tag)
        if release["draft"]:
            raise ReleaseError(f"Release {tag} is still a draft; publish it with --publish or --repair before verification")
        problems = release_problems(dist, release, names)
        if problems:
            raise ReleaseError("Remote release verification failed:\n  " + "\n  ".join(message for _, message in problems))
        print(f"Verified {tag}: all six assets have the expected sizes (draft={release['draft']}).")
        return

    # The commits endpoint resolves annotated and lightweight tags to the underlying commit.
    remote_commit = backend.commit(tag)
    if remote_commit != commit:
        raise ReleaseError(f"Remote {tag} resolves to {remote_commit!r}, but the artifacts were built from {commit}")

    release = backend.find(tag, missing_ok=not repair)
    if repair:
        problems = release_problems(dist, release, names)
        print(f"REPAIR PLAN for {tag} (draft={release['draft']}):")
        for _, message in problems:
            print(f"  {message}")
        if not problems:
            print("  No assets need uploading.")
        upload_names = [name for name, _ in problems]
    else:
        if release is not None and not release["draft"]:
            raise ReleaseError(f"Release {tag} is already published; use --verify-release or --repair")
        if release is None:
            release = backend.create(tag, version)
        upload_names = [name for name, _ in release_problems(dist, release, names)]

    # Use basenames with cwd=dist so '#' in a parent path is not an asset label.
    for name in upload_names:
        print(f"Uploading {name}")
        backend.upload(release, name)
    verified = backend.refetch(release)
    problems = release_problems(dist, verified, names)
    if problems:
        raise ReleaseError("Remote release verification failed; no publication performed:\n  " + "\n  ".join(message for _, message in problems))
    if repair and not release["draft"]:
        if verified["draft"]:
            raise ReleaseError(f"Release {tag} unexpectedly became a draft; latest was not changed")
        print(f"REPAIR RESULT: verified {tag}; published release and latest status unchanged.")
    elif verified["draft"]:
        backend.promote(verified)
        final = backend.refetch(verified)
        final_problems = release_problems(dist, final, names)
        if final["draft"] or final_problems:
            raise ReleaseError("Post-publication verification failed: release is draft or assets are incomplete; inspect release state")
        published = backend.published(tag)
        if published["id"] != final["id"] or published["draft"]:
            raise ReleaseError(f"Published release for tag {tag} does not match release {final['id']}")
        print(f"{'REPAIR RESULT: ' if repair else ''}Verified and published {tag} as latest.")
    else:
        raise ReleaseError(f"Release {tag} unexpectedly became published; latest was not changed")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dist", required=True, type=Path, help="directory containing the full release handoff")
    parser.add_argument("--expect-tag", help="reject the handoff if its tag differs")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--dry-run", action="store_true", help="validate locally instead of publishing (default)")
    mode.add_argument("--publish", action="store_true", help="upload the release to GitHub")
    mode.add_argument("--verify-release", action="store_true", help="verify remote release assets without changes")
    mode.add_argument("--repair", action="store_true", help="repair an existing release and publish it if draft")
    args = parser.parse_args(argv)
    try:
        publish(args.dist, dry_run=not (args.publish or args.verify_release or args.repair),
                expect_tag=args.expect_tag, verify_release=args.verify_release, repair=args.repair)
    except (ReleaseError, OSError, ValueError) as exc:
        print(f"Release error: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
