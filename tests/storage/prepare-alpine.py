#!/usr/bin/env python3
"""Add mount-point placeholders to a checksum-verified Alpine minirootfs.
Does not modify/extract the input and preserves original TAR member metadata.
Import the resulting TAR into a prepared OCI store using Podish CLI.
"""
import argparse
import hashlib
import io
from pathlib import Path
import tarfile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("rootfs", type=Path)
parser.add_argument("output", type=Path)
parser.add_argument("--sha256", required=True, help="Official archive SHA-256")
parser.add_argument("--probe", type=Path, help="Optional statically compiled ARM64 POSIX probe")
args = parser.parse_args()
with args.rootfs.open("rb") as source:
    digest = hashlib.file_digest(source, "sha256").hexdigest()
if digest != args.sha256.lower():
    raise SystemExit(f"Alpine checksum mismatch: got {digest}")
if args.rootfs.resolve() == args.output.resolve():
    raise SystemExit("Input and output paths must differ")
with tarfile.open(args.rootfs, "r:*") as source, tarfile.open(args.output, "x", format=tarfile.PAX_FORMAT) as dest:
    paths = {}
    for member in source:
        paths[member.name.removeprefix("./").strip("/")] = member
        dest.addfile(member, source.extractfile(member) if member.isfile() else None)
    for name in ("data", "dev", "proc", "tmp", "run", "mnt", "mnt/share"):
        if name in paths:
            if not paths[name].isdir():
                raise SystemExit(f"Expected directory mountpoint: {name}")
            continue
        member = tarfile.TarInfo(name)
        member.type = tarfile.DIRTYPE
        member.mode = 0o1777 if name == "tmp" else 0o755
        dest.addfile(member)
    for name in ("etc/hosts", "etc/hostname", "etc/resolv.conf"):
        if name not in paths:
            member = tarfile.TarInfo(name)
            member.mode = 0o644
            dest.addfile(member, io.BytesIO())
    if args.probe:
        name = "bin/podish-storage-probe"
        if name in paths:
            raise SystemExit(f"Unexpected existing probe path: {name}")
        member = tarfile.TarInfo(name)
        member.mode = 0o755
        member.size = args.probe.stat().st_size
        with args.probe.open("rb") as payload:
            dest.addfile(member, payload)
print(f"Prepared {args.output} from Alpine SHA-256 {digest}")
