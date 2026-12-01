#!/usr/bin/env python3
"""Collect GCC matched-PC runs using the pinned deflate.i and zlib fixtures."""
import argparse
import json
from pathlib import Path
import runpy
from types import SimpleNamespace

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("probe_root", type=Path)
parser.add_argument("phase", choices=("baseline", "counts", "dump"))
parser.add_argument("workloads", nargs="+", choices=("cc1", "zlib-j4"))
parser.add_argument("--pairs", type=int, default=1)
parser.add_argument("--ranges", type=Path)
parser.add_argument("--repeat", type=int, default=1)
parser.add_argument("--modes", nargs="+", default=["default", "off"], choices=("default", "off", "exact"))
args = parser.parse_args()

probe = args.probe_root.resolve()
prior_native = Path("/private/tmp/podish-arm64-native-gap.9qkwpxuT")
prior_profile = Path("/tmp/podish-gcc-native-profile")
runtime = Path("/private/tmp/podish-aarch64-smp.h3tBaM3i")
baseline = Path("/private/tmp/a64-perl-profile.MLsNLIxO/integration/candidate-cli")
run_config = SimpleNamespace(
    cli=(baseline if args.phase == "baseline" else probe / "cli") / "Podish.Cli.dll",
    dotnet=runtime / "sdk11/dotnet",
    store=runtime / "store",
    repeat_cc1=args.repeat,
    frozen_cli=None,
    candidate_cli=None,
)
legacy = runpy.run_path(str(prior_profile / "run-pipeline.py"))
apps = runpy.run_path(str(prior_native / "src/tests/aarch64/native-gap-apps.py"))
out = probe / "captures" / args.phase
out.mkdir(parents=True, exist_ok=True)
results = []
for workload in args.workloads:
    for trial in range(args.pairs):
        for mode in args.modes if trial % 2 == 0 else reversed(args.modes):
            name = f"{workload}-{mode}-trial{trial}"
            env = {}
            if args.phase != "baseline":
                env["FIBERCPU_ARM_PATH_RANGES"] = str((args.ranges or probe / "cc1-ranges.txt").resolve())
            if args.phase == "counts":
                env["FIBERCPU_ARM_PATH_COUNTS"] = str(out / f"{name}.csv")
            if args.phase == "dump":
                dump = out / name
                dump.mkdir(exist_ok=True)
                env["FIBERCPU_ARM_PATH_DUMP"] = str(dump)
            data = legacy["observe"](run_config, apps, workload, mode, env, out / f"{name}.log")
            results.append({"workload": workload, "phase": args.phase, "mode": mode, "trial": trial, **data})
            (out / ("-".join(args.workloads) + ".json")).write_text(json.dumps(results, indent=2) + "\n")
            print(name, data, flush=True)
