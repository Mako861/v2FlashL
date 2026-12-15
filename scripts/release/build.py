#!/usr/bin/env python3
"""Build the v2Flux Avalonia release from the current checkout (no publishing)."""

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile

from prepare_inputs import LOCK, TARGETS, digest

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
SOURCE = ROOT / "v2rayN"
CHANNEL = "Mako861/v2Flux"
PROTECTED = ("secrets", ".env", "private", "ssh-keys", "credentials.json", "site-and-bedolaga")


def package_names(rid):
    win = rid.startswith("win-")
    arch = rid.split("-")[1]
    os_name = "windows" if win else "linux"
    root = f"v2Flux-{os_name}-{'64' if arch == 'x64' else arch}"
    return root, root + ("-desktop.zip" if win else ".zip"), os_name, arch


def check_arch(stream, os_name, arch, name):
    header = stream.read(64)
    if len(header) == 64 and os_name == "windows" and header[:2] == b"MZ":
        offset = struct.unpack_from("<I", header, 60)[0]
        if 64 <= offset <= 1024 * 1024:
            stream.seek(offset)
            if stream.read(6) == b"PE\0\0" + struct.pack("<H", {"x64": 0x8664, "arm64": 0xAA64}[arch]):
                return
    if len(header) == 64 and os_name == "linux" and header[:6] == b"\x7fELF\x02\x01":
        if struct.unpack_from("<H", header, 18)[0] == {"x64": 62, "arm64": 183}[arch]:
            return
    raise ValueError(f"{name} is not a {os_name}/{arch} executable")


def verify_zip(rid, path):
    root, _, os_name, arch = package_names(rid)
    ext = ".exe" if os_name == "windows" else ""
    executables = {f"{name}{ext}" for name in ("v2rayN", "AmazTool.next", "bin/xray/xray", "bin/mihomo/mihomo")}
    required = executables | {"LICENSE.txt", "licenses/Xray.txt", "licenses/Mihomo.txt", "RELEASE_INPUTS.json",
                              "bin/geoip.dat", "bin/geosite.dat", "bin/geoip.metadb", "bin/Country.mmdb",
                              "bin/geoip-only-cn-private.dat"}
    if ext:
        required.update(("README-WINDOWS.txt", "tools/vpn-check-v4.ps1"))
        if arch == "x64":
            required.add("bin/EnableLoopback.exe")
    else:
        required.add("README-LINUX.txt")
    with zipfile.ZipFile(path) as archive:
        files = {}
        destinations = {}
        for entry in archive.infolist():
            parts = entry.filename.rstrip("/").split("/")
            if (parts[0] != root or any(p in ("", ".", "..") or p.casefold() in PROTECTED for p in parts)
                    or "\\" in entry.filename or ":" in entry.filename or stat.S_ISLNK(entry.external_attr >> 16)):
                raise ValueError(f"invalid ZIP entry: {entry.filename}")
            if len(parts) == 1:
                if not entry.is_dir():
                    raise ValueError("ZIP root is not a directory")
                continue
            relative = "/".join(parts[1:])
            if parts[1].casefold() == "binconfigs":
                raise ValueError(f"user configuration in release ZIP: {relative}")
            key = relative.casefold() if ext else relative
            if key in destinations:
                raise ValueError(f"duplicate ZIP entry: {relative}")
            destinations[key] = entry.is_dir()
            if not entry.is_dir():
                files[relative] = entry
        for key in destinations:
            parent = key.rpartition("/")[0]
            while parent:
                if destinations.get(parent) is False:
                    raise ValueError(f"ZIP entry is nested beneath a file: {key}")
                parent = parent.rpartition("/")[0]
        # 8.0.5.13+ ships the updater under .next so the previous release's
        # running updater can replace the app without moving its own exe
        # across volumes. A top-level AmazTool would reintroduce that failure.
        old_updater = "AmazTool.exe" if ext else "AmazTool"
        if any(key.casefold() == old_updater.casefold() for key in files):
            raise ValueError(f"release ZIP must ship the updater as AmazTool.next, found top-level {old_updater}")
        missing = sorted(name for name in required if name not in files or files[name].file_size == 0)
        if missing:
            raise ValueError(f"missing files in {path.name}: {', '.join(missing)}")
        for name in sorted(executables):
            entry = files[name]
            if not ext and (entry.create_system != 3 or not (entry.external_attr >> 16) & stat.S_IXUSR):
                raise ValueError(f"missing Linux execute bit: {name}")
            with archive.open(entry) as stream:
                check_arch(stream, os_name, arch, name)
        if corrupt := archive.testzip():
            raise ValueError(f"invalid ZIP checksum: {corrupt}")
    print(f"Verified ZIP {path.name}: {len(files)} files ({rid})", flush=True)


