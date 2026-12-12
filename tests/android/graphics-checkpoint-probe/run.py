#!/usr/bin/env python3
"""Run an Android public EGL/Vulkan client across a fresh-host checkpoint.

The input is a native-0005 image with Podish Host GL, direct Vulkan and HWC
layers. Build the probe with the Android API 33 NDK as described in --help.
"""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import time

MARKER = "PODISH_GRAPHICS_PROBE "


def prepare(base, dest, probe, baseline):
    meta = json.loads((base / "image.json").read_text())
    dest.mkdir(parents=True)
    for layer in meta["Layers"]:
        for key in ("BlobPath", "IndexPath"):
            source, target = base / layer[key], dest / layer[key]
            target.parent.mkdir(parents=True, exist_ok=True)
            if source.exists():
                try:
                    os.link(source, target)
                except OSError:
                    shutil.copy2(source, target)
    command = "/system/bin/podish-graphics-checkpoint-probe" + (" --baseline" if baseline else "")
    rc = ("on property:sys.boot_completed=1\n    start podish-graphics-checkpoint\n\n"
          f"service podish-graphics-checkpoint {command}\n    user root\n    group root graphics shell log\n"
          "    disabled\n    oneshot\n").encode()
    blob = dest / "blobs/graphics-probe.tar"
    with tarfile.open(blob, "w") as tar:
        for name, data, mode in (("system/etc/init/podish-graphics-checkpoint.rc", rc, 0o644),
                                 ("system/bin/podish-graphics-checkpoint-probe", probe.read_bytes(), 0o755)):
            entry = tarfile.TarInfo(name)
            entry.size, entry.mode = len(data), mode
            tar.addfile(entry, io.BytesIO(data))
    digest = hashlib.sha256(blob.read_bytes()).hexdigest()
    meta["Layers"].append({"Digest": "sha256:" + digest, "MediaType": "application/vnd.oci.image.layer.v1.tar",
                           "Size": blob.stat().st_size, "BlobPath": "blobs/graphics-probe.tar",
                           "IndexPath": "indexes/graphics-probe.index.json"})
    meta["ManifestDigest"] = "sha256:" + hashlib.sha256((meta["ManifestDigest"] + digest).encode()).hexdigest()
    meta["StoreDirectory"] = "."
    (dest / "image.json").write_text(json.dumps(meta, indent=2) + "\n")


def stage(cli, command, output, env, expected, timeout, may_exit=False):
    log = output / (expected.lower().replace("_", "-") + ".log")
    console = log.with_suffix(".console.log")
    with console.open("w") as out:
        process = subprocess.Popen(cli + ["--log-level", "info", "--log-file", str(log)] + command,
                                   stdout=out, stderr=subprocess.STDOUT, env=env)
        try:
            end = time.monotonic() + timeout
            offset = 0
            while time.monotonic() < end:
                if log.exists():
                    with log.open(errors="replace") as stream:
                        stream.seek(offset)
                        for line in stream:
                            if MARKER + "FAIL" in line:
                                raise RuntimeError(line.strip())
                            if MARKER + expected in line:
                                return
                        offset = stream.tell()
                code = process.poll()
                if code is not None:
                    if may_exit and code == 75 and expected == "SAVE_EXIT":
                        return
                    raise RuntimeError(f"guest exited {code} before {expected}; see {log} and {console}")
                time.sleep(0.2)
            raise TimeoutError(f"no {expected} within {timeout}s; see {log} and {console}")
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--image", type=Path, required=True)
    p.add_argument("--probe", type=Path, required=True, help="API 33 NDK executable; compile probe.c with -lEGL -lGLESv2 -lvulkan")
    p.add_argument("--output", type=Path, required=True, help="new output directory")
    p.add_argument("--compositor", type=Path, required=True)
    p.add_argument("--zink", type=Path, required=True)
    p.add_argument("--vulkan", type=Path, required=True)
    p.add_argument("--baseline", action="store_true", help="test live EGL/Vulkan creation without taking a checkpoint")
    p.add_argument("--timeout", type=float, default=300)
    p.add_argument("cli", nargs=argparse.REMAINDER, help="CLI executable and arguments, after --")
    a = p.parse_args()
    cli = a.cli[1:] if a.cli[:1] == ["--"] else a.cli
    if not cli:
        p.error("pass the CLI invocation after --")
    cli = [str(Path(x).resolve()) if Path(x).is_file() else x for x in cli]
    out = a.output.resolve(); out.mkdir(parents=True, exist_ok=False)
    cli = [*cli, "--root", str(out / "store")]
    image = out / "image"; prepare(a.image.resolve(), image, a.probe.resolve(), a.baseline)
    env = os.environ.copy()
    env.update(PODISH_HOST_GL_BACKEND="zink", PODISH_HOST_ZINK_LIBRARY=str(a.zink.resolve()),
               PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY=str(a.vulkan.resolve()),
               PODISH_KOSMICKRISP_LIBRARY=str(a.vulkan.resolve()), PODISH_DIRECT_VULKAN_HAL="1",
               PODISH_DIRECT_VULKAN_NATIVE_BUFFER="1")
    common = ["run", "--rm", "--platform", "linux/arm64", "--android-binder", "--network", "private",
              "--fs-backend", "overlay-tmpfs", "--memory", "2048M", "--gles", "--wayland-server",
              "--compositor", str(a.compositor.resolve()), "--wayland-desktop-size", "540x960"]
    boot = [str(image), "/init", "androidboot.hardware=redroid", "androidboot.podish=1", "androidboot.use_memfd=1",
            "androidboot.redroid_gpu_mode=guest", "androidboot.podish_wayland=1", "androidboot.podish_host_gl=1",
            "androidboot.podish_direct_vulkan=1", "androidboot.redroid_width=540", "androidboot.redroid_height=960",
            "androidboot.redroid_fps=15"]
    if a.baseline:
        stage(cli, common + boot, out, env, "BASELINE_PASS", a.timeout)
        print("ANDROID_PUBLIC_GRAPHICS_BASELINE_PASS")
        return
    checkpoint = out / "graphics.checkpoint"
    stage(cli, common + ["--checkpoint-file", str(checkpoint)] + boot, out, env, "SAVE_EXIT", a.timeout, True)
    if not checkpoint.is_file():
        raise RuntimeError("checkpoint not created")
    stage(cli, common + ["--restore-checkpoint", str(checkpoint), str(image)], out, env, "PASS", a.timeout)
    print("ANDROID_PUBLIC_GRAPHICS_RESTORE_PASS")


if __name__ == "__main__":
    main()
