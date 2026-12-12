#!/usr/bin/env python3
"""Save a booted ARM64 Android guest and verify SurfaceFlinger in a second host process."""

import argparse
import base64
from dataclasses import dataclass
import errno
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import tarfile
import time
import zlib

OBSERVER = Path(__file__).with_name("checkpoint-observer.sh")
MARKER = b"PODISH_ANDROID_CHECKPOINT "
RETRYABLE_CAPTURE = ("wait has already completed", "checkpoint timers are not quiescent",
                     "scheduler has queued work", "a checkpoint timer is due", "unsupported active wait",
                     "wayland daemon has pending dispatch or display ingress")
INIT_SERVICE = b"""on property:init.svc.surfaceflinger=running
    start podish-checkpoint-acceptance

service podish-checkpoint-acceptance /system/bin/sh /system/etc/podish-checkpoint-observer.sh
    disabled
    oneshot
    user root
    group root graphics shell log
"""


@dataclass(frozen=True)
class Observation:
    compositor_pid: int
    settings_pid: int
    activity: str
    png: bytes
    graphics: str | None = None
    vcpus: int | None = None


def prepare_image(fixture, destination, active_graphics_only=False):
    metadata = json.loads((fixture / "image.json").read_text())
    destination.mkdir()
    for layer in metadata["Layers"]:
        for key in ("BlobPath", "IndexPath"):
            source = fixture / layer[key]
            relative = source.relative_to(fixture)
            if ".." in relative.parts:
                raise ValueError(f"Layer path is outside the image store: {layer[key]}")
            original = source.resolve(strict=key == "BlobPath")
            target = destination / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            if original.is_file() and not target.exists():
                try:
                    os.link(original, target)
                except OSError as error:
                    if error.errno != errno.EXDEV:
                        raise
                    shutil.copy2(original, target)
            layer[key] = str(relative)

    probe_layer = destination / "blobs" / "podish-checkpoint-observer.tar"
    probe_layer.parent.mkdir(exist_ok=True)
    init_service = INIT_SERVICE
    if active_graphics_only:
        init_service += b"    setenv PODISH_CHECKPOINT_ACTIVE_GRAPHICS_ONLY 1\n"
    with tarfile.open(probe_layer, "x") as tar:
        for name, data in (
            ("system/etc/init/podish-checkpoint-acceptance.rc", init_service),
            ("system/etc/podish-checkpoint-observer.sh", OBSERVER.read_bytes()),
        ):
            entry = tarfile.TarInfo(name)
            entry.mode = 0o644
            entry.size = len(data)
            tar.addfile(entry, io.BytesIO(data))
    digest = hashlib.sha256(probe_layer.read_bytes()).hexdigest()
    metadata["Layers"].append({
        "Digest": f"sha256:{digest}",
        "MediaType": "application/vnd.oci.image.layer.v1.tar",
        "Size": probe_layer.stat().st_size,
        "BlobPath": str(probe_layer.relative_to(destination)),
        "IndexPath": "indexes/podish-checkpoint-observer.index.json",
    })
    old_digest = metadata["ManifestDigest"]
    metadata["ManifestDigest"] = "sha256:" + hashlib.sha256(f"{old_digest}\n{digest}".encode()).hexdigest()
    metadata["StoreDirectory"] = "."
    (destination / "image.json").write_text(json.dumps(metadata, indent=2) + "\n")


class ObservationReader:
    def __init__(self, engine_log, phase):
        self.engine_log = engine_log
        self.phase = phase
        self.offset = 0
        self.chunks = {}
        self.activity = None
        self.graphics = None
        self.vcpus = None
        self.saw_gpu_import = False
        self.saw_physical_presentation = False

    def read(self):
        if not self.engine_log.is_file():
            return None
        with self.engine_log.open("rb") as stream:
            stream.seek(self.offset)
            for line in stream:
                if not line.endswith(b"\n"):
                    break
                self.offset += len(line)
                if b"Composited a Wayland GPU buffer" in line:
                    self.saw_gpu_import = True
                if b"Wayland physical present" in line and b"displayed=True" in line:
                    self.saw_physical_presentation = True
                prefix, separator, record = line.partition(MARKER)
                if not separator or b"[guest kmsg]" not in prefix:
                    continue
                phase, field, value = record.decode().strip().split(" ", 2)
                if phase != self.phase:
                    continue
                if field == "activity":
                    component = re.search(r"\bcom\.android\.settings/[^\s}]+", value)
                    self.activity = component.group() if component else None
                    self.chunks.clear()
                elif field == "graphics":
                    self.graphics = value
                elif field == "vcpus":
                    self.vcpus = int(value)
                elif field == "png-indexed":
                    index_string, chunk = value.split(" ", 1)
                    index = int(index_string)
                    if index < 0 or index > 65535 or self.chunks.get(index, chunk) != chunk:
                        raise AssertionError(f"Invalid {phase} screenshot chunk index {index}")
                    self.chunks[index] = chunk
                elif field == "pids":
                    compositor_pid, settings_pid = map(int, value.split())
                    if not self.activity or compositor_pid <= 0 or settings_pid <= 0:
                        raise AssertionError(f"Incomplete {phase} activity and process sample")
                    if self.chunks.keys() != set(range(len(self.chunks))):
                        raise AssertionError(f"Missing {phase} screenshot chunks")
                    png = base64.b64decode("".join(self.chunks[index] for index in range(len(self.chunks))),
                                           validate=True)
                    return Observation(compositor_pid, settings_pid, self.activity, png, self.graphics, self.vcpus)
        return None


