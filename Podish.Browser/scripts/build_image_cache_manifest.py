#!/usr/bin/env python3
"""Create an optional Browser cache sidecar from an actual prepared OCI store.

Unlike registry layer descriptors, hashes/sizes here identify the bytes served
by the range server. The image and index hashes bind the complete read view.
"""
import argparse
import hashlib
import json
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


def build(image: Path) -> dict:
    store = image.parent
    raw = image.read_bytes()
    data = json.loads(raw)
    layers = []
    for layer in data["Layers"]:
        blob = layer["BlobPath"]
        index = layer["IndexPath"]
        layers.append({
            "blob": {"path": blob, **describe(safe_path(store, blob), blocks=True)},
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
    args = parser.parse_args()
    output = args.image.with_name("image-cache.json")
    result = build(args.image)
    temp = output.with_suffix(".json.tmp")
    temp.write_text(json.dumps(result, separators=(",", ":")) + "\n")
    temp.replace(output)
    print(f"Generated {output} for {len(result['layers'])} layers")


if __name__ == "__main__":
    main()
