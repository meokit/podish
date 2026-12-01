#!/usr/bin/env python3
"""Compare CoreMark, zlib builds, and Node workers with native Linux and macOS."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
from statistics import median
import subprocess
import sys
import time


HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[1] / "scripts"))
from nested_baking_workloads import benchmark_lock


GCC_IMAGE = "docker.io/library/gcc:13-bookworm"
NODE_IMAGE = "docker.io/library/node:16-bullseye-slim"
GCC = "/usr/local/bin/aarch64-linux-gnu-gcc"
NODE = "/usr/local/bin/node"
ZLIB_DIGEST = "5667f830a5b2c3827ee0393f736a8dac4f93ca22ba00a4f2782fe964d18f118d"
NODE_CHECKSUMS = "[[2201625062,6977854],[2537115533,6977971],[1438398318,6977913],[930389162,6977971]]"
COREMARK_ARGS = ["0", "0", "0x66", "200000"]
V8_FLAGS = ["--trace-opt", "--trace-concurrent-recompilation", "--concurrent-recompilation"]
WORKLOADS = ("coremark", "coremark-clang", "zlib-j1", "zlib-j4", "node-async", "node-workers")
LINUX_ENV = dict(PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", HOME="/root",
                 USER="root", LOGNAME="root", LC_ALL="C", LANG="C", TZ="UTC")


def command_for(workload):
    if workload.startswith("coremark"):
        executable = "/coremark-clang" if workload.endswith("-clang") else "/coremark"
        return "coremark", 1, [executable, *COREMARK_ARGS]
    if workload.startswith("zlib"):
        fixtures = runpy.run_path(str(HERE / "smp-make-benchmark.py"))
        script = fixtures["TIMING"] + fixtures["ZLIB"]
        script = script.replace('cd "$work"', 'trap \'rm -rf -- "$work"\' EXIT\ncd "$work"', 1)
        jobs = int(workload[-1])
        return "gcc", 4, ["/bin/bash", "-ec", script, "make-benchmark", str(jobs), GCC, "-O3"]
    if workload == "node-async":
        return "node", 4, [NODE, *V8_FLAGS, "/benchmark/acceptance-node.js"]
    return "node", 4, [NODE, *V8_FLAGS, "/benchmark/shared-node.js", "256"]


def prepare_input(zlib, store):
    staged = store / "podish-native-gap-input"
    staged.mkdir(exist_ok=True)
    sha = runpy.run_path(str(HERE / "smp-make-benchmark.py"))["ZLIB_SHA256"]
    if hashlib.sha256(zlib.read_bytes()).hexdigest() != sha:
        raise RuntimeError("the zlib release digest differs from the benchmark fixture")
    shutil.copyfile(zlib, staged / "zlib-1.3.1.tar.gz")
    acceptance = runpy.run_path(str(HERE / "smp-acceptance.py"))["NODE"]
    (staged / "acceptance-node.js").write_text(acceptance)
    shared = (HERE / "smp-shared-node.js").read_text()
    shared = shared.replace("let completed = 0;", "let completed = 0;\n  let started;")
    shared = shared.replace("          Atomics.store(gate", "          started = process.hrtime.bigint();\n          Atomics.store(gate")
    shared = shared.replace("if (++completed === seeds.length) marker(`smp-work-end rounds=${rounds}`);",
                            "if (++completed === seeds.length) {\n"
                            "          marker(`work-ns=${process.hrtime.bigint() - started}`);\n"
                            "          marker(`smp-work-end rounds=${rounds}`);\n"
                            "        }")
    (staged / "shared-node.js").write_text(shared)
    print(staged)


def run(command, cwd=None, env=None):
    started = time.monotonic()
    process = subprocess.run(command, cwd=cwd, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                             stderr=subprocess.STDOUT, encoding="utf-8", errors="replace", timeout=420)
    elapsed = time.monotonic() - started
    if process.returncode:
        raise RuntimeError(f"exit {process.returncode}:\n{process.stdout}")
    return elapsed, process.stdout


def inspect(workload, wall, log):
    record = {"launch_wall_s": wall, "log": log}
    if workload.startswith("coremark"):
        outputs = dict(re.findall(r"^\s*([\w\[\] /()]+?)\s*:\s*(.*?)\s*$", log, re.M))
        crc = {"seedcrc": "0xe9f5", "[0]crclist": "0xe714", "[0]crcmatrix": "0x1fd7",
               "[0]crcstate": "0x8e3a", "[0]crcfinal": "0x4983"}
        if outputs.get("Iterations") != "200000" or any(outputs.get(k) != v for k, v in crc.items()):
            raise RuntimeError(f"CoreMark iterations or CRC mismatch:\n{log}")
        record.update(work_s=float(outputs["Total time (secs)"]), check=crc,
                      duration_valid="Correct operation validated." in log,
                      compiler=outputs["Compiler version"], flags=outputs["Compiler flags"])
    elif workload.startswith("zlib"):
        timing = re.search(r"^make-time=([\d.]+) ([\d.]+) ([\d.]+)$", log, re.M)
        if not timing or f"{ZLIB_DIGEST}  libz.a" not in log or "*** zlib test OK ***" not in log:
            raise RuntimeError(f"zlib build verification failed:\n{log}")
        record.update(work_s=float(timing[1]), make_user_s=float(timing[2]), make_system_s=float(timing[3]),
                      check=ZLIB_DIGEST)
    else:
        checks = "node-check=2755658240,2063620608" if workload == "node-async" else f"smp-node-check={NODE_CHECKSUMS}"
        queued = re.search(r"(?:marking|queued)[^\n]*smpHot[^\n]*concurrent", log, re.I)
        completion = re.findall(r"completed optimizing[^\n]*smpHot", log)
        if checks not in log.splitlines() or not queued or not completion:
            raise RuntimeError(f"Node checksum or asynchronous TurboFan verification failed:\n{log}")
        record.update(check=checks, turbo_fan_completions=len(completion))
        if workload == "node-workers":
            elapsed = re.search(r"^work-ns=(\d+)$", log, re.M)
            if not elapsed:
                raise RuntimeError(f"missing Node worker timer:\n{log}")
            record["work_s"] = int(elapsed[1]) / 1e9
    return record


def measure_linux(args, workload):
    root_name, vcpus, guest = command_for(workload)
    cpus = "0" if vcpus == 1 else "0-3"
    command = ["taskset", "-c", cpus, "chroot", str(args.vm_root / root_name), *guest]
    return inspect(workload, *run(command, env=LINUX_ENV))


def measure_vm(args, workload):
    vm_script = "/mnt/mac" + str(Path(__file__).resolve())
    command = [str(args.orb), "-m", args.vm, "sudo", "-n", "python3", vm_script, "--native-child",
               "--vm-root", str(args.vm_root), "--workloads", workload]
    _, output = run(command)
    return json.loads(output)


def measure_podish(args, workload, mode):
    root, vcpus, guest = command_for(workload)
    command = [str(args.dotnet), str(args.cli), "run", "--rm", "--log-driver", "none", "--vcpus", str(vcpus)]
    if mode != "default":
        command.append(f"-XX:JitMode={mode}")
    if root == "coremark":
        command.extend(["--rootfs", str(args.coremark_root)])
    else:
        image = GCC_IMAGE if root == "gcc" else NODE_IMAGE
        command.extend(["--fs-backend", "overlay-tmpfs", "--platform", "linux/arm64",
                        "-v", "./podish-native-gap-input:/benchmark:ro", image])
    command.extend(["--", *guest])
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(("FIBERCPU_", "PODISH_", "DYLD_", "DOTNET_STARTUP_HOOKS"))}
    env.update(PODISH_SKIP_BLOCKS_EXPORT="1", DOTNET_TieredCompilation="0", LC_ALL="C")
    return inspect(workload, *run(command, args.store, env))


def summarize(rows, arms):
    pairs = [row for row in rows if not row["warmup"]]
    summary = {}
    for field in ("work_s", "launch_wall_s"):
        if field not in pairs[0]["arms"]["native"]:
            continue
        baseline = [row["arms"]["native"][field] for row in pairs]
        entry = {"native_median": median(baseline)}
        for arm in arms:
            timings = [row["arms"][arm][field] for row in pairs]
            ratios = [timing / native for timing, native in zip(timings, baseline, strict=True)]
            entry[arm] = {"median": median(timings), "slowdown": median(ratios),
                          "slowdown_range": [min(ratios), max(ratios)]}
        summary[field] = entry
    return summary


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--prepare-input", type=Path, metavar="ZLIB_ARCHIVE")
    parser.add_argument("--workloads", choices=WORKLOADS, default=WORKLOADS, nargs="+")
    parser.add_argument("--modes", choices=("off", "exact", "region", "default"), default=["region"], nargs="+")
    parser.add_argument("--vm-root", type=Path)
    parser.add_argument("--vm", default="fibercpu-coremark")
    parser.add_argument("--orb", type=Path, default=Path.home() / ".orbstack/bin/orb")
    parser.add_argument("--native-child", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--native-mac", type=Path, help="Matching Clang Mach-O CoreMark binary")
    parser.add_argument("--coremark-root", type=Path)
    parser.add_argument("--dotnet", type=Path)
    parser.add_argument("--cli", type=Path)
    parser.add_argument("--store", type=Path)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--lock", type=Path, default=Path("/tmp/x86emu-agsci-benchmark.lock"))
    parser.add_argument("--warmups", type=int, default=1)
    parser.add_argument("--pairs", type=int, default=3)
    args = parser.parse_args()
    if args.prepare_input:
        prepare_input(args.prepare_input, args.store)
        return
    if args.native_child:
        print(json.dumps(measure_linux(args, args.workloads[0])))
        return
    if not all([args.vm_root, args.coremark_root, args.dotnet, args.cli, args.store, args.output]):
        parser.error("vm root, CoreMark root, dotnet, CLI, store, and output are required")
    if args.warmups < 0 or args.pairs < 1:
        parser.error("warmups must be nonnegative and pairs must be positive")
    report = {}
    with benchmark_lock(args.lock):
        for workload in args.workloads:
            arms = ["native", *args.modes]
            if workload == "coremark-clang" and args.native_mac:
                arms.append("macos")
            rows = []
            report[workload] = {"rows": rows}
            for trial in range(-args.warmups, args.pairs):
                records = {}
                for arm in (arms if trial % 2 == 0 else reversed(arms)):
                    if arm == "native":
                        record = measure_vm(args, workload)
                    elif arm == "macos":
                        record = inspect(workload, *run([str(args.native_mac), *COREMARK_ARGS]))
                    else:
                        record = measure_podish(args, workload, arm)
                    records[arm] = record
                    print(workload, trial, arm, {key: value for key, value in record.items() if key != "log"}, flush=True)
                rows.append({"trial": trial, "warmup": trial < 0, "arms": records})
                if trial >= 0:
                    report[workload]["summary"] = summarize(rows, arms[1:])
                args.output.write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    main()
