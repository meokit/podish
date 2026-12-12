#!/usr/bin/env python3
"""Measure the checked Node worker workload with one and four i386 vCPUs."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import statistics
import subprocess
import tempfile
import threading
import time


BENCHMARK_TOOLS = runpy.run_path(str(Path(__file__).resolve().parents[1] / "aarch64" / "smp-make-benchmark.py"))


def run(cli, args, fixture, vcpus, artifact):
    command = ["dotnet", str(cli)] if cli.suffix == ".dll" else [str(cli)]
    source = ["--rootfs", str(args.rootfs)] if args.rootfs else ["--fs-backend", "overlay-tmpfs"]
    if args.image and args.platform != "auto":
        source += ["--platform", args.platform]
    command += [
        "run", "--rm", "--log-driver", "none", *source,
        "--vcpus", str(vcpus), f"-XX:JitMode={args.jit_mode}",
        "-v", f"./{fixture.name}:/benchmark:ro",
    ]
    if args.trace_syscalls:
        command += ["--strace", "--log-level", "trace", "--log-file",
                    str(artifact.with_suffix(".trace.log").resolve())]
    if args.image:
        command.append(args.image)
    if args.stage_node:
        command += [
            "--", "/bin/bash", "-ec",
            'cp -- /benchmark/node /tmp/podish-node; exec /lib/ld-linux.so.2 /tmp/podish-node "$@"',
            "stage-node",
        ]
    else:
        command += ["--", "/benchmark/node" if args.node_binary else args.node]
    if args.trace_v8:
        command += ["--concurrent-recompilation", "--trace-opt", "--trace-concurrent-recompilation"]
    command += ["/benchmark/smp-shared-node.js", str(args.rounds)]
    observations = []
    cpu_start = BENCHMARK_TOOLS["host_cpu_start"]()
    started = time.monotonic_ns()
    env = dict(os.environ, PODISH_PREFIX=str(args.store.resolve() / ".fiberpod"))
    with subprocess.Popen(command, cwd=args.store, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          text=True, encoding="utf-8", errors="replace") as process:
        def observe():
            with artifact.open("w", encoding="utf-8", buffering=1) as log:
                for line in process.stdout:
                    observations.append((time.monotonic_ns(), line))
                    log.write(line)

        reader = threading.Thread(target=observe)
        reader.start()
        try:
            process.wait(timeout=args.timeout)
        except subprocess.TimeoutExpired as error:
            process.kill()
            process.wait()
            raise RuntimeError(f"Node guest did not exit in {args.timeout}s at vCPU={vcpus}. See {artifact}") from error
        finally:
            reader.join()
        host_cpu = BENCHMARK_TOOLS["host_cpu_finish"](process, cpu_start)
    end = time.monotonic_ns()
    if process.returncode:
        raise RuntimeError(f"Node guest failed with exit {process.returncode}. See {artifact}")
    phases = {}
    checksum = None
    arch = None
    v8_optimized = False
    for tick, line in observations:
        line = line.rstrip()
        if re.fullmatch(r"smp-node version=v\S+ arch=ia32", line):
            arch = line
        elif re.fullmatch(r"smp-work-start pid=\d+ workers=4", line):
            if "start" in phases:
                raise RuntimeError(f"duplicate worker start in {artifact}")
            phases["start"] = tick
        elif line == f"smp-work-end rounds={args.rounds}":
            if "end" in phases:
                raise RuntimeError(f"duplicate worker end in {artifact}")
            phases["end"] = tick
        elif line.startswith("smp-node-check="):
            if checksum is not None:
                raise RuntimeError(f"duplicate worker checksum in {artifact}")
            checksum = json.loads(line.split("=", 1)[1])
        elif "completed optimizing" in line and "smpHot" in line:
            v8_optimized = True
    if (not arch or phases.get("start", end) >= phases.get("end", started) or
            not isinstance(checksum, list) or len(checksum) != 4 or
            any(type(row) is not list or len(row) != 2 or any(type(value) is not int for value in row)
                for row in checksum)):
        raise RuntimeError(f"missing i386 Node markers or invalid checksums. See {artifact}")
    if args.trace_v8 and not v8_optimized:
        raise RuntimeError(f"V8 did not report completed smpHot optimization. See {artifact}")
    return {
        "cli_s": (end - started) / 1e9,
        "work_s": (phases["end"] - phases["start"]) / 1e9,
        "host_cpu_s": host_cpu,
        "work_start_host_ns": phases["start"],
        "work_end_host_ns": phases["end"],
        "version": arch, "checksum": checksum, "v8_optimized": v8_optimized,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cli", required=True, type=Path, help="Podish executable or Podish.Cli.dll")
    parser.add_argument("--baseline", type=Path, help="Optional separate baseline CLI")
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--rootfs", type=Path, help="Guest root with a verified ELF32 Node build")
    source.add_argument("--image", help="Linux/386 OCI image providing the ELF32 runtime libraries")
    parser.add_argument("--platform", choices=("linux/386", "auto"), default="linux/386",
                        help="Use auto for an OCI image imported without a platform suffix")
    parser.add_argument("--store", type=Path, default=Path.cwd(), help="Podish working directory")
    parser.add_argument("--node", default="/opt/node/bin/node", help="Guest Node path")
    parser.add_argument("--node-binary", type=Path, help="Mount this verified ELF32 Node executable with the fixture")
    parser.add_argument("--stage-node", action="store_true", help="Copy the mounted Node executable to guest tmpfs")
    parser.add_argument("--vcpus", type=int, choices=(1, 2, 4), nargs="+", default=(1, 4))
    parser.add_argument("--rounds", default=64, type=int)
    parser.add_argument("--repetitions", default=3, type=int)
    parser.add_argument("--warmups", default=1, type=int)
    parser.add_argument("--timeout", default=180, type=int)
    parser.add_argument("--jit-mode", choices=("off", "exact", "region"), default="off")
    parser.add_argument("--trace-v8", action="store_true", help="Require completion of V8 optimization")
    parser.add_argument("--trace-syscalls", action="store_true", help="Run a separate syscall-traced diagnostic")
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    if min(args.rounds, args.repetitions, args.timeout) < 1 or args.warmups < 0:
        parser.error("rounds, repetitions and timeout must be positive, and warmups cannot be negative")
    if len(set(args.vcpus)) != len(args.vcpus):
        parser.error("vCPU settings must be distinct")
    if args.stage_node and (not args.image or not args.node_binary):
        parser.error("--stage-node requires an OCI image and a mounted --node-binary")
    try:
        if args.rootfs:
            args.rootfs = args.rootfs.resolve(strict=True)
        if args.node_binary:
            args.node_binary = args.node_binary.resolve(strict=True)
            with args.node_binary.open("rb") as binary:
                elf = binary.read(20)
            if len(elf) != 20 or elf[:6] != b"\x7fELF\x01\x01" or elf[18:20] != b"\x03\x00":
                raise RuntimeError("expected a little-endian EM_386 ELF32 executable")
        clis = {"candidate": args.cli.resolve(strict=True)}
        if args.baseline:
            clis["baseline"] = args.baseline.resolve(strict=True)
        args.out.mkdir(parents=True, exist_ok=True)
        fixture_source = Path(__file__).resolve().parents[1] / "aarch64" / "smp-shared-node.js"
        summary = {
            "rounds": args.rounds, "jit_mode": args.jit_mode,
            "js_sha256": hashlib.sha256(fixture_source.read_bytes()).hexdigest(),
            "runs": {name: {str(n): [] for n in args.vcpus} for name in clis},
        }
        if args.node_binary:
            summary["node_sha256"] = hashlib.sha256(args.node_binary.read_bytes()).hexdigest()
        expected = None
        with tempfile.TemporaryDirectory(prefix="i386-smp-node-", dir=args.store) as dirname:
            fixture = Path(dirname)
            shutil.copyfile(fixture_source, fixture / fixture_source.name)
            if args.node_binary:
                shutil.copy2(args.node_binary, fixture / "node")
            schedule = [(name, n) for name in clis for n in args.vcpus]
            for pair in range(-args.warmups, args.repetitions):
                for name, vcpus in (schedule if pair % 2 == 0 else reversed(schedule)):
                    trial = f"warmup-{pair + args.warmups + 1}" if pair < 0 else f"pair-{pair + 1}"
                    label = f"{name}-v{vcpus}-{trial}"
                    row = run(clis[name], args, fixture, vcpus, args.out / f"{label}.log")
                    expected = expected or (row["version"], row["checksum"])
                    if expected != (row["version"], row["checksum"]):
                        raise RuntimeError(f"Node guest binary or checksum differed in {label}")
                    if pair >= 0:
                        summary["runs"][name][str(vcpus)].append(row)
                    print(f"{label} {json.dumps(row)}", flush=True)
        for name, rows in summary["runs"].items():
            if "1" not in rows or "4" not in rows:
                continue
            ratios = [one["work_s"] / four["work_s"] for one, four in zip(rows["1"], rows["4"])]
            print(f"{name} work paired speedup median={statistics.median(ratios):.3f}x "
                  f"range={min(ratios):.3f}x to {max(ratios):.3f}x")
        (args.out / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    except (OSError, ValueError, RuntimeError, subprocess.TimeoutExpired) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
