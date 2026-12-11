#!/usr/bin/env python3
"""Run the same prepared EGL fixture natively, headless, in a fresh scratch store."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import signal
import subprocess
import time

SERVICE_EXIT = re.compile(r"Service 'podish-egl-fence-probe' \(pid \d+\) exited with status (\d+)")


def clone_store(source, dest):
    metadata = json.loads(source.read_text())
    dest.mkdir()
    (dest / "image.json").write_bytes(source.read_bytes())
    for layer in metadata["Layers"]:
        for key in ("BlobPath", "IndexPath"):
            rel = Path(layer[key])
            if rel.is_absolute() or ".." in rel.parts:
                raise ValueError(f"Invalid layer path {rel}")
            target = dest / rel
            target.parent.mkdir(parents=True, exist_ok=True)
            if not target.exists():
                target.symlink_to((source.parent / rel).resolve(strict=True))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cli", type=Path, required=True, help="Built Podish.Cli.dll with PodishBootProfile=true")
    parser.add_argument("--image", type=Path, required=True, help="Trusted prepared probe image.json")
    parser.add_argument("--out", type=Path, required=True, help="New output/scratch directory")
    parser.add_argument("--timeout", type=int, default=90)
    args = parser.parse_args()
    if args.timeout <= 0 or args.timeout > 120:
        parser.error("Use a bounded observation of 1–120 seconds")
    out = args.out.resolve()
    image = args.image.resolve(strict=True)
    if out.exists() or out.is_relative_to(image.parent):
        parser.error("Use a new scratch directory outside the input store")
    out.mkdir(parents=True)
    store = out / "image"
    clone_store(image, store)
    print("image_sha256=" + hashlib.sha256(image.read_bytes()).hexdigest(), flush=True)
    log = out / "engine.log"
    argv = ["dotnet", str(args.cli.resolve(strict=True)), "--log-level", "warn",
            "--log-file", str(log), "run", "--rm", "--android-binder",
            "--network", "private", "--platform", "linux/arm64",
            "--fs-backend", "overlay-tmpfs", "--memory", "1536M", "--vcpus", "1",
            "--cpu-opt", "JitMode=exact", "--cpu-opt", "BlockCacheSize=8m",
            str(store), "/init", "androidboot.hardware=redroid", "androidboot.podish=1",
            "androidboot.podish_wasm=1", "androidboot.use_memfd=1", "androidboot.redroid_gpu_mode=guest",
            "androidboot.podish_wayland=1", "androidboot.podish_webgpu=0",
            "androidboot.redroid_width=540", "androidboot.redroid_height=320",
            "androidboot.redroid_dpi=120", "androidboot.redroid_fps=30"]
    (out / "argv.json").write_text(json.dumps(argv, indent=2) + "\n")
    status = None
    measured = []
    start = time.monotonic()
    with (out / "console.log").open("w") as output, (out / "result.txt").open("w") as result:
        p = subprocess.Popen(argv, cwd=out, stdout=output, stderr=subprocess.STDOUT,
                             start_new_session=True)
        try:
            while time.monotonic() - start < args.timeout:
                if log.exists():
                    text = log.read_text(errors="replace")
                    match = SERVICE_EXIT.search(text)
                    if match:
                        status = int(match[1])
                        measured = [line for line in text.splitlines()
                                    if "PodishEglFence:" in line or SERVICE_EXIT.search(line)]
                        break
                if p.poll() is not None:
                    break
                time.sleep(0.25)
        finally:
            if p.poll() is None:
                # Stop only our own emulator process, not the guest probe or
                # another container. The observed service status is distinct.
                p.send_signal(signal.SIGINT)
                try:
                    p.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    p.kill()
                    p.wait()
        passed = status == 0 and any("PASS stock software EGL fence and pixel probe" in line
                                     for line in measured) and all(any(
            f"passes={n} pixel=255,0,0,255" in line for line in measured) for n in (1, 4, 16))
        for line in measured:
            print(line, file=result)
        summary = f"fixture_status={status} emulator_status={p.returncode} pass={passed}"
        print(summary, file=result)
        print(summary, flush=True)
    return 0 if passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