def dimensions(png):
    if not (png.startswith(b"\x89PNG\r\n\x1a\n\0\0\0\rIHDR")
            and png[-12:-4] == b"\0\0\0\0IEND"):
        raise AssertionError("SurfaceFlinger did not return a complete PNG")
    width, height = struct.unpack_from(">II", png, 16)
    if width == 0 or height == 0:
        raise AssertionError("SurfaceFlinger returned an empty screenshot")
    return width, height


def visible_frame(png):
    width, height = dimensions(png)
    color_channels = {2: 3, 6: 4}.get(png[25])
    if png[24] != 8 or png[26:29] != b"\0\0\0" or color_channels is None:
        raise AssertionError("Unexpected screenshot PNG format")
    cursor = 8
    compressed = bytearray()
    while cursor + 12 <= len(png):
        length, kind = struct.unpack_from(">I4s", png, cursor)
        if length > len(png) - cursor - 12:
            raise AssertionError("Truncated screenshot PNG chunk")
        if kind == b"IDAT":
            compressed.extend(png[cursor + 8:cursor + 8 + length])
        cursor += length + 12
    filtered = zlib.decompress(compressed)
    stride = 1 + width * color_channels
    if len(filtered) != stride * height:
        raise AssertionError("Invalid screenshot PNG pixel data")
    previous = bytearray(stride - 1)
    content_colors = bytearray()
    for y, start in enumerate(range(0, len(filtered), stride)):
        filter_type = filtered[start]
        row = bytearray(filtered[start + 1:start + stride])
        if filter_type not in range(5):
            raise AssertionError("Invalid screenshot PNG filter")
        if filter_type != 0:
            for index in range(len(row)):
                left = upper_left = 0
                if index >= color_channels:
                    left = row[index - color_channels]
                    upper_left = previous[index - color_channels]
                above = previous[index]
                if filter_type == 1:
                    prediction = left
                elif filter_type == 2:
                    prediction = above
                elif filter_type == 3:
                    prediction = (left + above) // 2
                else:
                    distances = (abs(above - upper_left), abs(left - upper_left),
                                 abs(left + above - 2 * upper_left))
                    prediction = (left, above, upper_left)[distances.index(min(distances))]
                row[index] = (row[index] + prediction) & 255
        if height // 10 <= y < height - height // 10:
            rgb = bytearray(width * 3)
            for channel in range(3):
                rgb[channel::3] = row[channel::color_channels]
            content_colors.extend(rgb)
        previous = row
    if not any(content_colors):
        raise AssertionError("SurfaceFlinger screenshot content is black")
    return (width, height), hashlib.sha256(content_colors).hexdigest()


def run_stage(cli, output, phase, arguments, timeout, publish=None, env=None, require_gpu_frame=False,
              retry_guest_capture=False):
    engine_log = output / f"{phase}.engine.log"
    console_log = output / f"{phase}.console.log"
    observations = ObservationReader(engine_log, phase)
    sample = None
    with console_log.open("w") as console, subprocess.Popen(
        [*cli, "--log-level", "debug" if require_gpu_frame else "info", "--log-file", str(engine_log), *arguments],
        cwd=output, stdout=console, stderr=subprocess.STDOUT, env=env,
    ) as guest:
        try:
            deadline = time.monotonic() + timeout
            while time.monotonic() < deadline:
                status = guest.poll()
                if publish is not None and status == 75 and publish.is_file():
                    return observations.read()
                if status is not None:
                    raise AssertionError(f"{phase} exited with status {status}; see {console_log}")
                if publish is not None:
                    failures = [line for line in console_log.read_text(errors="replace").lower().splitlines()
                                if "checkpoint failed" in line]
                    retryable = retry_guest_capture and len(failures) < 3 and all(
                        any(remark in line for remark in RETRYABLE_CAPTURE) or
                        ("private network socket has unsupported state" in line and
                         re.search(r"peer=\S+:123\s", line) and "wait_registrations=1" in line)
                        for line in failures)
                    if failures and not retryable:
                        sample = observations.read()
                        if sample is not None and sample.png:
                            (output / f"{phase}.png").write_bytes(sample.png)
                        raise AssertionError(f"Android checkpoint rejected; see {console_log}")
                if publish is None:
                    sample = observations.read() or sample
                    gpu_frame = observations.saw_gpu_import and observations.saw_physical_presentation
                    if sample is not None and (not require_gpu_frame or gpu_frame):
                        return sample
                time.sleep(0.25)
            raise TimeoutError(f"Timed out waiting for {phase}; see {engine_log}")
        finally:
            if guest.poll() is None:
                guest.terminate()
                try:
                    guest.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    guest.kill()
                    guest.wait()


