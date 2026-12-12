#!/usr/bin/env python3
"""Compare clean guest GCC builds with one and four Make jobs."""

import argparse
import hashlib
import os
from pathlib import Path
import re
import runpy
import shutil
from statistics import median
import subprocess
import tempfile
import time


ZLIB_SHA256 = "9a93b2b7dfdac77ceba5a558a580e74667dd6fede4585b91eefb60f03b72df23"
TIMING = """
export LC_ALL=C
make() {
    local TIMEFORMAT='make-time=%3R %3U %3S'
    time command make "$@"
}
"""
ZLIB_SETUP = """
set -eu
work=$(mktemp -d)
cd "$work"
tar -xzf /benchmark/zlib-1.3.1.tar.gz
cd zlib-1.3.1
CC="$2" CFLAGS="$3" ./configure --static
"""
ZLIB = ZLIB_SETUP + """
make -j"$1" libz.a
sha256sum libz.a
command make -j1 test
"""
ZLIB_DEFLATE = ZLIB_SETUP + """
test ! -e deflate.o
make -j1 deflate.o
sha256sum deflate.o
"""


if os.name == "nt":
    import ctypes
    from ctypes import wintypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    get_process_times = kernel32.GetProcessTimes
    file_time_pointer = ctypes.POINTER(wintypes.FILETIME)
    get_process_times.argtypes = [wintypes.HANDLE] + [file_time_pointer] * 4
    get_process_times.restype = wintypes.BOOL

    def host_cpu_start():
        return None

    def host_cpu_finish(process, _):
        times = [wintypes.FILETIME() for _ in range(4)]
        if not get_process_times(int(process._handle), *(ctypes.byref(value) for value in times)):
            raise ctypes.WinError(ctypes.get_last_error())
        kernel, user = times[2:]
        return sum((value.dwHighDateTime << 32) + value.dwLowDateTime for value in (kernel, user)) / 10**7
else:
    import resource

    def host_cpu_start():
        usage = resource.getrusage(resource.RUSAGE_CHILDREN)
        return usage.ru_utime + usage.ru_stime

    def host_cpu_finish(_, before):
        return host_cpu_start() - before


def run(cli, args, script, mounts, vcpus, jobs, artifact):
    env = os.environ.copy()
    env.pop("FIBERCPU_ARM_JIT_TRACE", None)
    if args.rootfs:
        source_arguments = ["--rootfs", str(args.rootfs)]
        image = []
        script = """
tmp_base=$(mktemp -d)
trap 'rm -rf -- "$tmp_base"' EXIT
export TMPDIR="$tmp_base"
""" + script
    else:
        source_arguments = ["--fs-backend", "overlay-tmpfs"]
        if args.platform != "auto":
            source_arguments += ["--platform", args.platform]
        image = [args.gcc_image]
    command = cli + [
        "run", "--rm", "--log-driver", "none", *source_arguments, "--vcpus", str(vcpus),
        f"-XX:JitMode={args.jit_mode}", *mounts,
        *image, "--", "/bin/bash", "-ec", TIMING + script,
        "make-benchmark", str(jobs), args.gcc, args.cflags,
    ]
    before = host_cpu_start()
    started = time.monotonic()
    env = dict(env, PODISH_PREFIX=str(args.store.resolve() / ".fiberpod"))
    with subprocess.Popen(command, cwd=args.store, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          text=True, encoding="utf-8", errors="replace") as process:
        try:
            output, _ = process.communicate(timeout=args.timeout)
        except subprocess.TimeoutExpired as error:
            process.kill()
            output, _ = process.communicate()
            raise RuntimeError(f"guest build timed out for {vcpus} vCPUs / -j{jobs}:\n{output}") from error
        elapsed = time.monotonic() - started
        host_cpu = host_cpu_finish(process, before)
    timings = re.findall(r"^make-time=([0-9.]+) ([0-9.]+) ([0-9.]+)$", output, re.M)
    hashes = re.findall(rf"^([a-f0-9]{{64}})\s+{re.escape(artifact)}$", output, re.M)
    if process.returncode or len(timings) != 1 or len(hashes) != 1:
        raise RuntimeError(f"guest build or verification failed for {vcpus} vCPUs / -j{jobs}:\n{output}")
    if artifact == "./check" and "make-check=171" not in output.splitlines():
        raise RuntimeError(f"small workload checksum missing:\n{output}")
    if artifact == "libz.a" and "*** zlib test OK ***" not in output:
        raise RuntimeError(f"zlib self-test confirmation missing:\n{output}")
    make, guest_user, guest_system = (float(value) for value in timings[0])
    return make, elapsed, host_cpu, guest_user, guest_system, hashes[0]


