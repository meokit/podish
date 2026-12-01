#!/usr/bin/env python3
"""Compare the frozen AArch64 baking panel with native execution in OrbStack."""

import argparse
import json
import os
from pathlib import Path
import re
import shlex
from statistics import median
import subprocess
import sys
import time


sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
from nested_baking_workloads import benchmark_lock, canonical_output, digest


def run(command, cwd=None, env=None, timeout=300):
    started = time.monotonic()
    process = subprocess.run(command, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=timeout)
    return process.returncode, time.monotonic() - started, process.stdout.decode(errors="replace").replace("\r\n", "\n")


def workload_cases(manifest):
    groups = json.loads(manifest.read_text())["groups"]
    return [case for group in ("training", "regression", "blind", "compiler") for case in groups[group]]


def output_name(index):
    return f".native-gap-output-{index}"


def workload_script(cases):
    lines = ["set -eu", "export LC_ALL=C LANG=C TZ=UTC"]
    for index, case in enumerate(cases):
        lines.extend([
            f"cd {shlex.quote(case['cwd'])}",
            f"TIMEFORMAT='panel-time {index} %3R'",
            "time {",
            f"  for ((i=0; i<{case['repetitions']}; i++)); do",
            f"    ({case['shell']}) > {output_name(index)}",
            "  done",
            "}",
        ])
    return "\n".join(lines)


def check_outputs(root, cases, output):
    times = re.findall(r"^panel-time (\d+) ([0-9.]+)$", output, re.M)
    if len(times) != len(cases):
        raise RuntimeError(f"incomplete panel timing:\n{output}")
    times = {int(index): float(seconds) for index, seconds in times}
    work = {}
    for index, case in enumerate(cases):
        path = root / case["cwd"].lstrip("/") / output_name(index)
        data = path.read_bytes()
        path.unlink()
        observed = digest(canonical_output(data, case.get("verify", "bytes")))
        if observed != case["sha256"]:
            raise RuntimeError(f"{case['id']}: checksum {observed}, expected {case['sha256']}")
        if times[index] <= 0:
            raise RuntimeError(f"{case['id']}: timer resolution exceeded")
        work[case["id"]] = times[index] * 1000 / case["repetitions"]
    return work


def checked_run(command, root, cases, cwd=None, env=None):
    result, elapsed, output = run(command, cwd, env)
    if result:
        raise RuntimeError(f"exit {result}:\n{output}")
    return {"launch_wall_s": elapsed, "work_ms": check_outputs(root, cases, output), "log": output}


def measure_linux(args, cases):
    command = ["taskset", "-c", args.vm_cpus, "chroot", str(args.vm_root),
               "/bin/bash", "--noprofile", "--norc", "-c", workload_script(cases)]
    env = dict(PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", HOME="/root",
               USER="root", LOGNAME="root", LC_ALL="C", LANG="C", TZ="UTC")
    return checked_run(command, args.vm_root, cases, env=env)


def measure_podish(args, cases, mode, cli):
    command = [str(args.dotnet), str(cli), "run", "--rm", "--rootfs", str(args.rootfs),
               "--log-driver", "none", "--memory", "1G", "--vcpus", "1"]
    if mode != "default":
        command.append(f"-XX:JitMode={mode}")
    command.extend(["--", "/bin/bash", "--noprofile", "--norc", "-c", workload_script(cases)])
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(("FIBERCPU_", "PODISH_", "DYLD_", "DOTNET_STARTUP_HOOKS"))}
    env.update(PODISH_SKIP_BLOCKS_EXPORT="1", DOTNET_TieredCompilation="0")
    return checked_run(command, args.rootfs, cases, args.cli.parent, env)


def measure_vm(args):
    vm_script = "/mnt/mac" + str(Path(__file__).resolve())
    command = [str(args.orb), "-m", args.vm, "sudo", "-n", "python3", vm_script, "--native-child",
               "--vm-root", str(args.vm_root), "--vm-cpus", args.vm_cpus, "--manifest",
               "/mnt/mac" + str(args.manifest.resolve())]
    result, _, output = run(command)
    if result:
        raise RuntimeError(f"native VM exit {result}:\n{output}")
    return json.loads(output)


def summarize(rows, cases, modes):
    pairs = [row for row in rows if not row["warmup"]]
    summary = {}
    for case in cases:
        name = case["id"]
        entry = {mode: median(row["arms"][mode]["work_ms"][name] for row in pairs)
                 for mode in ("native", *modes)}
        for mode in modes:
            ratios = [row["arms"][mode]["work_ms"][name] / row["arms"]["native"]["work_ms"][name]
                      for row in pairs]
            entry[f"{mode}_over_native"] = {"median": median(ratios), "min": min(ratios), "max": max(ratios)}
        summary[name] = entry
    return summary


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, required=True)
    parser.add_argument("--vm-root", type=Path, required=True)
    parser.add_argument("--vm-cpus", default="0")
    parser.add_argument("--vm", default="fibercpu-coremark")
    parser.add_argument("--orb", type=Path, default=Path.home() / ".orbstack/bin/orb")
    parser.add_argument("--native-child", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--rootfs", type=Path)
    parser.add_argument("--dotnet", type=Path)
    parser.add_argument("--cli", type=Path)
    parser.add_argument("--baseline-cli", type=Path, help="Also run an earlier package without JitMode")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--lock", type=Path, default=Path("/tmp/x86emu-agsci-benchmark.lock"))
    parser.add_argument("--modes", choices=("off", "exact", "region", "default"), default=["region"], nargs="+")
    parser.add_argument("--warmups", type=int, default=1)
    parser.add_argument("--pairs", type=int, default=5)
    # Batch short commands for the millisecond-resolution Bash timer while keeping large cases bounded.
    args = parser.parse_args()
    cases = workload_cases(args.manifest)
    repeats = dict(gzip=10, gunzip=12, sed=8, sort=12, sha256=24, tar=20, du=20, ls=24,
                   **{"grep-fixed": 40, "grep-regex": 20, "node-minify": 2, "mawk-aggregate": 6,
                      "diff-revisions": 15, "blind-perl-groups": 3, "blind-rev-lines": 3,
                      "codegen-gzip-o1": 12, "codegen-gzip-o3": 12})
    cases = [dict(case, repetitions=repeats[case["id"]]) for case in cases]
    if args.native_child:
        print(json.dumps(measure_linux(args, cases)))
        return
    if not all([args.rootfs, args.dotnet, args.cli, args.output]) or args.warmups < 0 or args.pairs < 1:
        parser.error("the Podish rootfs, dotnet, CLI, output and valid run counts are required")
    podish_arms = ["baseline", *args.modes] if args.baseline_cli else args.modes
    arms = ["native", *podish_arms]
    rows = []
    with benchmark_lock(args.lock):
        for trial in range(-args.warmups, args.pairs):
            order = arms if trial % 2 == 0 else list(reversed(arms))
            records = {}
            for mode in order:
                if mode == "native":
                    records[mode] = measure_vm(args)
                elif mode == "baseline":
                    records[mode] = measure_podish(args, cases, "default", args.baseline_cli)
                else:
                    records[mode] = measure_podish(args, cases, mode, args.cli)
                print(trial, mode, json.dumps(records[mode]["work_ms"]), flush=True)
            rows.append({"trial": trial, "warmup": trial < 0, "arms": records})
            report = {"cases": cases, "rows": rows}
            if trial >= 0:
                report["summary"] = summarize(rows, cases, podish_arms)
            args.output.write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    main()
