#!/usr/bin/env python3
"""Compare AArch64 region optimizer variants on the frozen GCC fixtures."""

import argparse
from contextlib import nullcontext
import json
import os
from pathlib import Path
import re
import runpy
from statistics import median


APPS_RUNNER = Path("tests/aarch64/native-gap-apps.py")
ROOT = next((path for path in Path(__file__).resolve().parents if (path / APPS_RUNNER).is_file()), None)
DEF_INPUT = "c39752f7224289931821063c09a0c87d68c3234e33e709d5c6f1a38bd17dba0b"
DEF_ASSEMBLY = "2c84254f7c04026567dc614742fdeeac42a787c9c7b5065a250841628b81f1e9"
VARIANTS = ("default", "no-gvn", "light", "O1", "O0", "exact", "off", "frozen", "candidate", "workers4", "hot256")


def observe(args, apps, workload, variant, guest_env, profile):
    cli = {"frozen": args.frozen_cli, "candidate": args.candidate_cli}.get(variant, args.cli)
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(("FIBERCPU_", "PODISH_", "DYLD_", "DOTNET_STARTUP_HOOKS"))}
    env.update(PODISH_SKIP_BLOCKS_EXPORT="1", DOTNET_TieredCompilation="0", LC_ALL="C")
    if variant in ("no-gvn", "light"):
        env["FIBERCPU_GCC_REGION_PIPELINE"] = variant
    settings = []
    if variant in ("O0", "O1"):
        settings.append(f"-XX:LlvmPipeline={variant}")
    if variant in ("exact", "off"):
        settings.append(f"-XX:JitMode={variant}")
    if variant == "workers4":
        settings.append("-XX:JitWorkers=4")
    if variant == "hot256":
        settings.append("-XX:JitHotThreshold=256")
    if guest_env:
        env.update(guest_env)
    if workload == "cc1":
        root_name, cpus = "gcc", 1
        guest = ["/bin/bash", "/benchmark/cc1-phases.sh", "run", "/benchmark/deflate.i", "optimize", "1"]
        if args.repeat_cc1 > 1:
            guest = ["/bin/bash", "-ec", 'for ((round = 0; round < $1; ++round)); do "${@:2}"; done',
                     "repeat-cc1", str(args.repeat_cc1), *guest]
    else:
        root_name, cpus, guest = apps["command_for"](workload)
    if root_name == "coremark":
        rootfs = ["--rootfs", str(args.coremark_root)]
    else:
        image = apps["GCC_IMAGE"] if root_name == "gcc" else apps["NODE_IMAGE"]
        rootfs = ["--fs-backend", "overlay-tmpfs", "--platform", "linux/arm64", "-v",
                  "./podish-native-gap-input:/benchmark:ro", image]
    cmd = [str(args.dotnet), str(cli), "run", "--rm", "--log-driver", "none", "--vcpus", str(cpus),
           *settings, *rootfs, "--", *guest]
    launch, log = apps["run"](cmd, args.store, env)
    if profile is not None:
        profile.write_text(log, encoding="utf-8")
    if workload != "cc1":
        result = apps["inspect"](workload, launch, log)
        result.pop("log")
        return result
    if (log.count(f"{DEF_INPUT}  /benchmark/deflate.i") != args.repeat_cc1 or
            log.count(f"{DEF_ASSEMBLY}  ./deflate-1.s") != args.repeat_cc1):
        raise RuntimeError(f"cc1 fixture digest mismatch\n{log}")
    timings = re.findall(r"^cc1-optimize-j1=([\d.]+) ([\d.]+) ([\d.]+)$", log, re.M)
    if len(timings) != args.repeat_cc1:
        raise RuntimeError(f"missing cc1 work timer\n{log}")
    rounds = [list(map(float, timing)) for timing in timings]
    wall, user, system = map(sum, zip(*rounds))
    result = {"work_s": wall, "launch_wall_s": launch, "cc1_user_s": user, "cc1_system_s": system,
              "assembly_sha256": DEF_ASSEMBLY}
    if args.repeat_cc1 > 1:
        result["cc1_round_wall_user_system_s"] = rounds
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", type=Path, default=ROOT, required=ROOT is None)
    parser.add_argument("--dotnet", type=Path, required=True)
    parser.add_argument("--cli", type=Path, required=True)
    parser.add_argument("--frozen-cli", type=Path)
    parser.add_argument("--candidate-cli", type=Path)
    parser.add_argument("--store", type=Path, required=True)
    parser.add_argument("--coremark-root", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--workloads", nargs="+", default=["cc1"],
                        choices=("cc1", "zlib-j1", "zlib-j4", "coremark", "coremark-clang", "node-async", "node-workers"))
    parser.add_argument("--variants", nargs="+", default=["default", "no-gvn", "light"], choices=VARIANTS)
    parser.add_argument("--pairs", type=int, default=2)
    parser.add_argument("--warmup", type=int, default=1)
    parser.add_argument("--repeat-cc1", type=int, default=1)
    parser.add_argument("--profile", choices=("worker", "retired", "guest-pc"))
    parser.add_argument("--profile-dir", type=Path)
    parser.add_argument("--lock", type=Path)
    args = parser.parse_args()
    if "frozen" in args.variants and args.frozen_cli is None:
        parser.error("the frozen variant requires --frozen-cli")
    if "candidate" in args.variants and args.candidate_cli is None:
        parser.error("the candidate variant requires --candidate-cli")
    if any(w.startswith("coremark") for w in args.workloads) and args.coremark_root is None:
        parser.error("the CoreMark guards require --coremark-root")
    if bool(args.profile) != bool(args.profile_dir):
        parser.error("provide --profile and --profile-dir together")
    if args.repeat_cc1 < 1 or args.pairs < 1 or args.warmup < 0:
        parser.error("repeat count and pairs must be positive, and warmup must be nonnegative")
    apps = runpy.run_path(str(args.repo / APPS_RUNNER))
    report = {}
    with apps["benchmark_lock"](args.lock) if args.lock else nullcontext():
        for workload in args.workloads:
            records = []
            report[workload] = {"pairs": records}
            for trial in range(-args.warmup, args.pairs):
                row = {"trial": trial, "observations": {}}
                arms = args.variants if trial % 2 == 0 else list(reversed(args.variants))
                for arm in arms:
                    env = {}
                    profile_log = None
                    if args.profile:
                        args.profile_dir.mkdir(parents=True, exist_ok=True)
                        stem = f"{workload}-{arm}-trial{trial}"
                        profile_log = args.profile_dir / f"{stem}.log"
                        trace = args.profile_dir / f"{stem}.csv"
                        key = {"worker": "FIBERCPU_LLVM_JIT_SCHEDULER_TRACE", "retired": "FIBERCPU_ARM_JIT_PROFILE",
                               "guest-pc": "FIBERCPU_GCC_GUEST_PROFILE"}[args.profile]
                        env[key] = str(trace.resolve())
                    result = observe(args, apps, workload, arm, env, profile_log)
                    row["observations"][arm] = result
                    print(workload, trial, arm, result, flush=True)
                records.append(row)
                measured = [r["observations"] for r in records if r["trial"] >= 0]
                if measured:
                    first = args.variants[0]
                    report[workload]["summary"] = {
                        field: {
                            arm: {
                                "median": median(r[arm][field] for r in measured),
                                "paired_ratios_to_first_arm": [r[arm][field] / r[first][field] for r in measured],
                            }
                            for arm in args.variants
                        }
                        for field in ("work_s", "launch_wall_s")
                    }
                args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