def benchmark(cli, args, name, script, mounts, artifact):
    serial = (4, 1)
    parallel = (4, 4)
    control = (1, 4)
    controls = args.control_repetitions if name == "zlib" else 0
    settings = [serial, parallel] + ([control] if controls else [])
    results = {setting: [] for setting in settings}
    expected = None
    for trial in range(-args.warmups, max(args.repetitions, controls)):
        order = []
        if trial < args.repetitions:
            order = [serial, parallel] if trial % 2 == 0 else [parallel, serial]
        if controls and trial < controls:
            order = order + [control] if trial % 2 == 0 else [control] + order
        for setting in order:
            make, wall, host_cpu, user, system, digest = run(cli, args, script, mounts, *setting, artifact)
            expected = expected or digest
            if digest != expected:
                raise RuntimeError(f"{name}: artifact checksum changed under {setting}: {digest} != {expected}")
            if trial >= 0:
                results[setting].append((make, wall, host_cpu, user, system))
            print(f"{name} {'warmup' if trial < 0 else trial + 1} {setting[0]}vcpu-j{setting[1]} "
                  f"make={make:.3f}s cli={wall:.3f}s host-cpu={host_cpu:.3f}s "
                  f"host-cpu/cli={host_cpu / wall:.2f} guest-user={user:.3f}s guest-system={system:.3f}s", flush=True)
    print(f"{name} {artifact} SHA-256 {expected}")
    for (vcpus, jobs), samples in results.items():
        print(f"{name} {vcpus}vcpu-j{jobs} medians make={median(s[0] for s in samples):.3f}s "
              f"cli={median(s[1] for s in samples):.3f}s host-cpu={median(s[2] for s in samples):.3f}s "
              f"host-cpu/cli={median(s[2] / s[1] for s in samples):.2f} "
              f"guest-cpu/make={median((s[3] + s[4]) / s[0] for s in samples):.2f}")
    for index, metric in enumerate(("make", "cli")):
        ratios = [a[index] / b[index] for a, b in zip(results[serial], results[parallel])]
        print(f"{name} {metric} paired speedup median={median(ratios):.3f}x "
              f"range={min(ratios):.3f}x to {max(ratios):.3f}x", flush=True)


def serial_compare(cli, baseline, args, script, mounts, artifact):
    packages = [("baseline", baseline), ("candidate", cli)]
    samples = {name: [] for name, _ in packages}
    expected = None
    for trial in range(-args.warmups, args.repetitions):
        for name, app in (packages if trial % 2 == 0 else reversed(packages)):
            make, wall, host_cpu, user, system, digest = run(app, args, script, mounts, 1, 1, artifact)
            expected = expected or digest
            if digest != expected:
                raise RuntimeError(f"{artifact} checksum changed for {name}: {digest} != {expected}")
            if trial >= 0:
                samples[name].append((make, wall))
            print(f"{args.workload} {name} {'warmup' if trial < 0 else trial + 1} 1vcpu-j1 "
                  f"make={make:.3f}s cli={wall:.3f}s host-cpu={host_cpu:.3f}s "
                  f"guest-user={user:.3f}s guest-system={system:.3f}s", flush=True)
    print(f"{args.workload} {artifact} SHA-256 {expected}")
    for index, metric in enumerate(("make", "cli")):
        changes = [(after[index] / before[index] - 1) * 100
                   for before, after in zip(samples["baseline"], samples["candidate"])]
        print(f"{args.workload} {metric} paired elapsed change median={median(changes):+.2f}% "
              f"range={min(changes):+.2f}% to {max(changes):+.2f}%", flush=True)


