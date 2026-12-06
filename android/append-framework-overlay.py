#!/usr/bin/env python3
"""Append a built framework overlay tar to a new prepared Browser image store."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory


def append_overlay(base: Path, overlay: Path, output: Path, *,
                   allow_legacy_native_import=False):
    base = base.resolve(strict=True)
    overlay = overlay.resolve(strict=True)
    output = output.resolve()
    if output.exists() or output.is_relative_to(base.parent):
        raise ValueError("Choose a new store directory outside the existing image store")
    metadata = json.loads(base.read_text())
    # The legacy Native stock tar import records no Architecture field.
    # Only the Native runner, which selects that known ARM64 fixture,
    # may opt into this exception. Do not infer or rewrite image metadata.
    legacy = (allow_legacy_native_import and metadata.get("Architecture") is None
              and metadata.get("ImageReference") == "localhost/podish-redroid13:stock")
    if metadata.get("Architecture") not in ("arm64", "aarch64") and not legacy:
        raise ValueError("Expected an ARM64 base image")
    if not metadata.get("Layers"):
        raise ValueError("No base layers")

    # Use the existing tarfs index generator, which moves its input tar.
    # Copy the source tar to scratch first so neither input is changed.
    index_tool = Path(__file__).resolve().parents[1] / "scripts/apple/index-tarfs.py"
    with TemporaryDirectory(prefix="podish-framework-index-") as scratch_name:
        scratch = Path(scratch_name)
        tar = scratch / "overlay.tar"
        shutil.copyfile(overlay, tar)
        store = scratch / "store"
        subprocess.run(["python3", str(index_tool), str(tar), str(store)], check=True)
        layer = json.loads((store / "image.json").read_text())["Layers"][0]
        digest = layer["Digest"].removeprefix("sha256:")
        blob = Path("blobs") / f"{digest}.tar"
        index = Path("indexes") / f"{digest}.json"
        # Keep original base metadata/config and all layers in order.
        # Symlink individual files rather than whole folders, so adding the
        # new layer cannot write into the original prepared store.
        output.mkdir(parents=True)
        for old in metadata["Layers"]:
            for key in ("BlobPath", "IndexPath"):
                rel = Path(old[key])
                if rel.is_absolute() or ".." in rel.parts:
                    raise ValueError(f"Invalid relative layer path: {rel}")
                target = (base.parent / rel).resolve(strict=True)
                dest = output / rel
                dest.parent.mkdir(parents=True, exist_ok=True)
                if not dest.exists():
                    dest.symlink_to(target)

        for key, rel in (("BlobPath", blob), ("IndexPath", index)):
            dest = output / rel
            dest.parent.mkdir(parents=True, exist_ok=True)
            if dest.exists():
                raise ValueError(f"Overlay layer already exists: {rel}")
            shutil.copyfile(store / layer[key], dest)
            layer[key] = str(rel)
        metadata["Layers"].append(layer)
        # Local diagnostic image identity, not a registry manifest digest.
        metadata["ManifestDigest"] = "sha256:" + hashlib.sha256(
            json.dumps(metadata["Layers"], sort_keys=True, separators=(",", ":")).encode()
        ).hexdigest()
        metadata["StoreDirectory"] = "."
        (output / "image.json").write_text(json.dumps(metadata, indent=2) + "\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base_image", type=Path)
    parser.add_argument("built_overlay_tar", type=Path)
    parser.add_argument("new_store_directory", type=Path)
    args = parser.parse_args()
    append_overlay(args.base_image, args.built_overlay_tar, args.new_store_directory)


if __name__ == "__main__":
    main()
