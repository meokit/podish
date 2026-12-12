#!/usr/bin/env python3
"""Checkpoint Wayland connections, retained windows and host graphics sessions."""

import argparse
import os
from pathlib import Path
import shutil
import subprocess
import tarfile

from test_live_checkpoint import build_guest, assert_status, CHECKPOINT_SAVED, GUEST_SUCCESS


def build_egl_window_guest(output, rootfs, glue):
    source = Path(__file__).resolve().parent.parent / "gles" / "direct-wayland.c"
    probe = output / "egl-window"
    subprocess.run(
        [os.environ.get("ZIG", "zig"), "cc", "-target", "x86-linux-gnu.2.11", "-O2",
         "-Wall", "-Wextra", "-Werror", "-I", str(source.parents[2] / "graphics" / "guest" / "include"),
         "-I", str(rootfs / "usr" / "include"), str(source), "-L", str(glue),
         "-L", str(rootfs / "usr" / "lib" / "i386-linux-gnu"),
         "-lEGL", "-lGLESv2", "-lwayland-client", "-lwayland-egl", "-pthread", "-o", str(probe)],
        check=True,
    )
    return probe


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--graphics", choices=("idle", "mapped-shm", "egl", "egl-window", "vulkan"), default="idle")
    parser.add_argument("--egl-window-rootfs", type=Path,
                        help="extracted Debian i386 rootfs with libwayland-dev for the public EGL window test")
    parser.add_argument("--compositor", type=Path)
    parser.add_argument("--vulkan-driver", type=Path)
    parser.add_argument("--vulkan-headers", type=Path)
    parser.add_argument("cli", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    cli = args.cli[1:] if args.cli and args.cli[0] == "--" else args.cli
    if not cli:
        parser.error("pass the Podish CLI invocation after --")
    if args.graphics == "vulkan" and not (args.vulkan_driver and args.vulkan_headers):
        parser.error("Vulkan requires --vulkan-driver and --vulkan-headers")
    if args.graphics == "egl-window" and not (
        args.compositor and args.egl_window_rootfs and os.environ.get("PODISH_GLES_GUEST_DIR")
    ):
        parser.error("egl-window requires --compositor, --egl-window-rootfs and PODISH_GLES_GUEST_DIR")
    env = os.environ.copy()
    cli = [str(Path(value).resolve()) if Path(value).is_file() else value for value in cli]
    output = args.output.resolve()
    cli = [*cli, "--root", str(output / "store")]
    output.mkdir(parents=True)
    if args.graphics == "egl-window":
        root = args.egl_window_rootfs.resolve(strict=True)
        glue = Path(env["PODISH_GLES_GUEST_DIR"]).resolve(strict=True)
        env["PODISH_GLES_GUEST_DIR"] = str(glue)
        guest = build_egl_window_guest(output, root, glue)
    else:
        root = output / "root"
        (root / "run").mkdir(parents=True)
        guest = build_guest(output, "aarch64", args.vulkan_headers)
        (root / "payload").write_bytes(b"abcdef" + b"p" * (8192 - 6))
    archive = output / "root.tar"
    with tarfile.open(archive, "w") as tar:
        for child in sorted(root.iterdir()):
            tar.add(child, arcname=child.name)
        tar.add(guest, arcname="probe")
    image = "localhost/checkpoint-wayland:latest"
    imported = subprocess.run([*cli, "import", str(archive), image], cwd=output,
                              capture_output=True, text=True, timeout=30)
    assert_status(imported, 0, "Wayland image import")

    run = ["run", "--rm", "--fs-backend", "overlay-tmpfs",
           "--wayland-server", "--wayland-desktop-size", "160x160"]
    if args.compositor:
        run.extend(["--compositor", str(args.compositor.resolve())])
    if args.graphics in ("egl", "egl-window"):
        run.append("--gles")
    if args.graphics == "egl" and not args.compositor:
        run.append("--kmsdrm-devices-only")
    if args.graphics == "vulkan":
        env["PODISH_KOSMICKRISP_LIBRARY"] = str(args.vulkan_driver.resolve())
    snapshot = str(output / "wayland.checkpoint")
    source_env = []
    if args.graphics == "egl-window":
        source_env = ["-e", "PODISH_TEST_WAYLAND_CHECKPOINT=1"]
        probe_args = []
        restore_status = 0
        restore_marker = "PASS: Wayland EGL_CONTEXT_LOST and new window surface on the original connection"
    else:
        probe_args = [{"idle": "Wo", "mapped-shm": "WM", "egl": "We", "vulkan": "Wv"}[args.graphics]]
        restore_status = GUEST_SUCCESS
        restore_marker = "guest resumed"
    for stage, expected, options in (
        ("source", CHECKPOINT_SAVED, [*source_env, "--checkpoint-file", snapshot, image, "/probe", *probe_args]),
        ("restore", restore_status, ["--restore-checkpoint", snapshot, image]),
    ):
        result = subprocess.run([*cli, "--log-level", "debug", "--log-file", str(output / f"{stage}.engine.log"),
                                 *run, *options], cwd=output, env=env, capture_output=True, text=True, timeout=45)
        (output / f"{stage}.console.log").write_text(result.stdout + result.stderr)
        assert_status(result, expected, f"Wayland {args.graphics} {stage}")
        if stage == "source":
            with open(snapshot, "rb") as stream:
                assert stream.read(9) == b"PODISHCP\x06"
        else:
            assert restore_marker in result.stdout
        if args.graphics == "mapped-shm":
            engine = (output / f"{stage}.engine.log").read_text()
            assert "Wayland SDL host presented surfaces=1" in engine, f"{stage} never displayed the retained window"
        if args.graphics == "egl-window":
            engine = (output / f"{stage}.engine.log").read_text()
            assert "Composited a Wayland GPU buffer" in engine, f"{stage} never imported a GPU frame"
            assert any("Wayland physical present" in line and "displayed=True" in line
                       for line in engine.splitlines()), f"{stage} never presented a GPU frame"
    print(f"PASS Wayland/{args.graphics} checkpoint and restore")


if __name__ == "__main__":
    main()
