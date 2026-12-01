#!/usr/bin/env python3
"""Run paired clean timings or matched Scanner replay counts on macOS ARM64."""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import re
import runpy
from statistics import median
import subprocess
import sys


ARMS = ("control", "candidate")
WORKLOADS = ("phase", "cold", "workers", "coremark", "cc1")
SCANNER_PCS = {0xfb221c, 0xfb2240, 0xfb224c}
GUEST_TURBOFAN = re.compile(r"completed optimizing.*smpHot.*TURBOFAN")


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def verify_fixtures(args):
    root = args.workspace / "panel-root"
    modules = root / "opt/bench/webpack/node_modules"
    node_image = args.store / ".fiberpod/images/arm64@docker.io_library_node_16-bullseye-slim"
    gcc_image = args.store / ".fiberpod/images/arm64@docker.io_library_gcc_13-bookworm"
    staged = args.store / "podish-native-gap-input"
    checks = {}
    if any(workload in args.workloads for workload in ("phase", "cold")):
        checks.update({
            "node-14": (root / "opt/bench/node", "50e0d6f7ebd0637769715433d10bde9d02034971bc985ef2cdab889bd9cdc99f"),
            "frozen-minify": (root / "opt/nested-training/minify.cjs", "97443b04badc906cc9732e350e99a0988614f9ccb1b60ea88259e44112ad8f35"),
            "minify-phases": (args.node_runner.with_name("minify-phases.cjs"), "093489aed324313395efcad2fa2aa667e2cece3415af94019254164e9d88b24c"),
            "fast-deep-equal": (modules / "fast-deep-equal/index.js", "eb469e206280321a3878f2335ec98aa2104a155079d8ed83a23029098dccd215"),
            "terser": (modules / "terser/dist/bundle.min.js", "f116f65dccf5ced7e36011b92caedc54b0c905294dd8e9b73aca1c8bb8f11a21"),
        })
    if "workers" in args.workloads:
        checks.update({
            "node-16": (node_image / "usr/local/bin/node", "d09c34f17626ab66c8906508a831ea91dab4e5982b20c4d7a567ceaed42121bb"),
            "shared-node": (staged / "shared-node.js", "1261925aa415c5d06f0ae386556a811fb610abef3172eebec7895fe75876f51f"),
        })
    if "coremark" in args.workloads:
        checks["coremark"] = (args.coremark_root / "coremark", "a1e25354dca775e84b0c358325104a8ac9e6413eaef7bf39ffc8f2bbe553e88f")
    if "cc1" in args.workloads:
        checks.update({
            "cc1": (gcc_image / "usr/local/libexec/gcc/aarch64-linux-gnu/13.5.0/cc1", "c06cd58cc8b785ed1741862df5ea47b6cf10f55a452795143cb0d09bcc2eabe3"),
            "deflate.i": (staged / "deflate.i", "c39752f7224289931821063c09a0c87d68c3234e33e709d5c6f1a38bd17dba0b"),
        })
    verified = {}
    for name, (path, expected) in checks.items():
        actual = digest(path)
        if actual != expected:
            raise RuntimeError(f"SHA-256 mismatch for {path}: {actual}")
        verified[name] = actual
    return verified


def read_counts(path):
    with path.open(newline="") as stream:
        reader = csv.DictReader(stream)
        rows = {
            (int(row["pc"], 16), row["mode"]): {
                key: int(value) for key, value in row.items() if key not in ("pc", "mode")
            }
            for row in reader
            if int(row["pc"], 16) in SCANNER_PCS
        }
        zero = {key: 0 for key in reader.fieldnames if key not in ("pc", "mode")}
    for pc in SCANNER_PCS:
        if not any((pc, mode) in rows for mode in ("interp", "jit")):
            raise RuntimeError(f"Scanner PC {pc:#x} is missing from {path}")
    return {hex(pc): {mode: rows.get((pc, mode), zero) for mode in ("interp", "jit")} for pc in sorted(SCANNER_PCS)}


def observe_node(args, workload, cli, stem, env):
    capture = "jit" if args.capture == "scheduler" else "wall"
    command = [sys.executable, str(args.node_runner), "podish", workload, capture, str(stem),
               "--workspace", str(args.workspace), "--runtime", str(args.runtime), "--vm-root", args.vm_root,
               "--cli", str(cli)]
    if args.jit_mode != "default":
        command.extend(("--jit-mode", args.jit_mode))
    for name, value in env.items():
        command.extend(("--env", name, value))
    subprocess.run(command, check=True)
    result = json.loads((stem / "result.json").read_text())
    result["launch_wall_s"] = result.pop("wall_s")
    if workload == "phase":
        phase = result["phases"][0]
        entry, ready, first, end = (phase[key] for key in ("entryMs", "readyMs", "firstMs", "endMs"))
        if not 0 < entry < ready < first <= end:
            raise RuntimeError(f"invalid Node phase timings: {phase}")
        result.update(node_start_s=entry / 1000, js_module_setup_s=(ready - entry) / 1000,
                      minify_s=(first - ready) / 1000, work_s=first / 1000)
    if workload == "workers":
        log = (stem / "run.log").read_text()
        markers = ("smp-node version=v16.20.2 arch=arm64", "smp-work-end rounds=256")
        if not (all(marker in log.splitlines() for marker in markers)
                and re.search(r"^smp-work-start pid=\d+ workers=4$", log, re.M)
                and GUEST_TURBOFAN.search(log)):
            raise RuntimeError("missing Node worker start, completion or TurboFan marker")
        result["work_s"] = result["work_ns"][0] / 1e9
    return result


