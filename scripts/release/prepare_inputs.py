#!/usr/bin/env python3
"""Fetch only locked release inputs; extract explicitly named members, never whole archives."""

import argparse
import gzip
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import zipfile

LOCK = Path(__file__).with_name("inputs.json")
TARGETS = ("win-x64", "win-arm64", "linux-x64", "linux-arm64")


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def download(url, expected, cache):
    cached = cache / expected
    if cached.is_file() and digest(cached) == expected:
        return cached
    with tempfile.TemporaryDirectory(prefix="download-", dir=cache) as tmp:
        partial = Path(tmp) / "asset"
        subprocess.run([
            "curl", "--fail", "--silent", "--show-error", "--location", "--retry", "3",
            "--connect-timeout", "25", "--max-time", "180", "--proto", "=https",
            "--proto-redir", "=https", "--output", str(partial), url,
        ], check=True)
        actual = digest(partial)
        if actual != expected:
            raise ValueError(f"SHA-256 mismatch for {url}: expected {expected}, got {actual}")
        partial.replace(cached)
    return cached


def copy_asset(source, output, member=None):
    output.parent.mkdir(parents=True, exist_ok=True)
    if member is None:
        shutil.copyfile(source, output)
    elif member == "gzip":
        with gzip.open(source, "rb") as content, output.open("wb") as target:
            shutil.copyfileobj(content, target)
    else:
        with zipfile.ZipFile(source) as archive:
            matches = [item for item in archive.infolist() if item.filename == member and not item.is_dir()]
            if len(matches) != 1:
                raise ValueError(f"expected exactly one member {member!r} in {source.name}")
            with archive.open(matches[0]) as content, output.open("wb") as target:
                shutil.copyfileobj(content, target)
    if output.stat().st_size == 0:
        raise ValueError(f"empty release input: {output.name}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cache", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("targets", nargs="+", choices=TARGETS)
    args = parser.parse_args()
    args.cache.mkdir(parents=True, exist_ok=True)
    lock = json.loads(LOCK.read_text(encoding="utf-8"))
    try:
        for group in ("common", *args.targets):
            for url, expected, destination, *member in lock[group]:
                path = Path(destination)
                if path.is_absolute() or ".." in path.parts:
                    raise ValueError(f"invalid destination in lock: {path}")
                if len(expected) != 64 or any(c not in "0123456789abcdef" for c in expected):
                    raise ValueError(f"invalid SHA-256 in lock: {expected}")
                source = download(url, expected, args.cache)
                copy_asset(source, args.out / group / path, *member)
                if path.parent == Path("bin/xray"):
                    copy_asset(source, args.out / group / "licenses/Xray.txt", "LICENSE")
                print(f"Verified {group}/{destination}", flush=True)
    except (OSError, ValueError, zipfile.BadZipFile, subprocess.CalledProcessError) as error:
        parser.exit(1, f"release inputs: {error}\n")


if __name__ == "__main__":
    main()
