#!/usr/bin/env python3
"""Run the same AArch64 release package with independently controlled JIT queue settings."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import runpy
from statistics import median
import subprocess
import time


SETTINGS = {
    "default": (2, 100, 2, 2, 0),
    "moreworkers": (4, 100, 2, 2, 0),
    "morebudget": (2, 200, 2, 2, 0),
    "both": (4, 200, 2, 2, 0),
    "stock4": (4, 200, 4, 4, 0),
    "recent8": (2, 100, 2, 2, 8),
}
KEYS = ("LLVM_JIT_WORKERS", "STRATEGY_BUDGET_PERCENT", "STRATEGY_FIFO_CAP",
        "STRATEGY_ARM_PENDING_CAP", "STRATEGY_ARM_RECENT_VISITS")
WORKLOADS = ("cc1", "zlib-j4", "zlib-j1", "node-workers", "node-cold", "perl-frozen", "perl-resident")
MAKE_MARKER = "strategy-make-start"


def settings(arm):
    return {f"FIBERCPU_{key}": str(value) for key, value in zip(KEYS, SETTINGS[arm], strict=True)}


def host_environment(env):
    cleaned = {key: value for key, value in os.environ.items()
               if not key.startswith(("FIBERCPU_", "PODISH_", "DYLD_", "DOTNET_STARTUP_HOOKS"))}
    cleaned.update(PODISH_SKIP_BLOCKS_EXPORT="1", DOTNET_TieredCompilation="0", LC_ALL="C")
    cleaned.update(env)
    return cleaned


def observe_node_cold(args, apps, node, env):
    config = argparse.Namespace(workload="cold", capture="wall", profile_name="unused", repeats=1)
    _, cpus, guest = node["command_for"](config)
    cmd = [str(args.dotnet), str(args.cli), "run", "--rm", "--rootfs", str(args.panel_root), "--log-driver", "none",
           "--memory", "1G", "--vcpus", str(cpus), "--", *guest]
    launch, output = apps["run"](cmd, args.cli.parent, host_environment(env))
    return {"launch_wall_s": launch, **node["validate"](config, output)}


def observe_perl(args, perl, workload, env):
    case = workload.removeprefix("perl-")
    rounds = 12 if case == "resident" else 1
    batch = 1 if case == "resident" else 3
    config = argparse.Namespace(case=case, rounds=rounds, manifest=args.perl_manifest,
                                action="timing", rootfs=args.panel_root, timeout=420)
    cmd = [str(args.dotnet), str(args.cli), "run", "--rm", "--rootfs", str(args.panel_root), "--log-driver", "none",
           "--memory", "1G", "--vcpus", "1", "--", "/bin/bash", "--noprofile", "--norc",
           "-c", perl["shell_script"](config, batch, False)]
    result = perl["checked_shell"](config, cmd, args.panel_root, batch, host_environment(env), args.cli.parent)
    return {"work_s": result["per_call_ms"] / 1000, "launch_wall_s": result["launch_s"],
            "batch": batch, "rounds": rounds, "stdout_sha256": result["sha256"]}


def observe_make_profile(args, apps, gcc, workload, env, log):
    markers = {}
    process_clock = {}

    def command_for(name):
        root, cpus, command = apps["command_for"](name)
        make = 'make -j"$1" libz.a'
        if command[2].count(make) != 1:
            raise RuntimeError("could not place the zlib make marker")
        command[2] = command[2].replace(make, f"printf '%s\\n' {MAKE_MARKER}\n{make}")
        return root, cpus, command

    def run(command, cwd, env):
        def read(stream):
            lines = []
            for line in stream:
                if line.rstrip() == MAKE_MARKER:
                    markers["start"] = time.monotonic_ns()
                if line.startswith("make-time="):
                    markers["end"] = time.monotonic_ns()
                lines.append(line)
            return "".join(lines)

        started = time.monotonic_ns()
        with subprocess.Popen(command, cwd=cwd, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                              stderr=subprocess.STDOUT, encoding="utf-8", errors="replace") as process:
            process_clock.update(pid=process.pid, launched_ns=started)
            with ThreadPoolExecutor(max_workers=1) as executor:
                reader = executor.submit(read, process.stdout)
                try:
                    code = process.wait(timeout=420)
                except BaseException:
                    process.kill()
                    raise
                output = reader.result()
        finished = time.monotonic_ns()
        process_clock["finished_ns"] = finished
        if code:
            raise RuntimeError(f"exit {code}:\n{output}")
        return (finished - started) / 1e9, output

    result = gcc["observe"](args, dict(apps, command_for=command_for, run=run), workload, "default", env, log)
    if (set(markers) != {"start", "end"} or
            not process_clock["launched_ns"] < markers["start"] < markers["end"] < process_clock["finished_ns"] or
            abs((markers["end"] - markers["start"]) / 1e9 - result["work_s"]) > 0.1):
        raise RuntimeError("host make markers differ from the guest timer by more than 100 ms")
    return dict(result, profile_clock={**process_clock, **markers})


def summarize(rows, arms):
    completed = [row["observations"] for row in rows if len(row["observations"]) == len(arms)]
    if not completed:
        return {}
    fields = [field for field in ("work_s", "launch_wall_s") if field in completed[0]["default"]]
    return {field: {arm: {
        "median": median(row[arm][field] for row in completed),
        "paired_ratios_to_default": [row[arm][field] / row["default"][field] for row in completed],
    } for arm in arms} for field in fields}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for argument in ("repo", "dotnet", "cli", "store", "output", "gcc-runner"):
        parser.add_argument(f"--{argument}", required=True, type=Path)
    for argument in ("profile-dir", "node-runner", "perl-runner", "perl-manifest", "panel-root"):
        parser.add_argument(f"--{argument}", type=Path)
    parser.add_argument("--lock", type=Path, default=Path("/tmp/x86emu-agsci-benchmark.lock"))
    parser.add_argument("--workloads", nargs="+", choices=WORKLOADS, default=["cc1", "zlib-j4"])
    parser.add_argument("--arms", nargs="+", choices=tuple(SETTINGS), default=list(SETTINGS))
    parser.add_argument("--pairs", type=int, default=2)
    parser.add_argument("--make-window", action="store_true")
    args = parser.parse_args()
    if args.pairs < 1 or "default" not in args.arms or len(set(args.arms)) != len(args.arms):
        parser.error("provide distinct arms including default and at least one pair")
    use_perl = any(workload.startswith("perl-") for workload in args.workloads)
    if use_perl and not all((args.perl_runner, args.perl_manifest, args.panel_root)):
        parser.error("Perl requires --perl-runner, --perl-manifest and --panel-root")
    use_node = "node-cold" in args.workloads
    if use_node and not all((args.node_runner, args.panel_root)):
        parser.error("Node cold minification requires --node-runner and --panel-root")
    if args.make_window and (not args.profile_dir or not all(w.startswith("zlib-") for w in args.workloads)):
        parser.error("--make-window requires profiling zlib workloads")
    args.repeat_cc1 = 1
    args.coremark_root = None
    args.frozen_cli = None
    args.candidate_cli = None

    gcc = runpy.run_path(str(args.gcc_runner))
    apps = runpy.run_path(str(args.repo / "tests/aarch64/native-gap-apps.py"))
    perl = runpy.run_path(str(args.perl_runner)) if use_perl else None
    node = runpy.run_path(str(args.node_runner)) if use_node else None
    report = {
        "settings": {arm: settings(arm) for arm in args.arms},
        "package_sha256": {name: hashlib.sha256((args.cli.parent / name).read_bytes()).hexdigest()
                           for name in (args.cli.name, "Fiberish.Core.dll", "libfibercpu.dylib")},
        "profiled": args.profile_dir is not None,
        "workloads": {},
    }
    args.output.parent.mkdir(parents=True, exist_ok=True)
    if args.profile_dir:
        args.profile_dir.mkdir(parents=True, exist_ok=True)
    with apps["benchmark_lock"](args.lock):
        for workload in args.workloads:
            rows = []
            report["workloads"][workload] = {"pairs": rows}
            for trial in range(args.pairs):
                order = args.arms if trial % 2 == 0 else args.arms[::-1]
                records = {}
                rows.append({"trial": trial, "order": order, "observations": records})
                for arm in order:
                    env = settings(arm)
                    log = None
                    if args.profile_dir:
                        stem = (args.profile_dir / f"{workload}-{arm}-trial{trial}").resolve()
                        env.update(FIBERCPU_LLVM_JIT_SCHEDULER_TRACE=str(stem.with_suffix(".queue.csv")),
                                   FIBERCPU_ARM_JIT_PROFILE=str(stem.with_suffix(".retired.csv")))
                        log = stem.with_suffix(".log")
                    if workload.startswith("perl-"):
                        result = observe_perl(args, perl, workload, env)
                    elif workload == "node-cold":
                        result = observe_node_cold(args, apps, node, env)
                    elif args.make_window:
                        result = observe_make_profile(args, apps, gcc, workload, env, log)
                    else:
                        result = gcc["observe"](args, apps, workload, "default", env, log)
                    records[arm] = result
                    print(workload, trial, arm, result, flush=True)
                    report["workloads"][workload]["summary"] = summarize(rows, args.arms)
                    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
