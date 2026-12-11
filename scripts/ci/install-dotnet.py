#!/usr/bin/env python3
"""Install the pinned .NET SDK from the locked host archive.

actions/setup-dotnet cannot resolve the nightly pinned by global.json
(ci.dot.net + rollForward: disable), so CI reads the archive URL and sha256
from the same lock the Browser toolchain uses and verifies the download here.

Lookup order:
1. Podish.Browser/scripts/shared-toolchain.lock.json, inputs with role "sdk"
   whose file name carries this machine's runtime identifier;
2. scripts/ci/sdk-archives.json for the Linux and Windows CI runners.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import platform
import shutil
import sys
import tarfile
import tempfile
import urllib.request
import zipfile
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
LOCK = REPO / "Podish.Browser/scripts/shared-toolchain.lock.json"
ARCHIVES = REPO / "scripts/ci/sdk-archives.json"


def runtime_identifier() -> str:
    system = platform.system().lower()
    machine = platform.machine().lower()
    if system == "darwin" and machine in ("arm64", "aarch64"):
        return "osx-arm64"
    if system == "darwin":
        return "osx-x64"
    if system == "linux":
        return {"x86_64": "linux-x64", "amd64": "linux-x64",
                "aarch64": "linux-arm64", "arm64": "linux-arm64"}.get(machine, f"linux-{machine}")
    if system == "windows":
        return "win-x64" if machine in ("amd64", "x86_64") else f"win-{machine}"
    raise SystemExit(f"Unsupported host platform: {system}-{machine}")


def load_archive(rid: str) -> dict:
    try:
        lock = json.loads(LOCK.read_text())
    except (OSError, ValueError) as error:
        raise SystemExit(f"Cannot read {LOCK}: {error}") from error
    for item in lock.get("inputs", []):
        if item.get("role") == "sdk" and rid in item.get("file", ""):
            return {**item, "source": str(LOCK), "version": lock["sdk_version"]}
    try:
        extra = json.loads(ARCHIVES.read_text())
    except (OSError, ValueError) as error:
        raise SystemExit(f"Cannot read {ARCHIVES}: {error}") from error
    archive = extra.get("archives", {}).get(rid)
    if archive is None:
        raise SystemExit(f"No pinned SDK archive for {rid} in {LOCK} or {ARCHIVES}")
    return {**archive, "source": str(ARCHIVES), "version": extra["sdk_version"]}


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        while chunk := stream.read(1 << 22):
            digest.update(chunk)
    return digest.hexdigest()


def download(archive: dict, download_dir: Path) -> Path:
    download_dir.mkdir(parents=True, exist_ok=True)
    target = download_dir / archive["file"]
    if target.is_file() and sha256(target) == archive["sha256"]:
        print(f"Reusing verified archive {target}")
        return target
    target.unlink(missing_ok=True)
    partial = target.with_suffix(target.suffix + ".part")
    print(f"Downloading {archive['url']}")
    request = urllib.request.Request(archive["url"], headers={"User-Agent": "podish-ci-install-dotnet"})
    with urllib.request.urlopen(request, timeout=600) as response, partial.open("wb") as out:
        shutil.copyfileobj(response, out)
    actual = sha256(partial)
    if actual != archive["sha256"]:
        partial.unlink(missing_ok=True)
        raise SystemExit(f"sha256 mismatch for {archive['url']}: {actual} != {archive['sha256']}")
    partial.replace(target)
    print(f"Verified sha256 {actual}")
    return target


def extract(archive_path: Path, destination: Path) -> None:
    staging = Path(tempfile.mkdtemp(prefix=f".{destination.name}.", dir=destination.parent))
    try:
        if archive_path.suffix == ".zip":
            with zipfile.ZipFile(archive_path) as archive:
                archive.extractall(staging)
        else:
            with tarfile.open(archive_path, "r:gz") as archive:
                archive.extractall(staging)
        if destination.exists():
            shutil.rmtree(destination)
        os.replace(staging, destination)
    except BaseException:
        shutil.rmtree(staging, ignore_errors=True)
        raise


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dest", type=Path,
                        help="SDK destination (default: $PODISH_TOOLCHAIN/dotnet-<version>)")
    parser.add_argument("--downloads", type=Path,
                        help="Archive cache (default: <toolchain>/downloads)")
    parser.add_argument("--force", action="store_true", help="Reinstall even if the target exists")
    args = parser.parse_args()

    rid = runtime_identifier()
    archive = load_archive(rid)
    version = archive["version"]
    toolchain = Path(os.environ.get("PODISH_TOOLCHAIN") or Path.home() / ".podish/toolchain")
    destination = (args.dest or toolchain / f"dotnet-{version}").resolve()
    downloads = (args.downloads or toolchain / "downloads").resolve()
    dotnet = destination / ("dotnet.exe" if os.name == "nt" else "dotnet")

    if not args.force and dotnet.is_file():
        print(f"Using existing SDK {destination}")
    else:
        print(f"Installing pinned SDK {version} ({rid}) from {archive['source']}")
        archive_path = download(archive, downloads)
        destination.parent.mkdir(parents=True, exist_ok=True)
        extract(archive_path, destination)

    version_file = destination / "sdk" / version / ".version"
    if version_file.is_file():
        print("SDK .version: " + " ".join(version_file.read_text().split()))
    if os.environ.get("GITHUB_PATH"):
        with open(os.environ["GITHUB_PATH"], "a", encoding="utf-8") as path_file:
            path_file.write(str(destination) + os.linesep)
    print(f"dotnet: {dotnet}")
    print(f"Add to PATH: export PATH=\"{destination}:$PATH\"")
    return 0


if __name__ == "__main__":
    sys.exit(main())
