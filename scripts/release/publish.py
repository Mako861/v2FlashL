#!/usr/bin/env python3
"""Validate and publish a complete v2FlashL release handoff using GitHub CLI."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
import zipfile


REPO = "Mako861/v2FlashL"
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
    if not isinstance(manifest, dict) or manifest.get("product") != "v2FlashL" or manifest.get("channel") != REPO:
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


def run_gh(args, dist, capture=False):
    try:
        return subprocess.run(
            ["gh", *args], cwd=dist, check=True, text=True, capture_output=capture,
            env={**os.environ, "GH_PROMPT_DISABLED": "1"},
        ).stdout
    except FileNotFoundError as exc:
        raise ReleaseError("GitHub CLI (gh) is required for remote release operations; install gh and authenticate first") from exc
    except subprocess.CalledProcessError as exc:
        message = f"gh {args[0]} {args[1]} failed (exit {exc.returncode})"
        if exc.stderr and exc.stderr.strip():
            message += f": {exc.stderr.strip()}"
        if args[:2] in (["release", "create"], ["release", "edit"]):
            message += "; inspect the release state (a draft may remain) before retrying"
        raise ReleaseError(message) from exc


def get_release(dist, tag, missing_ok=False):
    try:
        output = run_gh(["api", f"repos/{REPO}/releases/tags/{tag}"], dist, capture=True)
    except ReleaseError as exc:
        cause = exc.__cause__
        if (missing_ok and isinstance(cause, subprocess.CalledProcessError)
                and cause.stderr and re.search(r"\b404\b", cause.stderr)):
            return None
        raise
    try:
        release = json.loads(output)
    except (TypeError, ValueError) as exc:
        raise ReleaseError("Invalid JSON in GitHub release response") from exc
    if (not isinstance(release, dict) or type(release.get("draft")) is not bool
            or not isinstance(release.get("assets"), list)):
        raise ReleaseError("Invalid GitHub release response: expected draft and assets")
    return release


def release_problems(dist, release, names):
    # ZIP sizes come from the already validated manifest; metadata files are compared
    # against their local sizes because they are not entries in that manifest.
    manifest = json.loads((dist / MANIFEST).read_text(encoding="utf-8"))
    expected = {item["name"]: item["size"] for item in manifest["assets"]}
    expected.update({name: (dist / name).stat().st_size for name in (CHECKSUMS, MANIFEST)})
    remote = {}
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
    return problems


def upload_asset(dist, tag, name):
    # Only retry errors that indicate a transient network/server/rate-limit failure.
    transient = re.compile(r"(?i)\b(?:429|500|502|503|504)\b|timed?\s*out|timeout|connection (?:reset|refused|closed)|unexpected eof|temporary|rate limit|network")
    for attempt in range(1, 4):
        try:
            run_gh(["release", "upload", tag, name, "--repo", REPO, "--clobber"], dist, capture=True)
            return
        except ReleaseError as exc:
            cause = exc.__cause__
            detail = str(exc) + " " + (getattr(cause, "stderr", "") or "")
            if attempt == 3 or not transient.search(detail):
                raise ReleaseError(f"Upload failed for {name} after {attempt} attempt(s); release state must be inspected: {exc}") from exc
            print(f"Temporary upload error for {name}; retry {attempt + 1}/3")
            time.sleep(attempt)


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

    if verify_release:
        release = get_release(dist, tag)
        problems = release_problems(dist, release, names)
        if problems:
            raise ReleaseError("Remote release verification failed:\n  " + "\n  ".join(message for _, message in problems))
        print(f"Verified {tag}: all six assets have the expected sizes (draft={release['draft']}).")
        return

    # The commits endpoint resolves annotated and lightweight tags to the underlying commit.
    remote_commit = run_gh(["api", f"repos/{REPO}/commits/{tag}", "--jq", ".sha"], dist, capture=True).strip()
    if remote_commit != commit:
        raise ReleaseError(f"Remote {tag} resolves to {remote_commit!r}, but the artifacts were built from {commit}")

    release = get_release(dist, tag, missing_ok=not repair)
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
            run_gh([
                "release", "create", tag, "--repo", REPO, "--verify-tag", "--draft",
                "--title", f"v2FlashL {version}", "--notes-file", NOTES,
            ], dist)
        upload_names = [*names, CHECKSUMS, MANIFEST]

    # Use basenames with cwd=dist so '#' in a parent path is not an asset label.
    for name in upload_names:
        print(f"Uploading {name}")
        upload_asset(dist, tag, name)
    verified = get_release(dist, tag)
    problems = release_problems(dist, verified, names)
    if problems:
        raise ReleaseError("Remote release verification failed; no publication performed:\n  " + "\n  ".join(message for _, message in problems))
    if repair and not release["draft"]:
        if verified["draft"]:
            raise ReleaseError(f"Release {tag} unexpectedly became a draft; latest was not changed")
        print(f"REPAIR RESULT: verified {tag}; published release and latest status unchanged.")
    elif verified["draft"]:
        run_gh(["release", "edit", tag, "--repo", REPO, "--draft=false", "--latest"], dist)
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
