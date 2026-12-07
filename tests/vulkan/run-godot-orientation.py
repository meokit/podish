#!/usr/bin/env python3
"""Capture a pinned local Godot Mobile Vulkan export on a disposable Native guest.

Admission and image capture do not assert orientation. A reviewer must inspect
the actual game text in the host window; wallpaper/boot/system UI are not passes.
"""
import argparse
import os
import re
from pathlib import Path
import subprocess
import sys
import time

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "tests/android/games"))
import run as admission
from native_launch import command, prepare


def guest_script(game):
    # Reuse the reviewed CTS tutorial-only initialization, not a generic
    # settings or modal bypass. Native /data is likewise disposable here.
    before, after = "emit BOOT_READY\n", "\ngetprop ro.hardware.egl"
    browser = admission.guest_script(game, "browser-angle", cts_immersive_confirmed=True)
    initialization = browser.split(before, 1)[1].split(after, 1)[0]
    native = admission.guest_script(game, "native-vulkan", observe_seconds=10)
    marker = before + ":" + after
    if native.count(marker) != 1:
        raise ValueError("Guest admission initialization slot changed")
    return native.replace(marker, before + initialization + after, 1)


def renderer_evidence(log):
    # Require the actual Godot renderer and the fixed demo's rendering-device
    # marker, not just the Android system's selected graphics properties.
    return (bool(re.search(r"I/godot\s*\(\s*\d+\): Vulkan [0-9.]+ - Forward Mobile - Using Device", log))
            and bool(re.search(r"I/godot\s*\(\s*\d+\): PODISH_GAME_RENDERER rd=true api=[0-9.]+", log)))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("out", "fixture", "apk", "local-export-manifest", "build-tools",
                 "cli", "dotnet", "angle-dir", "compositor", "vulkan-driver",
                 "vulkan-hal", "validator", "window-finder"):
        parser.add_argument("--" + name, required=True,
                            type=lambda s: Path(s).expanduser().resolve())
    parser.add_argument("--cts-immersive-confirmed", required=True, action="store_true",
                        help="Pre-confirm only the fullscreen tutorial in disposable user 0")
    parser.add_argument("--timeout", type=int, default=600)
    args = parser.parse_args()
    if args.out.is_relative_to(REPO) or not 1 <= args.timeout <= 1200:
        parser.error("Use a new external output directory and a bounded timeout")
    args.out.mkdir(parents=True)
    game = next(g for g in admission.CATALOG["games"] if g["id"] == "godot-squash")
    game = admission.local_export(game, "native-vulkan", args.local_export_manifest, args.apk)
    admission.inspect_apk(args.apk, game, args.build_tools, args.out)
    state, trial, volumes = prepare(args.fixture, args.out, args.apk, guest_script(game),
                                    vulkan_hal=args.vulkan_hal)
    cmd = [str(args.dotnet), *command(args.cli, trial, volumes, args.compositor,
                                     direct_vulkan=True)]
    env = {k: v for k, v in os.environ.items() if not k.startswith("PODISH_")}
    env.update(DOTNET_ROOT=str(args.dotnet.parent), PODISH_SHARED_GPU="1",
               PODISH_HOST_GL_ANDROID_READER="1", PODISH_HOST_GL_BACKEND="angle",
               PODISH_ANGLE_DIR=str(args.angle_dir), PODISH_DIRECT_VULKAN_HAL="1",
               PODISH_DIRECT_VULKAN_NATIVE_BUFFER="1",
               PODISH_KOSMICKRISP_LIBRARY=str(args.vulkan_driver),
               PODISH_DIRECT_VULKAN_SPIRV_TOOLS_LIBRARY=str(args.validator))
    config = {"command": cmd, "cwd": str(state), "game": game,
              "cts_immersive_confirmed": True, "timeout_seconds": args.timeout,
              "inputs_sha256": {name: admission.digest(getattr(args, name)) for name in
                                ("apk", "local_export_manifest", "cli", "compositor",
                                 "vulkan_driver", "vulkan_hal", "validator")},
              "env": {k: v for k, v in env.items() if k.startswith(("PODISH_", "DOTNET_ROOT"))}}
    admission.write_json(args.out / "config.json", config)
    log = trial / "output/runner.log"
    image = None
    with (args.out / "boot.log").open("w") as boot:
        proc = subprocess.Popen(cmd, env=env, cwd=state, stdout=boot,
                                stderr=subprocess.STDOUT, start_new_session=True)
        try:
            deadline = time.monotonic() + args.timeout
            while time.monotonic() < deadline and proc.poll() is None:
                observed = admission.read(log)
                if "GAME_ADMISSION DONE" in observed:
                    break
                time.sleep(1)
            config["process_exit_before_cleanup"] = proc.poll()
            if proc.poll() is None:
                image = admission.native_window_capture(proc.pid, args.out, args.window_finder)
        finally:
            admission.stop(proc)
            config["cleanup_exit_code"] = proc.returncode
    observed = admission.read(log)
    status = admission.classify(observed, game["package"])
    ready = "GAME_ADMISSION CTS_IMMERSIVE_INIT_READY" in observed
    done = "GAME_ADMISSION DONE" in observed
    capture = bool(image and admission.valid_png(image))
    renderer = renderer_evidence(observed)
    result = {"admission": status, "cts_immersive_ready": ready, "done": done,
              "forward_mobile_vulkan": renderer,
              "host_capture_sha256": admission.digest(image) if capture else None,
              "orientation": "REQUIRES_VISUAL_REVIEW",
              "process_exit_before_cleanup": config["process_exit_before_cleanup"]}
    admission.write_json(args.out / "config.json", config)
    admission.write_json(args.out / "orientation-result.json", result)
    print(result)
    return 0 if (status == "ADMISSION_ONLY" and ready and done and renderer and capture
                 and config["process_exit_before_cleanup"] is None) else 1


if __name__ == "__main__":
    sys.exit(main())
