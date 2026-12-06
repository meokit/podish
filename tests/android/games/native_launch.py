#!/usr/bin/env python3
"""Launch against a cloned stock ANGLE test fixture, never the source fixture."""
from pathlib import Path
import subprocess
import shutil

def prepare(fixture, out, apk, guest, vulkan_hal=None):
    state, trial = out / "android-state", out / "android-trial"
    (state / ".fiberpod").mkdir(parents=True)
    subprocess.run(["cp", "-cR", str(fixture / "android-state/.fiberpod/oci"), str(state / ".fiberpod/oci")], check=True)
    trial.mkdir()
    source = fixture / "android-trial"
    for name in ("init", "init.rc", "boringssl.rc", "fuse-connections", "services"):
        subprocess.run(["cp", "-cR", str(source / name), str(trial / name)], check=True)
    output = trial / "output"
    output.mkdir()
    (output / "home-probe.sh").write_text(guest)
    volumes = []
    for line in (trial / "services/volumes.txt").read_text().splitlines():
        if not line.strip():
            continue
        name, target = line.split(":", 1)
        if not target.endswith(":ro") or target.startswith("/system/etc/podish-game.apk:"):
            raise ValueError(f"Expected a trusted read-only stock fixture volume, got {target}")
        local=trial/"services"/Path(name).name
        if not local.exists():
            raise ValueError(f"Missing stock fixture volume: {local}")
        volumes += ["--volume", f"{local}:{target}"]
    if vulkan_hal is not None:
        target = "/vendor/lib64/hw/vulkan.podish-direct.so:ro"
        if any(volume.endswith(":" + target) for volume in volumes):
            raise ValueError("Fixture already provides a conflicting direct Vulkan HAL")
        shutil.copyfile(vulkan_hal, trial / "services/vulkan.podish-direct.so")
        volumes += ["--volume", f"{trial/'services/vulkan.podish-direct.so'}:{target}"]
    volumes += ["--volume", f"{apk}:/system/etc/podish-game.apk:ro"]
    return state, trial, volumes

def command(cli, trial, volumes, compositor, direct_vulkan=False, fs_backend="overlay-tmpfs"):
    if fs_backend not in ("overlay-tmpfs", "overlay-silkfs"):
        raise ValueError("Unsupported disposable overlay backend")
    return [str(cli), "--log-level", "info", "--log-file", str(trial/"engine.log"),
            "run", "--rm", "--android-binder", "--network", "private",
            "--fs-backend", fs_backend, "--cpu-opt", "JitMode=exact", "--gles",
            "--wayland-server", "--wayland-desktop-size", "540x320", "--compositor", str(compositor),
            "-v", f"{trial/'init'}:/system/bin/init:ro",
            "-v", f"{trial/'init.rc'}:/system/etc/init/hw/init.rc:ro",
            "-v", f"{trial/'boringssl.rc'}:/vendor/etc/init/boringssl_self_test.rc:ro",
            "-v", f"{trial/'fuse-connections'}:/sys/fs/fuse/connections:ro",
            "-v", f"{trial/'output'}:/podish-desktop", *volumes,
            "localhost/podish-redroid13:stock", "/init", "androidboot.hardware=redroid",
            "androidboot.podish=1", "androidboot.use_memfd=1", "androidboot.redroid_gpu_mode=guest",
            "androidboot.redroid_width=540", "androidboot.redroid_height=320", "androidboot.redroid_dpi=120",
            "androidboot.redroid_fps=60", "androidboot.podish_host_gl=1", "androidboot.podish_wayland=1",
            *(["androidboot.podish_direct_vulkan=1"] if direct_vulkan else [])]