def git(*args):
    return subprocess.check_output(["git", "-C", str(ROOT), *args], text=True).strip()


def snapshot():
    exclusions = [f":(exclude,glob,icase)**/{n}{suffix}" for n in PROTECTED for suffix in ("", "/**")]
    return git("rev-parse", "HEAD"), git("status", "--porcelain", "--untracked-files=normal", "--", ".", *exclusions)


def version_info():
    version = ET.parse(SOURCE / "Directory.Build.props").findtext("./PropertyGroup/Version")
    if not version or not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){3}", version):
        raise ValueError("Directory.Build.props must specify a four-part release Version")
    base, revision = version.rsplit(".", 1)
    suffix = f"-{int(revision):02d}"
    constants = (SOURCE / "ServiceLib/V2Flux/V2FluxConstants.cs").read_text(encoding="utf-8-sig")
    if (f'BaseVersion = "{base}";' not in constants or f'DisplayVersion = BaseVersion + "{suffix}";' not in constants
            or f'UpdateRepository = "{CHANNEL}";' not in constants):
        raise ValueError("release metadata does not match V2FluxConstants.cs")
    return version, base, base + suffix


def publish_project(project, rid, output, *, bundle_native=False, trim=False):
    flags = ["-p:IncludeNativeLibrariesForSelfExtract=true"] if bundle_native else []
    if trim:
        flags += ["-p:PublishTrimmed=true", "-p:TrimMode=partial"]
    subprocess.run(["dotnet", "publish", str(SOURCE / project / f"{project}.csproj"), "-c", "Release",
                    "-r", rid, "--self-contained", "true", "-p:PublishSingleFile=true", "-p:PublishTrimmed=false",
                    "-p:PublishReadyToRun=false", "-nodeReuse:false", "-m:1", "-o", str(output), *flags],
                   cwd=ROOT, check=True)


def package(rid, tmp, result, version, base, tag, trim=False):
    root, name, os_name, arch = package_names(rid)
    windows = os_name == "windows"
    out = tmp / root
    helper = tmp / f"helper-{rid}"
    publish_project("v2rayN.Desktop", rid, out, trim=trim)
    publish_project("AmazTool", rid, helper, bundle_native=True)
    # The updater is shipped under a non-running name so the previous
    # release (whose updater is running from AmazTool[.exe]) can replace the
    # app without trying to move its own executable across volumes. The app
    # promotes AmazTool.next to AmazTool on startup/update check.
    updater = "AmazTool.next.exe" if windows else "AmazTool.next"
    published_updater = helper / ("AmazTool.exe" if windows else "AmazTool")
    shutil.copyfile(published_updater, out / updater)
    for group in ("common", rid):
        shutil.copytree(tmp / "inputs" / group, out, dirs_exist_ok=True)
    shutil.copyfile(ROOT / "LICENSE", out / "LICENSE.txt")
    shutil.copyfile(LOCK, out / "RELEASE_INPUTS.json")
    if windows:
        (out / "tools").mkdir(exist_ok=True)
        shutil.copyfile(HERE / "vpn-check-v4.ps1", out / "tools/vpn-check-v4.ps1")
        launch = "v2rayN.exe"
    else:
        launch = "./v2rayN (unzip with Unix permissions preserved)"
        for filename in ("v2rayN", updater, "bin/xray/xray", "bin/mihomo/mihomo"):
            executable = out / filename
            executable.chmod(executable.stat().st_mode | 0o111)
    (out / f"README-{os_name.upper()}.txt").write_text(
        f"v2Flux {version} ({os_name}/{arch}), based on v2RayN {base}\n"
        f"Extract to a separate directory and run {launch}. Do not start the bundled updater manually.\n"
        "User configs and generated diagnostics may contain sensitive data. Do not publish them.\n"
        f"Application source: https://github.com/{CHANNEL}/tree/{tag}\n"
        "Bundled components: exact source projects/releases in RELEASE_INPUTS.json; see LICENSE.txt and licenses/.\n",
        encoding="utf-8")
    path = result / name
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED, compresslevel=3) as archive:
        for folder, dirs, filenames in os.walk(out):
            dirs[:] = sorted(n for n in dirs if n.casefold() not in PROTECTED)
            for filename in sorted(filenames):
                if filename.casefold() in PROTECTED or filename.endswith((".pdb", ".dbg", ".debug", ".sym")):
                    continue
                entry = Path(folder) / filename
                if entry.is_symlink():
                    raise ValueError(f"symlink in publish output: {entry}")
                archive.write(entry, entry.relative_to(out.parent).as_posix())
    verify_zip(rid, path)
    return dict(name=name, rid=rid, os=os_name, arch=arch, assetRoot=root, size=path.stat().st_size, sha256=digest(path))


