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
from pathlib import Path
import tarfile

# Provider payload. Modes and ownership come from the source tar so the copied
# tree keeps the permissions the platform expects for a system app.
MEMBERS = (
    "system/product/app/webview/webview.apk",
    "system/product/app/webview/oat/arm64/webview.odex",
    "system/product/app/webview/oat/arm64/webview.vdex",
    # The Browser profile also trims its WebView client app; the same build's
    # Native profile keeps `org.chromium.webview_shell` (Browser2) with its
    # precompiled dex, so the diagnostic layer can open a URL with it.
    "system/product/app/Browser2/Browser2.apk",
    "system/product/app/Browser2/oat/arm64/Browser2.odex",
    "system/product/app/Browser2/oat/arm64/Browser2.vdex",
    "system/etc/permissions/android.software.webview.xml",
)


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
    wanted = set(MEMBERS)
    found = {}
    with tarfile.open(source, "r|") as tar:
        for info in tar:
            name = member_names(info)
            if name not in wanted or name in found:
                continue
            dest = output / name
            dest.parent.mkdir(parents=True, exist_ok=True)
            payload = tar.extractfile(info)
            if payload is None:
                raise ValueError(f"Not a regular file in the source tar: {name}")
            digest = hashlib.sha256()
            with dest.open("wb") as out:
                while chunk := payload.read(1 << 20):
                    digest.update(chunk)
                    out.write(chunk)
            dest.chmod(info.mode & 0o777)
            found[name] = {"bytes": dest.stat().st_size, "mode": f"{info.mode & 0o777:04o}",
                           "uid": info.uid, "gid": info.gid,
                           "sha256": digest.hexdigest()}
            if len(found) == len(wanted):
                break
    missing = sorted(wanted - set(found))
    if missing:
        raise ValueError("Source tar is missing: " + ", ".join(missing))
    provenance = {
        "source": str(source),
        "sourceBytes": source.stat().st_size,
        "sourceSha256": file_sha256(source),
        "members": found,
    }
    (output / "provenance.json").write_text(json.dumps(provenance, indent=2) + "\n")
    return provenance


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
