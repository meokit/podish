#!/usr/bin/env python3
"""Validate two default-region Podish packages on the frozen application fixtures."""

import argparse
from argparse import Namespace
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
from statistics import median


WORKLOADS = ("zlib-j1", "zlib-j4", "node-workers", "node-async", "perl-frozen", "perl-resident",
             "gzip", "coremark", "coremark-clang")
ARMS = ("control", "candidate")
CC1_INPUT = "c39752f7224289931821063c09a0c87d68c3234e33e709d5c6f1a38bd17dba0b"
CC1_ASSEMBLY = "2c84254f7c04026567dc614742fdeeac42a787c9c7b5065a250841628b81f1e9"


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def package(cli):
    return {name: digest(cli.parent / name) for name in (cli.name, "Fiberish.Core.dll", "libfibercpu.dylib")}


def test_result(log):
    data = log.read_text()
    status = re.search(r"(\d+) tests failed out of (\d+)", data)
    if not status or int(status[1]) or not int(status[2]):
        raise RuntimeError(f"incomplete or failed native test suite in {log}")
    return {"passed": int(status[2]), "total": int(status[2]), "log_sha256": digest(log)}


def observe(args, apps, panel, perl, workload, cli):
    if workload.startswith("perl-"):
        case = workload.removeprefix("perl-")
        config = Namespace(rootfs=args.panel_root, dotnet=args.dotnet, cli=cli, action="timing",
                           manifest=args.perl_manifest, case=case, rounds=12 if case == "resident" else 1,
                           podish_batch=1 if case == "resident" else 3, timeout=420)
        result = perl["podish_arm"](config, "default")
        return {"work_s": result["per_call_ms"] / 1000, "launch_wall_s": result["launch_s"],
                "batch": result["batch"], "rounds": config.rounds, "stdout_sha256": result["sha256"]}

    if workload == "gzip":
        case = next(case for case in panel["workload_cases"](args.panel_manifest) if case["id"] == "gzip")
        batch = 5
        result = panel["measure_podish"](Namespace(cli=cli, dotnet=args.dotnet, rootfs=args.panel_root),
                                         [dict(case, repetitions=batch)], "default", cli)
        return {"work_s": result["work_ms"]["gzip"] / 1000, "launch_wall_s": result["launch_wall_s"],
                "batch": batch, "stdout_sha256": case["sha256"]}

    config = Namespace(cli=cli, dotnet=args.dotnet, store=args.store, coremark_root=args.coremark_root)
    result = apps["measure_podish"](config, workload, "default")
    log = result.pop("log")
    result["log_sha256"] = hashlib.sha256(log.encode()).hexdigest()
    if workload.startswith("zlib"):
        result["archive_and_self_test"] = True
    elif workload.startswith("node"):
        result["concurrent_turbofan_completed"] = True
    return result


def verify_ftime_report(args, apps):
    command = [str(args.dotnet), str(args.candidate), "run", "--rm", "--log-driver", "none", "--vcpus", "1",
               "--fs-backend", "overlay-tmpfs", "--platform", "linux/arm64", "-v",
               "./podish-native-gap-input:/benchmark:ro", apps["GCC_IMAGE"], "--", "/usr/bin/env", "CC1_TIME_REPORT=1",
               "/bin/bash", "/benchmark/cc1-phases.sh", "run", "/benchmark/deflate.i", "optimize", "1"]
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(("FIBERCPU_", "PODISH_", "DYLD_", "DOTNET_STARTUP_HOOKS"))}
    env.update(PODISH_SKIP_BLOCKS_EXPORT="1", DOTNET_TieredCompilation="0", LC_ALL="C")
    elapsed, log = apps["run"](command, args.store, env)
    total = re.search(r"^\s*TOTAL\s*:\s*[^\n]+", log, re.M)
    if (f"{CC1_INPUT}  /benchmark/deflate.i" not in log or f"{CC1_ASSEMBLY}  ./deflate-1.s" not in log or
            not total or not re.search(r"^cc1-optimize-j1=[\d.]+ [\d.]+ [\d.]+$", log, re.M)):
        raise RuntimeError(f"cc1 -ftime-report acceptance failed\n{log}")
    return {"passed": True, "launch_wall_s": elapsed, "input_sha256": CC1_INPUT, "assembly_sha256": CC1_ASSEMBLY,
            "total": total[0].strip()}