def resolve_cli(path):
    cli = path.resolve(strict=True)
    return ["dotnet", str(cli)] if cli.suffix == ".dll" else [str(cli)]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cli", required=True, type=Path, help="Podish executable or Podish.Cli.dll")
    parser.add_argument("--baseline", type=Path, help="Compare both CLIs at one vCPU and -j1 for a zlib workload")
    parser.add_argument("--store", default=Path.cwd(), type=Path, help="Directory containing .fiberpod")
    parser.add_argument("--zlib", type=Path, help="Official zlib-1.3.1.tar.gz release")
    parser.add_argument("--workload", choices=("all", "small", "zlib", "zlib-deflate"), default="all")
    parser.add_argument("--repetitions", default=5, type=int)
    parser.add_argument("--warmups", default=1, type=int, help="Discard this many initial runs per setting")
    parser.add_argument("--control-repetitions", default=3, type=int, help="One-vCPU zlib samples (0 disables)")
    parser.add_argument("--timeout", default=180, type=int)
    parser.add_argument("--rootfs", type=Path, help="Run against an existing guest root filesystem")
    parser.add_argument("--platform", choices=("linux/arm64", "linux/386", "auto"), default="linux/arm64",
                        help="OCI image architecture when no explicit root filesystem is supplied")
    parser.add_argument("--gcc-image", default="docker.io/library/gcc:13-bookworm")
    parser.add_argument("--gcc", help="Guest GCC path")
    parser.add_argument("--cflags", default="-O3", help="zlib CFLAGS (defaults to -O3)")
    parser.add_argument("--jit-mode", choices=("off", "exact", "region"), default="off")
    args = parser.parse_args()
    if args.repetitions < 1 or args.warmups < 0 or args.control_repetitions < 0:
        parser.error("--repetitions must be positive and other run counts nonnegative")
    if args.timeout < 1:
        parser.error("--timeout must be positive")
    if args.workload != "small" and not args.zlib:
        parser.error("--zlib is required for the zlib workload")
    if args.workload == "zlib-deflate" and not args.baseline:
        parser.error("--workload zlib-deflate requires --baseline")
    if args.baseline and args.workload not in ("zlib", "zlib-deflate"):
        parser.error("--baseline requires --workload zlib or zlib-deflate")

    try:
        cli = resolve_cli(args.cli)
        if args.rootfs:
            args.rootfs = args.rootfs.resolve(strict=True)
        if not args.gcc:
            args.gcc = ("/usr/bin/gcc" if args.rootfs or args.platform != "linux/arm64"
                        else "/usr/local/bin/aarch64-linux-gnu-gcc")
        if args.workload != "small":
            actual = hashlib.sha256(args.zlib.read_bytes()).hexdigest()
            if actual != ZLIB_SHA256:
                raise RuntimeError(f"zlib archive SHA-256 {actual} does not match the official release")
        if args.workload in ("all", "small"):
            small = runpy.run_path(str(Path(__file__).with_name("smp-acceptance.py")))["MAKE"]
            benchmark(cli, args, "small", small + "\nsha256sum ./check\n", [], "./check")
        if args.workload != "small":
            with tempfile.TemporaryDirectory(prefix="smp-make-", dir=args.store) as workspace:
                directory = Path(workspace)
                shutil.copyfile(args.zlib, directory / "zlib-1.3.1.tar.gz")
                mounts = ["-v", f"./{directory.name}:/benchmark:ro"]
                if args.baseline:
                    script, artifact = (ZLIB_DEFLATE, "deflate.o") if args.workload == "zlib-deflate" else (ZLIB, "libz.a")
                    serial_compare(cli, resolve_cli(args.baseline), args, script, mounts, artifact)
                else:
                    benchmark(cli, args, "zlib", ZLIB, mounts, "libz.a")
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
