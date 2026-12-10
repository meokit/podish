#!/usr/bin/env python3
"""Copy the WebView provider tree out of a prepared rootfs tar.

The `browser-lite` product trims the WebView provider at export time, so the
Browser rootfs has no `webview.apk` and the framework cannot start
`WebViewUpdateService`. The Native profile of the same AOSP build still ships
the provider (`/system/product/app/webview/` with its `oat/arm64` output and
`/system/etc/permissions/android.software.webview.xml`). This tool copies
exactly those entries into a directory that an overlay layer can carry, without
touching the source tar.

The extraction is a single streaming pass: the source tar is >1 GiB and only a
handful of small members (plus the APK) are needed.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import sys
import tarfile
from tempfile import mkdtemp

# The payload list is shared with the overlay injector so the two sides cannot
# drift; only the extraction rules below live here.
from webview_provider import MEMBERS


def member_names(info):
    """Tar members are written with and without a leading `./`."""
    name = info.name
    while name.startswith("./"):
        name = name[2:]
    return name.rstrip("/")


def extract(source: Path, output: Path):
    output = output.resolve()
    if output.exists() and any(output.iterdir()):
        raise ValueError(f"Output directory is not empty: {output}")
    # Extract and validate into a private sibling first. A failure must not leave
    # a half-populated output tree behind, because the next run refuses a
    # non-empty directory and the only way out would be to delete it by hand.
    output.parent.mkdir(parents=True, exist_ok=True)
    staging = Path(mkdtemp(dir=output.parent, prefix=f".{output.name}.partial-"))
    try:
        provenance = _extract_into(source, staging)
        provenance["source"] = str(source)
        provenance["sourceBytes"] = source.stat().st_size
        provenance["sourceSha256"] = file_sha256(source)
        (staging / "provenance.json").write_text(json.dumps(provenance, indent=2) + "\n")
        # rename(2) replaces an existing empty directory atomically; there is no
        # window in which the output path does not exist.
        os.replace(staging, output)
        return provenance
    except BaseException:
        try:
            shutil.rmtree(staging)
        except OSError as error:
            print(f"warning: could not remove staging directory {staging}: {error}",
                  file=sys.stderr)
        raise


def _extract_into(source: Path, output: Path):
    wanted = set(MEMBERS)
    found = {}
    with tarfile.open(source, "r|") as tar:
        for info in tar:
            name = member_names(info)
            if name not in wanted:
                continue
            if name in found:
                # One destination, one member. Skipping the second would make the
                # first occurrence win silently, which is what the injector refuses.
                raise ValueError(f"Duplicate member in the source tar: {name}")
            if not info.isfile():
                raise ValueError(f"Not a regular file in the source tar: {name} ({info.type!r})")
            dest = output / name
            dest.parent.mkdir(parents=True, exist_ok=True)
            payload = tar.extractfile(info)
            if payload is None:
                raise ValueError(f"No payload for regular file: {name}")
            digest = hashlib.sha256()
            written = 0
            with dest.open("wb") as out:
                while chunk := payload.read(1 << 20):
                    digest.update(chunk)
                    written += len(chunk)
                    out.write(chunk)
            if written != info.size:
                raise ValueError(f"Declared size mismatch for {name}: {written} != {info.size}")
            dest.chmod(info.mode & 0o777)
            found[name] = {"bytes": dest.stat().st_size, "mode": f"{info.mode & 0o777:04o}",
                           "uid": info.uid, "gid": info.gid,
                           "sha256": digest.hexdigest()}
    missing = sorted(wanted - set(found))
    if missing:
        raise ValueError("Source tar is missing: " + ", ".join(missing))
    return {"members": found}


def file_sha256(path: Path):
    digest = hashlib.sha256()
    with path.open("rb") as f:
        while chunk := f.read(1 << 22):
            digest.update(chunk)
    return digest.hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source_tar", type=Path,
                        help="prepared rootfs tar that still contains the provider (the Native export)")
    parser.add_argument("output_directory", type=Path,
                        help="new directory to hold the extracted provider tree")
    args = parser.parse_args()
    provenance = extract(args.source_tar, args.output_directory)
    print(f"{len(provenance['members'])} members from {args.source_tar} -> {args.output_directory}")


if __name__ == "__main__":
    main()