def release_notes(display, version, base, assets):
    """Single deterministic release body: one header and one list of ZIPs."""
    lines = [
        f"# v2Flux {display} ({version})",
        "",
        f"Based on v2RayN {base}. Unzip the package for your OS and CPU into a separate directory.",
        "",
    ]
    lines.extend(f"- `{asset['name']}`" for asset in assets)
    return "\n".join(lines) + "\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--targets", nargs="+", choices=TARGETS, default=TARGETS)
    parser.add_argument("--dist", type=Path, help="New directory for the assembled release")
    parser.add_argument("--cache", type=Path, default=ROOT / "artifacts/release-cache")
    parser.add_argument("--require-tag", action="store_true", help="Require clean HEAD at v<Version> and all four targets")
    parser.add_argument("--expect-tag", help="Require the specified tag to equal v<Version>")
    parser.add_argument("--trim", action="store_true", help="Experimental: publish with PublishTrimmed=partial (smaller ZIP, lower RSS; needs smoke)")
    parser.add_argument("--verify-zip", nargs=2, metavar=("RID", "ZIP"))
    args = parser.parse_args()
    try:
        if args.verify_zip:
            rid, path = args.verify_zip
            if rid not in TARGETS:
                raise ValueError(f"unsupported target: {rid}")
            verify_zip(rid, Path(path))
            return
        if len(set(args.targets)) != len(args.targets):
            raise ValueError("duplicate target")
        for tool in ("git", "dotnet", "curl"):
            if not shutil.which(tool):
                raise ValueError(f"missing required tool: {tool}")
        version, base, display = version_info()
        tag = f"v{version}"
        if args.expect_tag is not None and tag != args.expect_tag:
            raise ValueError(f"requested tag {args.expect_tag!r} does not match project version ({tag})")
        commit, status = snapshot()
        if args.require_tag and (status or set(args.targets) != set(TARGETS)
                                 or git("rev-parse", "--verify", f"refs/tags/{tag}^{{commit}}") != commit):
            raise ValueError(f"release requires all targets and a clean checkout at {tag}")
        dist = (args.dist or ROOT / "artifacts/release" / tag).absolute()
        if dist.exists() or dist.is_symlink():
            raise ValueError(f"destination already exists; choose a new --dist: {dist}")
        dist.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix=".build-release-", dir=dist.parent) as temp:
            tmp = Path(temp)
            result = tmp / "result"
            result.mkdir()
            subprocess.run([sys.executable, str(HERE / "prepare_inputs.py"), "--cache", str(args.cache),
                            "--out", str(tmp / "inputs"), *args.targets], check=True)
            assets = [package(rid, tmp, result, version, base, tag) for rid in args.targets]
            if snapshot() != (commit, status):
                raise ValueError("checkout changed while building")
            manifest = dict(product="v2Flux", version=version, displayVersion=display, tag=tag, commit=commit,
                            dirty=bool(status), base=f"v2RayN {base}", license="GPL-3.0", channel=CHANNEL,
                            inputs={"lockSha256": digest(LOCK)}, assets=assets,
                            builtAt=datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"))
            (result / "release-manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
            (result / "SHA256SUMS.txt").write_text("".join(f"{a['sha256']}  {a['name']}\n" for a in assets), encoding="utf-8")
            (result / "RELEASE_NOTES.md").write_text(release_notes(display, version, base, assets), encoding="utf-8")
            # The handoff must be publishable from Windows where gh is
            # authenticated; include the publisher itself so a build cannot
            # produce a directory without it.
            shutil.copy2(HERE / "publish.py", result / "publish.py")
            result.rename(dist)
        print(f"Release files: {dist}")
    except (OSError, ValueError, zipfile.BadZipFile, subprocess.CalledProcessError) as error:
        parser.exit(1, f"release build: {error}\n")


if __name__ == "__main__":
    main()
