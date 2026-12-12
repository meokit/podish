#!/usr/bin/env python3
"""Create a minimal Android Bionic EGL/Vulkan checkpoint fixture from native-0005."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tarfile

REPO = Path(__file__).resolve().parents[3]


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--rootfs", type=Path, required=True, help="native-0005 rootfs tar")
    p.add_argument("--out", type=Path, required=True, help="new disposable output directory")
    p.add_argument("--ndk", type=Path, required=True)
    p.add_argument("--vendor", type=Path, required=True, help="built vendor/lib64 directory with egl/ and hw/")
    p.add_argument("--readelf", default="llvm-readelf")
    a = p.parse_args()
    out = a.out.resolve(); out.mkdir(parents=True, exist_ok=False)
    src = out / "source"; src.mkdir()
    subprocess.run(["tar", "-xf", str(a.rootfs.resolve()), "-C", str(src)], check=True)
    root = out / "root"
    runtime = Path("apex/com.android.runtime")
    for name in (runtime / "bin", runtime / "lib64/bionic", Path("system/bin"), Path("system/lib64"),
                 Path("vendor/lib64/egl"), Path("vendor/lib64/hw")):
        (root / name).mkdir(parents=True, exist_ok=True)
    shutil.copy2(src / "system/apex/com.android.runtime/bin/linker64", root / runtime / "bin/linker64")
    for file in (src / "system/apex/com.android.runtime/lib64/bionic").glob("*.so"):
        shutil.copy2(file, root / runtime / "lib64/bionic" / file.name)
    (root / "system/bin/linker64").symlink_to("/apex/com.android.runtime/bin/linker64")
    for lib in ("libc", "libdl", "libm", "libdl_android"):
        (root / "system/lib64" / (lib + ".so")).symlink_to("/apex/com.android.runtime/lib64/bionic/" + lib + ".so")
    dirs = [src / p for p in ("system/lib64", "system_ext/lib64", "product/lib64", "vendor/lib64", "odm/lib64")]
    dirs += [p / "lib64" for p in (src / "system/apex").iterdir() if p.is_dir()]
    dirs += [src / "system/apex/com.android.runtime/lib64/bionic"]

    def find_library(name):
        for directory in dirs:
            path = directory / name
            for _ in range(16):
                if not path.is_symlink():
                    break
                link = os.readlink(path)
                path = src / link.lstrip("/") if link.startswith("/") else path.parent / link
            if path.is_file():
                return path
        raise FileNotFoundError(name)

    queue = ["libvulkan.so", "libEGL.so", "libGLESv1_CM.so", "libGLESv2.so", "liblog.so"]
    seen = set()
    while queue:
        name = queue.pop()
        if name in seen:
            continue
        seen.add(name)
        source = find_library(name); target = root / "system/lib64" / name
        if not target.is_symlink():
            shutil.copy2(source, target)
        dynamic = subprocess.check_output([a.readelf, "-d", str(source)], text=True)
        queue.extend(re.findall(r"Shared library: \[([^]]+)\]", dynamic))
    vendor = a.vendor.resolve()
    for name in ("egl/libGLES_podish_host.so", "egl/libGLES_podish_thunks.so", "hw/vulkan.podish-direct.so"):
        shutil.copy2(vendor / name, root / "vendor/lib64" / name)
    host = "darwin-x86_64" if os.uname().sysname == "Darwin" else "linux-x86_64"
    clang = a.ndk.resolve() / "toolchains/llvm/prebuilt" / host / "bin/aarch64-linux-android33-clang"
    subprocess.run([str(clang), "-DPODISH_ISOLATED", "-O2", "-Wall", "-Wextra", "-Werror",
                    str(Path(__file__).with_name("probe.c")), "-lEGL", "-lGLESv2", "-lvulkan", "-ldl",
                    "-o", str(root / "probe")], check=True)
    image = out / "image"; (image / "blobs").mkdir(parents=True); (image / "indexes").mkdir()
    blob = image / "blobs/root.tar"
    def normalize(info):
        info.uid = info.gid = 0
        return info
    with tarfile.open(blob, "w") as tar:
        for child in sorted(root.iterdir()):
            tar.add(child, arcname=child.name, recursive=True, filter=normalize)
    digest = hashlib.sha256(blob.read_bytes()).hexdigest()
    meta = {"ImageReference": "localhost/podish-android-graphics-probe:latest", "Registry": "localhost",
            "Repository": "podish-android-graphics-probe", "Tag": "latest", "ManifestDigest": "sha256:" + digest,
            "StoreDirectory": ".", "Layers": [{"Digest": "sha256:" + digest,
            "MediaType": "application/vnd.oci.image.layer.v1.tar", "Size": blob.stat().st_size,
            "BlobPath": "blobs/root.tar", "IndexPath": "indexes/root.index.json"}]}
    (image / "image.json").write_text(json.dumps(meta, indent=2) + "\n")
    print(f"Prepared {image}: {len(seen)} Android loader libraries")


if __name__ == "__main__":
    main()
