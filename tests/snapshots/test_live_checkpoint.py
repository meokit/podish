#!/usr/bin/env python3
"""Checkpoint a running Linux ELF and resume it in a new Podish host process."""
import argparse
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import tarfile
import tempfile
import time

SOURCE = Path(__file__).with_name("live-guest.c")
ARCHITECTURES = {
    "aarch64": ("aarch64-linux-gnu", "aarch64linux"),
    "i386": ("i386-linux-gnu", "elf_i386"),
}
STANDARD_CASES = ("same", "moved", "lost", "replacement", "ghost", "pending", "anonymous-ipc", "descriptor-epoll",
                  "connected-socket", "shared-memfd", "forked-graph", "unreaped-child", "oci-overlay", "oci-shared-futex", "exec-replaced",
                  "kernel-sleep", "futex-timeout", "clock-epoch", "proc-stat", "trigger", "quick-trigger",
                  "nonroot", "unsupported", "overwrite", "writable-tmpfs",
                  "hostfs-writeback", "hostfs-writeback-lost", "cow-quota")
SMP_CASES = {
    "smp-guest-trigger": (4, 4, True, None, None),
    "smp-host-timer": (4, 4, False, None, None),
    "smp-shrink": (4, 1, True, "off", None),
    "smp-grow": (1, 4, False, None, "off"),
    "smp-jit-to-interpreter": (4, 2, True, "exact", "off"),
    "smp-interpreter-to-jit": (1, 4, True, "off", "exact"),
}
GUEST_SUCCESS = 42
CHECKPOINT_SAVED = 75
TIMEOUT_SECONDS = 20


def build_guest(work, architecture, vulkan_headers=None):
    triple, emulation = ARCHITECTURES[architecture]
    obj = work / (architecture + ".o")
    binary = work / architecture
    vulkan = ["-DSNAPSHOT_VULKAN", "-I", str(vulkan_headers)] if vulkan_headers else []
    target_options = ["-mno-outline-atomics"] if architecture == "aarch64" else []
    subprocess.run([
        os.environ.get("CLANG", "clang"), f"--target={triple}", "-O1", *target_options, *vulkan,
        "-Wall", "-Wextra", "-Werror", "-ffreestanding", "-fno-builtin", "-fno-stack-protector", "-fno-pic",
        "-fomit-frame-pointer", "-c", str(SOURCE), "-o", str(obj),
    ], check=True, timeout=TIMEOUT_SECONDS)
    subprocess.run([
        os.environ.get("LD_LLD", "ld.lld"), "-m", emulation, "-e", "_start",
        str(obj), "-o", str(binary),
    ], check=True, timeout=TIMEOUT_SECONDS)
    return binary


def wait_until(test, process, label):
    deadline = time.monotonic() + TIMEOUT_SECONDS
    while not test():
        if process.poll() is not None:
            raise AssertionError(f"source exited with {process.returncode} before {label}")
        if time.monotonic() >= deadline:
            raise TimeoutError(f"timed out waiting for {label}")
        time.sleep(0.02)


def assert_status(result, expected, label):
    if result.returncode != expected:
        raise AssertionError(
            f"{label} exited with {result.returncode}, expected {expected}\n"
            f"{result.stdout}\n{result.stderr}"
        )


def prepare_cpu_files(root, cpu_count):
    cpu = root / "sys/devices/system/cpu"
    cpu.mkdir(parents=True, exist_ok=True)
    (cpu / "online").write_text("0\n" if cpu_count == 1 else f"0-{cpu_count - 1}\n")
    for index in range(4):
        directory = cpu / f"cpu{index}"
        if index < cpu_count:
            topology = directory / "topology"
            topology.mkdir(parents=True, exist_ok=True)
            (topology / "core_id").write_text(f"{index}\n")
        elif directory.exists():
            shutil.rmtree(directory)


