#!/usr/bin/env python3
"""Append the readiness and MT daemon binaries to a trusted prepared guest TAR."""
import argparse
import hashlib
import json
from pathlib import Path
import tarfile

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("image", type=Path, help="Parent prepared trusted OCI image directory")
p.add_argument("readiness", type=Path)
p.add_argument("daemon", type=Path)
p.add_argument("output", type=Path)
args = p.parse_args()
metadata = json.loads((args.image / "image.json").read_text())
if len(metadata["Layers"]) != 1:
    raise SystemExit("Expected dedicated single-layer libfuse3 fixture")
layer = metadata["Layers"][0]
blob = args.image / layer["BlobPath"]
with blob.open("rb") as source:
    sha = hashlib.file_digest(source, "sha256").hexdigest()
if layer["Digest"] != "sha256:" + sha:
    raise SystemExit("Parent TAR digest mismatch")
with tarfile.open(blob, "r:") as source, tarfile.open(args.output, "x", format=tarfile.PAX_FORMAT) as output:
    paths = set()
    for member in source:
        paths.add(member.name.removeprefix("./").strip("/"))
        output.addfile(member, source.extractfile(member) if member.isfile() else None)
    for name, binary in (("bin/podish-fuse-readiness", args.readiness),
                         ("bin/podish-libfuse-mt", args.daemon)):
        if name in paths:
            raise SystemExit(f"Unexpected existing file {name}")
        member = tarfile.TarInfo(name)
        member.mode = 0o755
        member.size = binary.stat().st_size
        with binary.open("rb") as contents:
            output.addfile(member, contents)
