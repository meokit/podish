#!/usr/bin/env python3
"""Create two disposable prepared-image stores differing only in TAR layout.

Append a valid synthetic read-only layer to an existing prepared Alpine
store. Both variants have the same config and ballast files, modes and
contents. The packed variant places all hot configs together; the scattered
variant interleaves cold ballast between config groups. This is a controlled
fixture, not an OCI image repacker or a publishable registry image.
"""
import argparse
import hashlib
import io
import json
from pathlib import Path
import shutil
import sys
import tarfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "Podish.Browser/scripts"))
from build_image_cache_manifest import build

MIB = 1024 * 1024
CONFIG_DIR = "opt/podish-io-configs"
BALLAST_DIR = "opt/podish-io-ballast"


def config_data(i):
    # Different contents per file, small textual settings, stable across runs.
    return (f"section={i:04d}\n" + "".join(
        f"option_{j:03d}=profile{i:04d}-value{(i * 17 + j * 31) % 997:03d}\n"
        for j in range(32 + i % 32))).encode()


def add(tar, name, data=None):
    member = tarfile.TarInfo(name)
    member.mode = 0o755 if data is None else 0o644
    member.uid = member.gid = member.mtime = 0
    member.type = tarfile.DIRTYPE if data is None else tarfile.REGTYPE
    member.size = 0 if data is None else len(data)
    tar.addfile(member, None if data is None else io.BytesIO(data))


def layer(store, count, group_size, scattered):
    temp = store / "blobs" / "synthetic-layout.tmp"
    groups = (count + group_size - 1) // group_size
    with tarfile.open(temp, "w", format=tarfile.USTAR_FORMAT) as tar:
        add(tar, CONFIG_DIR)
        add(tar, BALLAST_DIR)
        for group in range(groups):
            for i in range(group * group_size, min(count, (group + 1) * group_size)):
                add(tar, f"{CONFIG_DIR}/{i:04d}.conf", config_data(i))
            if scattered:
                add(tar, f"{BALLAST_DIR}/{group:04d}.bin", bytes([group % 256]) * MIB)
        if not scattered:
            for group in range(groups):
                add(tar, f"{BALLAST_DIR}/{group:04d}.bin", bytes([group % 256]) * MIB)
    with temp.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    blob = store / "blobs" / f"{digest}.tar"
    temp.rename(blob)
    index_path = store / "indexes" / f"{digest}.json"
    entries = []
    with tarfile.open(blob, "r:") as tar:
        for member in tar:
            entry = {"Path": "/" + member.name, "Type": 0x4000 if member.isdir() else 0x8000,
                     "Mode": member.mode, "Size": member.size}
            if member.isfile():
                entry.update(DataOffset=member.offset_data, BlobDigest="sha256:" + digest)
            entries.append(entry)
    # Same logical index order regardless of physical TAR order.
    index_path.write_text(json.dumps(sorted(entries, key=lambda m: m["Path"]), separators=(",", ":")))
    return {"Digest": "sha256:" + digest, "MediaType": "application/vnd.oci.image.layer.v1.tar",
            "Size": blob.stat().st_size, "BlobPath": blob.relative_to(store).as_posix(),
            "IndexPath": index_path.relative_to(store).as_posix()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base", type=Path)
    parser.add_argument("out", type=Path, help="New output directory")
    parser.add_argument("--count", type=int, default=1024)
    parser.add_argument("--group-size", type=int, default=16)
    args = parser.parse_args()
    if not 1 <= args.count <= 4096 or not 8 <= args.group_size <= args.count:
        parser.error("Require count 1–4096 and group size 8–count")
    args.out.mkdir(parents=True)
    expected = []
    for i in range(args.count):
        name = f"/{CONFIG_DIR}/{i:04d}.conf"
        expected.append(f"{hashlib.sha256(config_data(i)).hexdigest()}  {name}")
    (args.out / "expected-config-sha256.txt").write_text("\n".join(expected) + "\n")
    for layout in ("packed", "scattered"):
        store = args.out / layout
        shutil.copytree(args.base, store)
        image = json.loads((store / "image.json").read_text())
        image["Layers"].append(layer(store, args.count, args.group_size, layout == "scattered"))
        image["ImageReference"] = "localhost/synthetic-config-layout:" + layout
        image["ManifestDigest"] = "sha256:" + hashlib.sha256(json.dumps(image["Layers"]).encode()).hexdigest()
        image["StoreDirectory"] = "."
        manifest = store / "image.json"
        manifest.write_text(json.dumps(image, separators=(",", ":")))
        sidecar = build(manifest)
        (store / "image-cache.json").write_text(json.dumps(sidecar, separators=(",", ":")) + "\n")
        print(layout, image["Layers"][-1]["Size"], image["Layers"][-1]["Digest"], store)


if __name__ == "__main__":
    main()
