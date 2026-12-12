#!/usr/bin/env python3
"""Stock Android Vulkan native-buffer Wayland checkpoint acceptance.

The image input is the isolated fixture produced by
../android/graphics-checkpoint-probe/prepare-isolated.py. This is a PGR1
native-buffer release path, not an Android swapchain test.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile

REPO = Path(__file__).resolve().parents[2]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--prepared", type=Path, required=True, help="directory produced by prepare-isolated.py")
    parser.add_argument("--out", type=Path, required=True, help="new results directory")
    parser.add_argument("--ndk", type=Path, required=True)
    parser.add_argument("--mesa", type=Path, required=True, help="Mesa source with Android HAL stub headers")
    parser.add_argument("--headers", type=Path, required=True, help="Vulkan-Headers include directory")
    parser.add_argument("--gralloc", type=Path, required=True, help="gralloc.podish.so from native-0005")
    parser.add_argument("--vulkan", type=Path, required=True, help="PodishKosmicKrisp executable")
    parser.add_argument("--compositor", type=Path, required=True, help="PodishCompositor executable")
    parser.add_argument("--active", action="store_true", help="capture the attached PGR1 buffer and explicit retire fence")
    parser.add_argument("--timeout", type=float, default=120)
    parser.add_argument("cli", nargs=argparse.REMAINDER, help="CLI executable and arguments after --")
    args = parser.parse_args()
    cli = args.cli[1:] if args.cli[:1] == ["--"] else args.cli
    if not cli:
        parser.error("pass the CLI invocation after --")
    cli = [str(Path(x).resolve()) if Path(x).is_file() else x for x in cli]
    out = args.out.resolve(); out.mkdir(parents=True, exist_ok=False)
    cli = [*cli, "--root", str(out / "store")]
    root = out / "root"; shutil.copytree(args.prepared.resolve() / "root", root, symlinks=True)
    shutil.copy2(args.gralloc, root / "vendor/lib64/hw/gralloc.podish.so")
    host = "darwin-x86_64" if os.uname().sysname == "Darwin" else "linux-x86_64"
    clang = args.ndk.resolve() / "toolchains/llvm/prebuilt" / host / "bin/aarch64-linux-android33-clang"
    defines = ["-DPODISH_VK_STOCK_NATIVE_BUFFER", "-DPODISH_VK_STOCK_COLOR_BUFFER", "-DPODISH_VK_STOCK_PRESENT",
               "-DPODISH_VK_STOCK_DRAW", "-DPODISH_VK_CHECKPOINT_PRESENT"]
    if args.active:
        defines.append("-DPODISH_VK_CHECKPOINT_ACTIVE_PRESENT")
    subprocess.run([str(clang), *defines, "-isystem", str(args.mesa.resolve() / "include/android_stub"),
                    "-I", str(args.headers.resolve()), "-I", str(REPO / "android/hwc"),
                    "-O2", "-Wall", "-Wextra", "-Werror", str(REPO / "tests/vulkan/android-vulkan-loader-probe.c"),
                    str(REPO / "android/hwc/wayland.c"), "-llog", "-ldl", "-o", str(root / "vulkan-wayland-probe")],
                   check=True)
    image = out / "image"; (image / "blobs").mkdir(parents=True); (image / "indexes").mkdir()
    blob = image / "blobs/root.tar"
    def normalize(info):
        info.uid = info.gid = 0
        return info
    with tarfile.open(blob, "w") as tar:
        for child in sorted(root.iterdir()):
            tar.add(child, arcname=child.name, recursive=True, filter=normalize)
    digest = hashlib.sha256(blob.read_bytes()).hexdigest()
    metadata = {"ImageReference": "localhost/podish-android-vulkan-wayland:latest", "Registry": "localhost",
                "Repository": "podish-android-vulkan-wayland", "Tag": "latest", "ManifestDigest": "sha256:" + digest,
                "StoreDirectory": ".", "Layers": [{"Digest": "sha256:" + digest,
                "MediaType": "application/vnd.oci.image.layer.v1.tar", "Size": blob.stat().st_size,
                "BlobPath": "blobs/root.tar", "IndexPath": "indexes/root.index.json"}]}
    (image / "image.json").write_text(json.dumps(metadata, indent=2) + "\n")
    env = os.environ.copy()
    env.update(PODISH_DIRECT_VULKAN_HAL="1", PODISH_DIRECT_VULKAN_NATIVE_BUFFER="1",
               PODISH_KOSMICKRISP_LIBRARY=str(args.vulkan.resolve()))
    common = ["run", "--rm", "--fs-backend", "overlay-tmpfs", "--wayland-server", "--wayland-desktop-size", "160x160",
              "--compositor", str(args.compositor.resolve())]
    checkpoint = out / "guest.checkpoint"
    def run(stage, command):
        result = subprocess.run(cli + ["--log-level", "debug", "--log-file", str(out / (stage + ".engine.log"))] + command,
                                env=env, capture_output=True, text=True, timeout=args.timeout)
        (out / (stage + ".console.log")).write_text(result.stdout + result.stderr)
        return result
    save = run("save", common + ["--checkpoint-file", str(checkpoint), "--env",
               "LD_LIBRARY_PATH=/system/lib64:/vendor/lib64/hw", str(image), "/vulkan-wayland-probe"])
    required = "READY: checkpoint with active PGR1" if args.active else "PASS: stock public Vulkan render into private optimal image"
    if save.returncode != 75 or required not in save.stdout or not checkpoint.is_file():
        raise RuntimeError(f"source presentation or capture failed (exit {save.returncode}); see {out / 'save.console.log'}")
    if not any("Wayland physical present" in line and "displayed=True" in line
               for line in (out / "save.engine.log").read_text(errors="replace").splitlines()):
        raise RuntimeError(f"source frame was not physically presented; see {out / 'save.engine.log'}")
    restore = run("restore", common + ["--restore-checkpoint", str(checkpoint), str(image)])
    required = ["PASS: restored stock Android Vulkan device reports VK_ERROR_DEVICE_LOST",
                "PASS: restored stock Android Vulkan native-buffer Wayland presentation recreated"]
    if args.active:
        required.extend(["PASS: restored active PGR1 Wayland connection remains usable",
                         "PASS: restored pending release fence and old PGR1 PRIME report loss"])
    if restore.returncode != 0 or any(text not in restore.stdout for text in required):
        raise RuntimeError(f"restore failed (exit {restore.returncode}); see {out / 'restore.console.log'}")
    restore_engine = (out / "restore.engine.log").read_text(errors="replace")
    if not any("Wayland physical present" in line and "displayed=True" in line
               for line in restore_engine.splitlines()):
        raise RuntimeError(f"restored frame was not physically presented; see {out / 'restore.engine.log'}")
    if args.active:
        # The restored old attachment is discarded. The first accepted
        # connection is the replacement client's new presentation session.
        old, separator, _ = restore_engine.partition("Wayland accepted client connection")
        if not separator or "Wayland physical present" in old or                 "interface=zwp_linux_buffer_release_v1 opcode=1" not in old:
            raise RuntimeError(f"old attachment had unexpected restore feedback; see {out / 'restore.engine.log'}")
    print("ANDROID_VULKAN_NATIVE_BUFFER_WAYLAND_RESTORE_PASS" + (" active" if args.active else " cleaned"))


if __name__ == "__main__":
    main()
