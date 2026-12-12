#!/usr/bin/env python3
"""Create an optional Browser cache sidecar from an actual prepared OCI store.

Unlike registry layer descriptors, hashes/sizes here identify the bytes served
by the range server. The image and index hashes bind the complete read view.
"""
import argparse
import gzip
import hashlib
import json
import os
import tempfile
from pathlib import Path, PurePosixPath

BLOCK_SIZE = 1024 * 1024


def safe_path(store: Path, name: str) -> Path:
    path = PurePosixPath(name)
    if (path.is_absolute() or not path.parts or ".." in path.parts
            or any(c in name for c in ":?#\\%")):
        raise ValueError(f"unsupported store-relative path: {name}")
    result = (store / path).resolve(strict=True)
    if not result.is_relative_to(store.resolve()) or not result.is_file():
        raise ValueError(f"path escapes store: {name}")
    return result


def describe(path: Path, blocks: bool = False) -> dict:
    digest = hashlib.sha256()
    size = 0
    hashes = []
    with path.open("rb") as f:
        while chunk := f.read(BLOCK_SIZE):
            size += len(chunk)
            digest.update(chunk)
            if blocks:
                hashes.append(hashlib.sha256(chunk).hexdigest())
    result = {"sha256": digest.hexdigest(), "size": size}
    if blocks:
        if not size:
            raise ValueError(f"empty TAR: {path}")
        result["blocks"] = hashes
    return result


def make_gzip_pack(source: Path, store: Path, expected_blocks: list[str] | None = None) -> dict:
    """Write independently compressed raw blocks under a content-addressed name."""
    pack_dir = store / "packs"
    pack_dir.mkdir(exist_ok=True)
    chunks = []
    digest = hashlib.sha256()
    size = 0
    fd, temp_name = tempfile.mkstemp(prefix=".pack-", suffix=".tmp", dir=pack_dir)
    try:
        with os.fdopen(fd, "wb") as output, source.open("rb") as input_file:
            while chunk := input_file.read(BLOCK_SIZE):
                if expected_blocks is not None and (len(chunks) >= len(expected_blocks)
                        or hashlib.sha256(chunk).hexdigest() != expected_blocks[len(chunks)]):
                    raise ValueError(f"TAR changed while creating pack: {source}")
                encoded = gzip.compress(chunk, compresslevel=6, mtime=0)
                output.write(encoded)
                digest.update(encoded)
                chunks.append({"offset": size, "length": len(encoded)})
                size += len(encoded)
        if expected_blocks is not None and len(chunks) != len(expected_blocks):
            raise ValueError(f"TAR changed while creating pack: {source}")
        name = f"packs/{digest.hexdigest()}.gzpack"
        os.replace(temp_name, store / name)
        return {"encoding": "gzip", "path": name, "size": size,
                "sha256": digest.hexdigest(), "chunks": chunks}
    finally:
        Path(temp_name).unlink(missing_ok=True)


def build(image: Path, gzip_pack: bool = False) -> dict:
    store = image.parent
    raw = image.read_bytes()
    data = json.loads(raw)
    layers = []
    for layer in data["Layers"]:
        blob = layer["BlobPath"]
        index = layer["IndexPath"]
        blob_file = safe_path(store, blob)
        blob_descriptor = {"path": blob, **describe(blob_file, blocks=True)}
        if gzip_pack:
            blob_descriptor["pack"] = make_gzip_pack(blob_file, store, blob_descriptor["blocks"])
        layers.append({
            "blob": blob_descriptor,
            "index": {"path": index, **describe(safe_path(store, index))},
        })
    return {
        "version": 1,
        "blockSize": BLOCK_SIZE,
        "image": {"sha256": hashlib.sha256(raw).hexdigest(), "size": len(raw)},
        "layers": layers,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("image", type=Path, help="prepared image.json")
    parser.add_argument("--gzip-pack", action="store_true",
                        help="add an immutable independently gzipped block pack for each TAR")
    args = parser.parse_args()
    output = args.image.with_name("image-cache.json")
    result = build(args.image, gzip_pack=args.gzip_pack)
    temp = output.with_suffix(".json.tmp")
    temp.write_text(json.dumps(result, separators=(",", ":")) + "\n")
    temp.replace(output)
    print(f"Generated {output} for {len(result['layers'])} layers")


if __name__ == "__main__":
    main()