def summarize(rows):
    complete = [row["observations"] for row in rows if set(row["observations"]) == set(ARMS)]
    if not complete:
        return {}
    result = {}
    for field in ("launch_wall_s", "work_s", "node_start_s", "js_module_setup_s", "minify_s",
                  "process_user_s", "process_system_s", "llvm_worker_cpu_s"):
        if field not in complete[0]["control"]:
            continue
        ratios = [row["candidate"][field] / row["control"][field] for row in complete]
        result[field] = {
            "control_median": median(row["control"][field] for row in complete),
            "candidate_median": median(row["candidate"][field] for row in complete),
            "paired_ratios": ratios,
            "paired_ratio_median": median(ratios),
            "paired_ratio_range": [min(ratios), max(ratios)],
        }
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("repo", "workspace", "runtime", "control", "candidate", "node-runner", "gcc-runner", "output"):
        parser.add_argument(f"--{name}", type=lambda path: Path(path).resolve(), required=True)
    parser.add_argument("--capture", choices=("release", "counts", "scheduler"), default="release")
    parser.add_argument("--jit-mode", choices=("default", "region", "exact"), default="default")
    parser.add_argument("--workloads", choices=WORKLOADS, nargs="+", default=list(WORKLOADS))
    parser.add_argument("--pairs", type=int, default=6)
    parser.add_argument("--first", choices=ARMS, default="control", help="first arm in the initial pair")
    parser.add_argument("--lock", type=Path, default=Path("/tmp/x86emu-agsci-benchmark.lock"))
    args = parser.parse_args()
    if args.pairs < 1 or len(set(args.workloads)) != len(args.workloads):
        parser.error("provide at least one pair and a list of distinct workloads")
    if args.capture == "counts" and args.workloads != ["phase"]:
        parser.error("use --workloads phase for Scanner counters")
    args.store = args.runtime / "store"
    args.dotnet = args.runtime / "sdk11/dotnet"
    args.coremark_root = args.workspace / "coremark-root"
    args.vm_root = (args.workspace / "vm.path").read_text().strip()
    args.repeat_cc1 = 1
    args.frozen_cli = args.candidate_cli = None
    apps = runpy.run_path(str(args.repo / "tests/aarch64/native-gap-apps.py"))
    gcc = runpy.run_path(str(args.gcc_runner))
    cli = {"control": args.control, "candidate": args.candidate}
    packages = {arm: {name: digest(path.with_name(name)) for name in (path.name, "Fiberish.Core.dll", "libfibercpu.dylib")}
                for arm, path in cli.items()}
    differing = {name for name in packages["control"] if packages["control"][name] != packages["candidate"][name]}
    if differing != {"libfibercpu.dylib"}:
        raise RuntimeError(f"expected packages to differ only in libfibercpu.dylib, got {sorted(differing)}")
    report = {
        "capture": args.capture,
        "jit_mode": args.jit_mode,
        "host": {"cpu": subprocess.check_output(["sysctl", "-n", "machdep.cpu.brand_string"], text=True).strip(),
                 "os": {key: value.strip() for key, value in (line.split(":", 1) for line in
                        subprocess.check_output(["sw_vers"], text=True).splitlines())},
                 "power": subprocess.check_output(["pmset", "-g", "batt"], text=True).splitlines()[0]},
        "fixture_sha256": verify_fixtures(args),
        "package_sha256": packages,
        "workloads": {},
    }
    args.output.mkdir(parents=True, exist_ok=False)
    ranges = args.output / "scanner-ranges.txt"
    if args.capture == "counts":
        ranges.write_text("0xfb21a8 0xfb2250\n")
        report["guest_range"] = ["0xfb21a8", "0xfb2250"]
    with apps["benchmark_lock"](args.lock):
        initial_order = ARMS if args.first == "control" else ARMS[::-1]
        for workload in args.workloads:
            rows = []
            report["workloads"][workload] = {"pairs": rows}
            for trial in range(args.pairs):
                order = initial_order if trial % 2 == 0 else initial_order[::-1]
                records = {}
                rows.append({"trial": trial, "order": order, "observations": records})
                for arm in order:
                    stem = args.output / f"{workload}-{trial:02}-{arm}"
                    env = {}
                    counts = stem.with_suffix(".csv")
                    scheduler = stem.with_suffix(".scheduler.csv")
                    if args.capture == "counts":
                        env.update(FIBERCPU_ARM_PATH_RANGES=str(ranges), FIBERCPU_ARM_PATH_COUNTS=str(counts))
                    if workload in ("phase", "cold", "workers"):
                        record = observe_node(args, workload, cli[arm], stem, env)
                        scheduler = stem / "scheduler.csv"
                    else:
                        args.cli = cli[arm]
                        if args.capture == "scheduler":
                            env["FIBERCPU_LLVM_JIT_SCHEDULER_TRACE"] = str(scheduler)
                        mode = "default" if args.jit_mode == "region" else args.jit_mode
                        record = gcc["observe"](args, apps, workload, mode, env, stem.with_suffix(".log"))
                    if args.capture == "counts":
                        record["scanner"] = read_counts(counts)
                    if args.capture == "scheduler":
                        cpu = [int(line.split(",")[1]) for line in scheduler.read_text().splitlines()
                               if line.startswith("worker_cpu_ns,")]
                        if not cpu:
                            raise RuntimeError(f"no LLVM worker CPU readings: {scheduler}")
                        record["llvm_worker_cpu_s"] = sum(cpu) / 1e9
                    records[arm] = record
                    print(workload, trial, arm, {key: record[key] for key in ("work_s", "launch_wall_s") if key in record}, flush=True)
                    if args.capture != "counts":
                        report["workloads"][workload]["summary"] = summarize(rows)
                    (args.output / "results.json").write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    main()
