#!/usr/bin/env python3
"""Restore eager Zygote preload in a legacy stock-derived Browser image.

The legacy stock-image overlay sets --enable-lazy-preload on the primary
Zygote, which skips registration of AndroidKeyStoreProvider in Android 13.
Restore the ordinary stock startup command, retaining all other init lines
and the original layer store. Source-built images no longer force lazy
preloading via a Podish property.
"""
import argparse
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import subprocess
import sys
import tarfile

TARGET = "/system/etc/init/hw/init.zygote64.rc"
STOCK_COMMAND = b"service zygote /system/bin/app_process64 -Xzygote /system/bin --zygote --start-system-server"
LAZY_OPTION = b" --enable-lazy-preload"
REPO = Path(__file__).resolve().parents[1]


def sha(data):
    return hashlib.sha256(data).hexdigest()


def restore_eager_preload(rc):
    lazy_command = STOCK_COMMAND + LAZY_OPTION
    if rc.splitlines().count(lazy_command) != 1 or rc.count(LAZY_OPTION) != 1:
        raise ValueError("Expected the legacy lazy-preload Zygote service command")
    return rc.replace(lazy_command, STOCK_COMMAND, 1)


def read_effective_rc(base, metadata):
    target = PurePosixPath(TARGET)
    ancestors = set(target.parents)
    # This migration targets the trusted stock-derived init overlays, not
    # arbitrary OCI trees. Reject obscured targets rather than resurrect a
    # file hidden by a whiteout or by a non-directory ancestor.
    whiteouts = {
        str(path.parent / (".wh." + path.name))
        for path in {target, *ancestors} if path.name
    } | {str(path / ".wh..wh..opq") for path in ancestors}
    match = None
    for layer in metadata["Layers"]:
        index_path, blob_path = (Path(layer[key]) for key in ("IndexPath", "BlobPath"))
        if any(p.is_absolute() or ".." in p.parts for p in (index_path, blob_path)):
            raise ValueError("Expected relative indexed image paths")
        for entry in json.loads((base.parent / index_path).read_text()):
            path = entry["Path"]
            if path in whiteouts or (PurePosixPath(path) in ancestors and entry["Type"] != 16384):
                raise ValueError("Ambiguous Zygote rc path in indexed image")
            if path == TARGET:
                match = entry, base.parent / blob_path, layer["Digest"]
    if match is None:
        raise ValueError("Missing primary Zygote init rc")
    entry, blob, digest = match
    if (entry["Type"] != 32768 or entry["InlineData"] is not None
            or not 0 < entry["Size"] < 65536 or entry["DataOffset"] < 0
            or entry["BlobDigest"] != digest):
        raise ValueError("Unexpected indexed Zygote rc metadata")
    with blob.open("rb") as f:
        f.seek(entry["DataOffset"])
        data = f.read(entry["Size"])
    if len(data) != entry["Size"]:
        raise ValueError("Truncated indexed Zygote rc")
    return data, entry, digest


def prepare_image(base, out):
    base, out = base.resolve(strict=True), out.resolve()
    if out.exists() or out.is_relative_to(REPO) or out.is_relative_to(base.parent):
        raise ValueError("Choose a new separate external artifact directory")
    original_manifest = base.read_bytes()
    metadata = json.loads(original_manifest)
    if metadata.get("Architecture") not in ("arm64", "aarch64"):
        raise ValueError("Expected an ARM64 base image")
    original, entry, digest = read_effective_rc(base, metadata)
    patched = restore_eager_preload(original)
    out.mkdir(parents=True)
    archive = out / "eager-zygote.tar"
    with tarfile.open(archive, "w", format=tarfile.USTAR_FORMAT) as tar:
        info = tarfile.TarInfo(TARGET.lstrip("/"))
        info.size = len(patched)
        info.mode = entry["Mode"]
        info.uid = entry["Uid"]
        info.gid = entry["Gid"]
        info.mtime = 0
        tar.addfile(info, io.BytesIO(patched))
    image = out / "image"
    subprocess.run(
        [sys.executable, str(REPO / "android/append-framework-overlay.py"), str(base), str(archive), str(image)],
        check=True, timeout=120,
    )
    prepared_manifest = (image / "image.json").read_bytes()
    prepared_metadata = json.loads(prepared_manifest)
    report = {
        "base_image": str(base),
        "base_image_sha256": sha(original_manifest),
        "base_manifest_digest": metadata["ManifestDigest"],
        "source_blob_digest": digest,
        "path": TARGET,
        "before_sha256": sha(original),
        "after_sha256": sha(patched),
        "overlay_blob_digest": prepared_metadata["Layers"][-1]["Digest"],
        "prepared_image": str(image / "image.json"),
        "prepared_image_sha256": sha(prepared_manifest),
        "prepared_manifest_digest": prepared_metadata["ManifestDigest"],
    }
    (out / "manifest.json").write_text(json.dumps(report, indent=2) + "\n")
    return report


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--base-image", type=Path, required=True)
    p.add_argument("--out", type=Path, required=True)
    args = p.parse_args()
    print(json.dumps(prepare_image(args.base_image, args.out), indent=2))


if __name__ == "__main__":
    main()