def run_case(work, cli, guest, mode, vulkan_driver=None):
    case = work / f"{guest.name}-{mode}"
    root = case / "root"
    root.mkdir(parents=True)
    (root / "work").mkdir()
    shutil.copy2(guest, root / "probe")
    (root / "payload").write_bytes(b"abcdef" + b"p" * (8192 - 6))
    image = case / "guest.checkpoint"
    if mode == "overwrite":
        image.write_bytes(b"previous checkpoint")
    log = case / "source.log"
    run = [*cli, "--root", str(case / "store"), "run", "--rm", "--rootfs", str(root)]
    smp = SMP_CASES.get(mode)
    if mode == "cow-quota":
        run.extend(("--memory", "32M"))
    if mode == "egl":
        run.append("--gles")
    if mode in ("binder-idle", "dma-heap", "boottime-alarm"):
        run.append("--android-binder")
    env = os.environ.copy()
    if mode == "vulkan":
        env["PODISH_KOSMICKRISP_LIBRARY"] = str(vulkan_driver.resolve())
    clock_cases = ("clock-epoch", "boottime-alarm")
    guest_triggers = ("trigger", "nonroot", "quick-trigger", "forked-graph", "unreaped-child",
                      "exec-replaced", "proc-stat", *clock_cases)
    delay = [] if mode in guest_triggers else ["--checkpoint-after", "1.0"]
    guest_mode = {"forked-graph": "z", "unreaped-child": "x", "dma-heap": "j",
                  "exec-replaced": "i", "clock-epoch": "m", "boottime-alarm": "2", "proc-stat": "3",
                  "hostfs-writeback": "4", "hostfs-writeback-lost": "5", "cow-quota": "6"}.get(mode, mode)
    source_run = run
    restore_run = run
    if smp:
        from_cpus, to_cpus, guest_trigger, from_jit, to_jit = smp
        prepare_cpu_files(root, from_cpus)
        source_run = [*run, "--vcpus", str(from_cpus)]
        restore_run = [*run, "--vcpus", str(to_cpus)]
        if from_jit:
            source_run.append(f"-XX:JitMode={from_jit}")
        if to_jit:
            restore_run.extend(("--cpu-opt", f"JitMode={to_jit}"))
        if guest_trigger:
            delay = []
        guest_mode = f"{'7' if guest_trigger else '8'}{from_cpus}{to_cpus}"
    with log.open("w+") as output:
        src = subprocess.Popen([
            *source_run, "--checkpoint-file", str(image), *delay, "/probe", guest_mode,
        ], stdout=output, stderr=output, text=True, env=env, cwd=case)
        try:
            wait_until((root / "ready").exists, src, "guest readiness")
            if mode == "nonroot":
                (root / "go").touch()
                expected = GUEST_SUCCESS
            elif mode in ("unsupported", "overwrite", "writable-tmpfs"):
                wait_until(
                    lambda: "checkpoint failed" in log.read_text(errors="replace").lower(),
                    src, "checkpoint rejection",
                )
                (root / "go").touch()
                expected = GUEST_SUCCESS
            else:
                wait_until(
                    lambda: image.exists() or "checkpoint failed" in log.read_text(errors="replace").lower(),
                    src, "checkpoint publication",
                )
                if not image.exists():
                    raise AssertionError("checkpoint request failed")
                expected = CHECKPOINT_SAVED
            status = src.wait(TIMEOUT_SECONDS)
            if status != expected:
                raise AssertionError(f"source exited with {status}, expected {expected}")
        except (AssertionError, TimeoutError, subprocess.TimeoutExpired) as error:
            raise AssertionError(f"{mode}: {error}\n{log.read_text(errors='replace')}") from error
        finally:
            if src.poll() is None:
                src.kill()
                src.wait(TIMEOUT_SECONDS)

    if mode in ("unsupported", "overwrite", "writable-tmpfs", "nonroot"):
        if mode != "overwrite":
            assert not image.exists(), "unsupported state published a snapshot"
        else:
            assert image.read_bytes() == b"previous checkpoint"
        assert not tuple(case.glob(".podish-checkpoint-*.tmp")), "unpublished snapshot left behind"
        return
    assert image.is_file() and image.stat().st_size != 0, "checkpoint is missing or empty"
    assert stat.S_IMODE(image.stat().st_mode) == 0o600, "checkpoint must be readable only by its owner"
    if smp:
        raw = image.read_bytes()
        if from_cpus > 1:
            assert raw.startswith(b"PODISHCP\x07"), "expected a topology-aware checkpoint"
            assert int.from_bytes(raw[9:13], "little") == from_cpus, "expected the saved vCPU count"
        else:
            assert raw.startswith(b"PODISHCP\x03"), "expected a legacy single-vCPU process graph"
        assert raw.count(b'"Kind":"futex"') == 1, "expected one parked futex waiter"
        payload_start = raw.index(b'{"Version":')
        state = json.loads(raw[payload_start:])
        if from_cpus > 1:
            last_cpus = []
            for process in state["Processes"]:
                last_cpus.append(process["State"]["Task"].get("LastVirtualCpu", 0))
                last_cpus.extend(thread["Task"].get("LastVirtualCpu", 0) for thread in process["Threads"])
            assert max(last_cpus) >= (to_cpus if to_cpus < from_cpus else 1), last_cpus
        if to_cpus != from_cpus:
            prepare_cpu_files(root, to_cpus)
        if mode == "smp-shrink":
            state["Processes"][0]["State"]["Task"]["LastVirtualCpu"] = from_cpus
            corrupt = case / "invalid-cpu.checkpoint"
            corrupt.write_bytes(raw[:payload_start] + json.dumps(state, separators=(",", ":")).encode())
            invalid = subprocess.run([*restore_run, "--restore-checkpoint", str(corrupt)], capture_output=True,
                                     text=True, timeout=TIMEOUT_SECONDS, env=env, cwd=case)
            assert invalid.returncode not in (0, GUEST_SUCCESS, CHECKPOINT_SAVED)
            assert "Invalid checkpoint task CPU index" in invalid.stdout + invalid.stderr
    if mode in ("forked-graph", "unreaped-child", "cow-quota", *clock_cases):
        with image.open("rb") as stream:
            assert stream.read(9) == b"PODISHCP\x03", "expected a process graph checkpoint"

    if mode in ("hostfs-writeback", "hostfs-writeback-lost", "cow-quota"):
        raw = image.read_bytes()
        payload_start = b'{"Version":' if mode == "cow-quota" else b'{"Parked":'
        state = json.loads(raw[raw.index(payload_start):])
        if mode == "cow-quota":
            engines = [process["State"]["Engine"] for process in state["Processes"]]
            pages = [[page for mapping in engine["Mappings"] for page in mapping["Pages"]] for engine in engines]
            referenced = [{page["BackingId"] for page in process if "BackingId" in page} for process in pages]
            assert len(referenced[0] & referenced[1]) >= 4608, "fork-shared pages lack common backing IDs"
            assert all(sum(page.get("Zero", False) for page in process) >= 2048 for process in pages)
            assert len(state["Files"]["PrivatePages"]) < 4700, "checkpoint repeated shared page payloads"
        else:
            assert (root / "payload").read_bytes()[4096 + 17] == ord("D"), "dirty shared bytes were not written back"
            mappings = state["Engine"]["Mappings"]
            shared = [mapping for mapping in mappings if mapping["Flags"] & 1]
            assert shared and all(not mapping["Pages"] for mapping in shared), "checkpoint copied shared file pages"
            assert any(page.get("Zero", False) for mapping in mappings for page in mapping["Pages"])

    if mode == "binder-idle":
        invalid = subprocess.run([*run[:-1], "--restore-checkpoint", str(image)], capture_output=True,
                                 text=True, timeout=TIMEOUT_SECONDS, cwd=case)
        assert invalid.returncode not in (0, GUEST_SUCCESS, CHECKPOINT_SAVED)
        assert "Android configuration differs" in invalid.stderr + invalid.stdout

    if mode == "moved":
        (root / "payload").rename(root / "renamed")
    elif mode in ("lost", "hostfs-writeback-lost"):
        (root / "payload").unlink()
    elif mode == "replacement":
        (root / "payload").rename(case / "original-outside-root")
        (root / "payload").write_bytes(b"replacement")
    if mode == "ghost":
        repeat = case / "guest-repeat.checkpoint"
        second = subprocess.run([
            *run, "--restore-checkpoint", str(image), "--checkpoint-file", str(repeat),
            "--checkpoint-after", "0.5",
        ], capture_output=True, text=True, timeout=TIMEOUT_SECONDS, env=env, cwd=case)
        assert_status(second, CHECKPOINT_SAVED, f"{guest.name}/ghost recheckpoint")
        image = repeat
    if mode in clock_cases:
        time.sleep(3)
    (root / "go").touch()

    result = subprocess.run([
        *restore_run, "--restore-checkpoint", str(image),
    ], capture_output=True, text=True, timeout=TIMEOUT_SECONDS, env=env, cwd=case)
    assert_status(result, GUEST_SUCCESS, f"{guest.name}/{mode} restore")
    assert "guest resumed" in result.stdout
    if mode == "replacement":
        assert (root / "payload").read_bytes() == b"replacement"
    if mode == "same":
        corrupt = case / "truncated.checkpoint"
        raw = image.read_bytes()
        corrupt.write_bytes(raw[:len(raw) // 2])
        invalid = subprocess.run([*run, "--restore-checkpoint", str(corrupt)],
                                 capture_output=True, text=True, timeout=TIMEOUT_SECONDS, cwd=case)
        assert invalid.returncode not in (0, GUEST_SUCCESS, CHECKPOINT_SAVED)
        assert "guest resumed" not in invalid.stdout


def run_overlay_case(work, cli, guest, private_android=False, shared_futex=False):
    case = work / f"{guest.name}-oci-{'shared-futex' if shared_futex else 'android-private' if private_android else 'overlay'}"
    root = case / "root"
    root.mkdir(parents=True)
    shutil.copy2(guest, root / "probe")
    (root / "lower").write_bytes(b"lower")
    (root / "payload").write_bytes(b"abcdef")
    (root / "removed").write_bytes(b"whiteout")
    archive = case / "root.tar"
    with tarfile.open(archive, "w") as tar:
        for child in sorted(root.iterdir()):
            tar.add(child, arcname=child.name)
    cli = [*cli, "--root", str(case / "store")]
    name = "localhost/checkpoint-overlay:latest"
    result = subprocess.run([*cli, "import", str(archive), name], capture_output=True, text=True,
                            timeout=TIMEOUT_SECONDS, cwd=case)
    assert_status(result, 0, f"{guest.name}/oci import")
    image = case / "guest.checkpoint"
    run = [*cli, "run", "--rm", "--fs-backend", "overlay-tmpfs"]
    if private_android:
        run.extend(["--android-binder", "--network", "private"])
    saved = subprocess.run([*run, "--checkpoint-file", str(image), name, "/probe", "F" if shared_futex else "y"],
                           capture_output=True, text=True, timeout=TIMEOUT_SECONDS, cwd=case)
    assert_status(saved, CHECKPOINT_SAVED, f"{guest.name}/oci save")
    assert image.exists(), "OCI checkpoint is missing"
    if shared_futex:
        payload = image.read_bytes()
        assert payload.count(b'"Kind":"futex"') == 1, "expected one parked futex waiter in checkpoint"
        assert b'"Kind":"shared"' in payload, "expected a shared futex key in checkpoint"
    if private_android:
        with image.open("rb") as stream:
            assert stream.read(9) in (b"PODISHCP\x04", b"PODISHCP\x05"), "expected an Android private-network image"
        wrong_network = subprocess.run([
            *run[:-2], "--restore-checkpoint", str(image), name,
        ], capture_output=True, text=True, timeout=TIMEOUT_SECONDS, cwd=case)
        assert wrong_network.returncode != GUEST_SUCCESS
        assert "Android configuration differs" in wrong_network.stderr + wrong_network.stdout
    restored = subprocess.run([*run, "--restore-checkpoint", str(image), name],
                              capture_output=True, text=True, timeout=TIMEOUT_SECONDS, cwd=case)
    assert_status(restored, GUEST_SUCCESS, f"{guest.name}/oci restore")
    assert "guest resumed" in restored.stdout
    blob, = case.glob("store/oci/images/*/blobs/*.tar")
    with tarfile.open(blob) as contents:
        offset = contents.getmember("lower").offset_data
    with blob.open("r+b") as content:
        content.seek(offset)
        content.write(b"X")
    changed = subprocess.run([*run, "--restore-checkpoint", str(image), name],
                             capture_output=True, text=True, timeout=TIMEOUT_SECONDS, cwd=case)
    assert changed.returncode not in (0, GUEST_SUCCESS, CHECKPOINT_SAVED)
    assert "Overlay lower image differs from checkpoint" in changed.stderr + changed.stdout


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--arch", choices=ARCHITECTURES, action="append")
    parser.add_argument("--case", choices=(*STANDARD_CASES, *SMP_CASES, "binder-idle", "dma-heap", "boottime-alarm",
                                           "oci-android-private", "egl", "vulkan"), action="append")
    parser.add_argument("--egl", action="store_true", help="exercise a real headless ANGLE context on AArch64")
    parser.add_argument("--vulkan-driver", type=Path, help="exercise an actual KosmicKrisp ICD on AArch64")
    parser.add_argument("--vulkan-headers", type=Path, help="include directory holding vulkan/vulkan_core.h")
    parser.add_argument("cli", nargs=argparse.REMAINDER, help="CLI executable and optional host args after --")
    args = parser.parse_args()
    cli = args.cli[1:] if args.cli and args.cli[0] == "--" else args.cli
    if (args.vulkan_driver is None) != (args.vulkan_headers is None):
        parser.error("--vulkan-driver and --vulkan-headers are required together")
    if not cli:
        parser.error("pass the CLI invocation after --")
    cli = [str(Path(part).resolve()) if Path(part).is_file() else part for part in cli]
    with tempfile.TemporaryDirectory(prefix="podish-live-checkpoint-") as directory:
        work = Path(directory)
        for architecture in args.arch or ARCHITECTURES:
            headers = args.vulkan_headers if architecture == "aarch64" else None
            guest = build_guest(work, architecture, headers)
            modes = list(STANDARD_CASES)
            if args.case:
                modes.extend(SMP_CASES)
            if architecture == "aarch64":
                modes.extend(("binder-idle", "dma-heap", "boottime-alarm", "oci-android-private"))
            if args.egl and architecture == "aarch64":
                modes.append("egl")
            if headers:
                modes.append("vulkan")
            for mode in modes:
                if args.case and mode not in args.case:
                    continue
                if mode in ("oci-overlay", "oci-android-private"):
                    run_overlay_case(work, cli, guest, private_android=mode == "oci-android-private")
                else:
                    run_case(work, cli, guest, mode, args.vulkan_driver)
                print(f"PASS {architecture}/{mode}", flush=True)


if __name__ == "__main__":
    main()
