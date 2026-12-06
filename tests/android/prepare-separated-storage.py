#!/usr/bin/env python3
"""Add a Bionic storage probe to a new prepared Android image for cold-boot QA."""
import argparse
import io
from pathlib import Path
import subprocess
import tarfile
import tempfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
p = argparse.ArgumentParser(description=__doc__)
p.add_argument("--image", type=Path, required=True, help="Copied prepared Android image.json")
p.add_argument("--out", type=Path, required=True, help="New prepared diagnostic image")
p.add_argument("--ndk-clang", type=Path, required=True, help="aarch64-linux-android33-clang")
args = p.parse_args()
with tempfile.TemporaryDirectory() as name:
    scratch = Path(name)
    for source, binary in [(HERE / "storage-fuse-probe.c", "podish-storage-fuse"),
                           (ROOT / "tests/storage/fuse/alpine-fuse-client.c", "podish-storage-client")]:
        subprocess.run([args.ndk_clang, "-O2", "-static", "-Wall", "-Wextra", "-o", scratch / binary, source], check=True)
    overlay = scratch / "overlay.tar"
    with tarfile.open(overlay, "w") as tar:
        for entry, data, mode in [
            ("system/etc/init/podish-storage-probe.rc", b"on post-fs-data\n    exec -- /system/bin/sh /system/etc/podish-storage-probe.sh\n", 0o644),
            ("system/etc/podish-storage-probe.sh", (HERE / "separated-storage-probe.sh").read_bytes(), 0o755),
            *[(f"system/bin/{binary}", (scratch / binary).read_bytes(), 0o755)
              for binary in ("podish-storage-fuse", "podish-storage-client")]
        ]:
            info = tarfile.TarInfo(entry)
            info.size, info.mode = len(data), mode
            tar.addfile(info, io.BytesIO(data))
    subprocess.run(["python3", ROOT / "android/append-framework-overlay.py", args.image, overlay, args.out], check=True)
