#!/usr/bin/env python3
"""Check Android public EGL/Vulkan device loss across a fresh host process."""
import argparse
import os
from pathlib import Path
import subprocess


def run(command, env, log, timeout):
    result = subprocess.run(command, env=env, capture_output=True, text=True, timeout=timeout)
    log.write_text(result.stdout + result.stderr)
    return result


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--image", type=Path, required=True, help="image from prepare-isolated.py")
    p.add_argument("--output", type=Path, required=True, help="new results directory")
    p.add_argument("--zink", type=Path, required=True)
    p.add_argument("--vulkan", type=Path, required=True)
    p.add_argument("--timeout", type=float, default=120)
    p.add_argument("cli", nargs=argparse.REMAINDER, help="CLI executable and arguments, after --")
    a = p.parse_args()
    cli = a.cli[1:] if a.cli[:1] == ["--"] else a.cli
    if not cli:
        p.error("pass the CLI invocation after --")
    cli = [str(Path(x).resolve()) if Path(x).is_file() else x for x in cli]
    image = a.image.resolve(); out = a.output.resolve(); out.mkdir(parents=True, exist_ok=False)
    cli = [*cli, "--root", str(out / "store")]
    env = os.environ.copy()
    env.update(PODISH_HOST_GL_BACKEND="zink", PODISH_HOST_ZINK_LIBRARY=str(a.zink.resolve()),
               PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY=str(a.vulkan.resolve()),
               PODISH_KOSMICKRISP_LIBRARY=str(a.vulkan.resolve()), PODISH_DIRECT_VULKAN_HAL="1")
    common = ["run", "--rm", "--fs-backend", "overlay-tmpfs", "--gles"]
    checkpoint = out / "graphics.checkpoint"
    save = run(cli + common + ["--checkpoint-file", str(checkpoint), "--env",
               "LD_LIBRARY_PATH=/system/lib64:/vendor/lib64/egl:/vendor/lib64/hw", str(image), "/probe"],
               env, out / "save.log", a.timeout)
    if save.returncode != 75 or "PODISH_GRAPHICS_PROBE READY" not in save.stdout or not checkpoint.is_file():
        raise RuntimeError(f"save failed (exit {save.returncode}); see {out / 'save.log'}")
    restore = run(cli + common + ["--restore-checkpoint", str(checkpoint), str(image)], env,
                  out / "restore.log", a.timeout)
    if (restore.returncode != 0 or "PODISH_GRAPHICS_PROBE RESTORED swap=0 egl=0x300e" not in restore.stdout or
            "PODISH_GRAPHICS_PROBE PASS" not in restore.stdout):
        raise RuntimeError(f"restore failed (exit {restore.returncode}); see {out / 'restore.log'}")
    if "device=-4 queue=-4" not in restore.stdout:
        raise RuntimeError(f"Vulkan loss missing; see {out / 'restore.log'}")
    print("ANDROID_ISOLATED_PUBLIC_GRAPHICS_RESTORE_PASS")


if __name__ == "__main__":
    main()