def summarize(rows):
    pairs = [row["arms"] for row in rows if not row["warmup"]]
    if not pairs:
        return {}
    summary = {}
    for key in ("work_s", "launch_wall_s"):
        if key not in pairs[0]["control"]:
            continue
        values = {arm: [pair[arm][key] for pair in pairs] for arm in ARMS}
        ratios = [candidate / control for control, candidate in zip(values["control"], values["candidate"], strict=True)]
        summary[key] = {"control_median": median(values["control"]), "candidate_median": median(values["candidate"]),
                        "candidate_over_control": median(ratios), "paired_range": [min(ratios), max(ratios)]}
    return summary


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("repo", "dotnet", "store", "panel-root", "panel-manifest", "coremark-root", "control", "candidate",
                   "perl-runner", "perl-manifest", "control-tests", "candidate-tests", "build-cache", "source-patch", "output"):
        parser.add_argument(f"--{option}", type=Path, required=True)
    parser.add_argument("--workloads", nargs="+", choices=WORKLOADS, default=WORKLOADS)
    parser.add_argument("--pairs", type=int, default=2)
    parser.add_argument("--warmups", type=int, default=0)
    parser.add_argument("--lock", type=Path, default=Path("/tmp/x86emu-agsci-benchmark.lock"))
    args = parser.parse_args()
    if args.pairs < 2 or args.warmups < 0:
        parser.error("at least two measured pairs and zero or more warmups are required")

    apps = runpy.run_path(str(args.repo / "tests/aarch64/native-gap-apps.py"))
    panel = runpy.run_path(str(args.repo / "tests/aarch64/native-gap-panel.py"))
    perl = runpy.run_path(str(args.perl_runner))
    packages = {arm: package(getattr(args, arm)) for arm in ARMS}
    if packages["control"]["libfibercpu.dylib"] == packages["candidate"]["libfibercpu.dylib"]:
        raise RuntimeError("native library hashes match")
    for binary in (args.control.name, "Fiberish.Core.dll"):
        if packages["control"][binary] != packages["candidate"].get(binary):
            raise RuntimeError(f"managed package mismatch in {binary}")
    report = {
        "control_revision": "cf4ee31ebb0d7e2647536708df24a7ff301b2a7e",
        "source_patch_sha256": digest(args.source_patch),
        "source_patch_files": re.findall(r"^diff --git a/(.*?) b/", args.source_patch.read_text(), re.M),
        "shared_cmake_cache_sha256": digest(args.build_cache),
        "packages": packages,
        "native_tests": {arm: test_result(getattr(args, f"{arm}_tests")) for arm in ARMS},
        "staged_app_fixtures": {name: digest(args.store / "podish-native-gap-input" / name)
                                for name in ("zlib-1.3.1.tar.gz", "acceptance-node.js", "shared-node.js")},
        "coremark_elfs": {name: digest(args.coremark_root / name) for name in ("coremark", "coremark-clang")},
        "workloads": {},
    }
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with apps["benchmark_lock"](args.lock):
        report["candidate_cc1_ftime_report"] = verify_ftime_report(args, apps)
        print("candidate cc1 -ftime-report", report["candidate_cc1_ftime_report"], flush=True)
        for workload in args.workloads:
            rows = []
            report["workloads"][workload] = {"rows": rows}
            for trial in range(-args.warmups, args.pairs):
                order = ARMS if trial % 2 == 0 else ARMS[::-1]
                results = {}
                for arm in order:
                    results[arm] = observe(args, apps, panel, perl, workload, getattr(args, arm))
                    print(workload, trial, arm, results[arm], flush=True)
                rows.append({"trial": trial, "warmup": trial < 0, "order": order, "arms": results})
                report["workloads"][workload]["summary"] = summarize(rows)
                args.output.write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    main()
