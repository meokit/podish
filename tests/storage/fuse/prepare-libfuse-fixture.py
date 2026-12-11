#!/usr/bin/env python3
"""Append verified Alpine fuse3 runtime packages + test daemon to prepared TAR.

Package authenticity must be verified using the stock Alpine apk verify in
an isolated guest before calling this script. Fixed hashes are from the
verified Alpine v3.22 aarch64 packages used in this test.
"""
import argparse
import hashlib
from pathlib import Path
import tarfile

SHA256 = {
    "fuse-common-3.16.2-r1.apk": "8dbb363057cf281c7001d5a11987d8defcb0bd233d772b7dd7447a7f0c8b6c54",
    "fuse3-3.16.2-r1.apk": "cb77007fa83b6e75a6da20aecab37c79a62f3aee25958eba7b3b382bf8bcc099",
    "fuse3-libs-3.16.2-r1.apk": "27ce9cdd67921757cac7e1e22f21cb8f85adb891a7350dce0f9c49e1128bff04",
}
p = argparse.ArgumentParser(description=__doc__)
p.add_argument("base_tar", type=Path)
p.add_argument("apk_dir", type=Path)
p.add_argument("daemon", type=Path)
p.add_argument("output_tar", type=Path)
p.add_argument("--client", type=Path)
args = p.parse_args()

with tarfile.open(args.base_tar, "r:*") as source, tarfile.open(args.output_tar, "x", format=tarfile.PAX_FORMAT) as out:
    paths = set()
    for member in source:
        paths.add(member.name.removeprefix("./").strip("/"))
        out.addfile(member, source.extractfile(member) if member.isfile() else None)
    for filename, expected in SHA256.items():
        package = args.apk_dir / filename
        with package.open("rb") as file:
            if hashlib.file_digest(file, "sha256").hexdigest() != expected:
                raise SystemExit(f"APK SHA256 mismatch: {filename}")
        with tarfile.open(package, "r:gz", ignore_zeros=True) as apk:
            for member in apk:
                name = member.name.removeprefix("./").strip("/")
                if not (name.startswith(("usr/bin/", "usr/sbin/", "usr/lib/", "sbin/", "lib/", "etc/"))):
                    continue
                if name in paths:
                    continue
                paths.add(name)
                out.addfile(member, apk.extractfile(member) if member.isfile() else None)
    if "mnt/fuse" not in paths:
        mountpoint = tarfile.TarInfo("mnt/fuse")
        mountpoint.type = tarfile.DIRTYPE
        mountpoint.mode = 0o755
        out.addfile(mountpoint)
    for name, binary in [("bin/podish-libfuse-daemon", args.daemon), ("bin/podish-fuse-client", args.client)]:
        if binary is None:
            continue
        if name in paths:
            raise SystemExit(f"Unexpected preexisting probe file {name}")
        entry = tarfile.TarInfo(name)
        entry.size = binary.stat().st_size
        entry.mode = 0o755
        with binary.open("rb") as file:
            out.addfile(entry, file)

print(f"Prepared {args.output_tar}")