def validate_renderer(observation, env, vulkan_driver):
    if not observation.graphics or not observation.graphics.startswith("podish_host "):
        raise AssertionError("Missing SurfaceFlinger host GLES renderer evidence")
    if env.get("PODISH_HOST_GL_BACKEND") == "zink" and "zink" not in observation.graphics.lower():
        raise AssertionError("SurfaceFlinger did not report the selected Host Zink renderer")
    if vulkan_driver and observation.graphics.split()[1] != "podish-direct":
        raise AssertionError("Android did not select the direct Vulkan HAL")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", required=True, type=Path, help="prepared Native ARM64 OCI image")
    parser.add_argument("--output", required=True, type=Path, help="new output directory")
    parser.add_argument("--timeout", type=float, default=300)
    parser.add_argument("--vcpus", type=int, default=1, help="source guest vCPU count")
    parser.add_argument("--restore-vcpus", type=int, help="destination vCPU count, defaults to the source count")
    parser.add_argument("--source-cpu-opt", action="append", default=[], metavar="NAME=VALUE")
    parser.add_argument("--restore-cpu-opt", action="append", default=[], metavar="NAME=VALUE")
    parser.add_argument("--prepare-only", action="store_true", help="create the instrumented image without booting")
    parser.add_argument("--early-boot", action="store_true", help="save init early and verify Android completes boot after restore")
    parser.add_argument("--compositor", type=Path, help="select the native Wayland compositor and Android Host GL profile")
    parser.add_argument("--vulkan-driver", type=Path, help="also install the direct Vulkan bridge using this host ICD")
    parser.add_argument("--active-graphics-only", action="store_true",
                        help="require a live host renderer and Settings layer without calling Android screencap")
    parser.add_argument("cli", nargs=argparse.REMAINDER, help="Podish CLI executable and arguments after --")
    args = parser.parse_args()
    restore_vcpus = args.vcpus if args.restore_vcpus is None else args.restore_vcpus
    if not (1 <= args.vcpus <= 64 and 1 <= restore_vcpus <= 64):
        parser.error("--vcpus and --restore-vcpus must be between 1 and 64")
    cli = args.cli[1:] if args.cli and args.cli[0] == "--" else args.cli
    if not args.prepare_only and not cli:
        parser.error("pass the Podish CLI invocation after --")
    if args.vulkan_driver and not args.compositor:
        parser.error("the Android hardware profile requires --compositor with --vulkan-driver")
    if args.active_graphics_only and not args.compositor:
        parser.error("--active-graphics-only requires --compositor")
    output = args.output.resolve()
    output.mkdir(parents=True)
    image = output / "image"
    prepare_image(args.image.resolve(), image, args.active_graphics_only)
    if args.prepare_only:
        return
    cli = [str(Path(part).resolve()) if Path(part).is_file() else part for part in cli]
    cli = [*cli, "--root", str(output / "store")]
    checkpoint = output / "android.checkpoint"
    run = ["run", "--rm", "--platform", "linux/arm64", "--android-binder", "--network", "private",
           "--fs-backend", "overlay-tmpfs", "--memory", "1536M"]
    env = os.environ.copy()
    boot = [str(image), "/init", "androidboot.hardware=redroid", "androidboot.podish=1",
            "androidboot.use_memfd=1", "androidboot.redroid_gpu_mode=guest",
            "androidboot.redroid_width=540", "androidboot.redroid_height=960", "androidboot.redroid_fps=15"]
    if args.compositor:
        run.extend(["--gles", "--wayland-server", "--wayland-desktop-size", "540x960",
                    "--compositor", str(args.compositor.resolve(strict=True))])
        boot.extend(["androidboot.podish_wayland=1", "androidboot.podish_host_gl=1"])
    else:
        boot.append("androidboot.podish_wayland=0")
    if args.vulkan_driver:
        env["PODISH_KOSMICKRISP_LIBRARY"] = str(args.vulkan_driver.resolve(strict=True))
        env["PODISH_DIRECT_VULKAN_HAL"] = "1"
        env["PODISH_DIRECT_VULKAN_NATIVE_BUFFER"] = "1"
        boot.append("androidboot.podish_direct_vulkan=1")
    save = [*run, "--vcpus", str(args.vcpus), *(f"-XX:{option}" for option in args.source_cpu_opt),
            "--checkpoint-file", str(checkpoint)]
    restore = [*run, "--vcpus", str(restore_vcpus), *(f"-XX:{option}" for option in args.restore_cpu_opt),
               "--restore-checkpoint", str(checkpoint), str(image)]
    if args.early_boot:
        run_stage(cli, output, "source", [*save, "--checkpoint-after", "0.05", *boot], args.timeout, checkpoint, env)
        before = None
    else:
        before = run_stage(cli, output, "before", [*save, *boot], args.timeout, checkpoint, env,
                           retry_guest_capture=True)
        if before is None:
            raise AssertionError("Android saved without the pre-checkpoint SurfaceFlinger sample")
        if before.vcpus != args.vcpus:
            raise AssertionError(f"Source Android reports {before.vcpus} vCPUs, expected {args.vcpus}")
    with checkpoint.open("rb") as stream:
        if args.vcpus > 1:
            expected_headers = (b"PODISHCP\x07",)
        else:
            expected_headers = (b"PODISHCP\x06",) if args.compositor else (b"PODISHCP\x04", b"PODISHCP\x05")
        if stream.read(9) not in expected_headers:
            raise AssertionError("Expected a private Android process-graph checkpoint")
        if args.vcpus > 1 and int.from_bytes(stream.read(4), "little") != args.vcpus:
            raise AssertionError("Checkpoint header has the wrong vCPU count")
    if args.early_boot:
        restored = run_stage(cli, output, "before", restore, args.timeout, env=env,
                             require_gpu_frame=bool(args.compositor))
        if restored.vcpus != restore_vcpus:
            raise AssertionError(f"Restored Android reports {restored.vcpus} vCPUs, expected {restore_vcpus}")
        if args.compositor:
            validate_renderer(restored, env, args.vulkan_driver)
            print(f"SurfaceFlinger renderer after early-boot restore {restored.graphics}")
        if args.active_graphics_only:
            print(f"ANDROID_EARLY_BOOT_GRAPHICS_RESTORE_PASS pid={restored.compositor_pid} "
                  f"settings_pid={restored.settings_pid} image={checkpoint}")
            return
        (output / "restored.png").write_bytes(restored.png)
        (width, height), _ = visible_frame(restored.png)
        print(f"ANDROID_EARLY_BOOT_RESTORE_PASS pid={restored.compositor_pid} "
              f"settings_pid={restored.settings_pid} display={width}x{height} image={checkpoint}")
        return
    after = run_stage(cli, output, "after", restore, args.timeout, env=env, require_gpu_frame=bool(args.compositor))
    if after.vcpus != restore_vcpus:
        raise AssertionError(f"Restored Android reports {after.vcpus} vCPUs, expected {restore_vcpus}")
    if before.compositor_pid != after.compositor_pid or before.settings_pid != after.settings_pid:
        raise AssertionError("SurfaceFlinger or Settings PID changed across restore")
    if before.activity == after.activity:
        raise AssertionError("The new Settings activity did not resume after Android restore")
    if args.compositor:
        for observation in (before, after):
            validate_renderer(observation, env, args.vulkan_driver)
        print(f"SurfaceFlinger renderer before restore {before.graphics}")
        print(f"SurfaceFlinger renderer after restore {after.graphics}")
    if args.active_graphics_only:
        print(f"ANDROID_ACTIVE_GRAPHICS_RESTORE_PASS pid={after.compositor_pid} "
              f"settings_pid={after.settings_pid} image={checkpoint}")
        return
    (output / "before.png").write_bytes(before.png)
    (output / "after.png").write_bytes(after.png)
    before_size, before_colors = visible_frame(before.png)
    after_size, after_colors = visible_frame(after.png)
    if before_size != after_size:
        raise AssertionError("SurfaceFlinger display dimensions changed across restore")
    if before_colors == after_colors:
        raise AssertionError("The new Settings scene did not appear after Android restore")
    print(f"ANDROID_SURFACEFLINGER_RESTORE_PASS pid={after.compositor_pid} "
          f"settings_pid={after.settings_pid} image={checkpoint}")


if __name__ == "__main__":
    main()
