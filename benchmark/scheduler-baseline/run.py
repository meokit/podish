#!/usr/bin/env python3
"""Serial, bounded baseline measurements. Outputs raw JSON + host aggregate metadata.
Never starts Chromium or a full guest. Existing diagnostic executable is required.
"""
import argparse
import hashlib
import json
import os
import pathlib
import platform
import random
import resource
import subprocess
import time

p = argparse.ArgumentParser()
p.add_argument("--dotnet", required=True, type=pathlib.Path)
p.add_argument("--prepared", required=True, type=pathlib.Path)
p.add_argument("--repeats", type=int, default=5)
p.add_argument("--seed", type=int, default=20261208)
args = p.parse_args()
assert 1 <= args.repeats <= 10
root = pathlib.Path(__file__).resolve().parents[2]
base = args.prepared.resolve()
out = base / "trials"
out.mkdir(exist_ok=False)
exe = base / "app/bin/Release/net12.0/Podish.Benchmarks.dll"

def safe_cmd(argv):
    try:
        return subprocess.check_output(argv, text=True, stderr=subprocess.DEVNULL).strip()
    except (FileNotFoundError, subprocess.CalledProcessError):
        return None

def activity():
    # Aggregate CPU usage only; no usernames, process IDs, full paths or command lines.
    totals = dict(chrome=0., compiler=0., dotnet=0., node=0., other=0.)
    for line in (safe_cmd(["ps", "-Ao", "%cpu,comm"]) or "").splitlines()[1:]:
        try:
            cpu, command = line.split(None, 1)
            name = pathlib.Path(command).name.lower()
            key = ("chrome" if "chrome" in name or "chromium" in name else
                   "compiler" if name.startswith(("clang", "cc1", "ninja", "cmake", "rustc")) else
                   "dotnet" if "dotnet" in name else "node" if name == "node" else "other")
            totals[key] += float(cpu)
        except ValueError:
            pass
    return dict(loadavg=os.getloadavg(), cpu=totals)

cases = [("fair", n, "equal", 400000, "trace") for n in (2,4,8,16,32)]
cases += [("fair", n, v, 400000, "trace") for n in (2,4,8) for v in ("sys1","sys16")]
cases += [("fair", 4, "tty", 400000, "trace"), ("fair", 8, "equal", 400000, "off")]
cases += [("io", n, v, 24, "trace") for n in (0,2,4,8,16) for v in ("5ms","20ms","burst")]
cases += [("callback", n, v, 24, "trace") for n in (0,2,8,16) for v in ("5ms","burst")]
cases += [("timer", n, "10ms", 24, "trace") for n in (0,4,16)]
cases += [("futex", 2, "turns", 500, "trace")]
env = {
    "repo_commit": safe_cmd(["git", "-C", str(root), "rev-parse", "HEAD"]),
    "production_diff_vs_43beb6ff": safe_cmd(["git", "-C", str(root), "diff", "--stat", "43beb6ff", "--",
                                            "Fiberish.Core", "Fiberish.X86", "libfibercpu", "Directory.Build.props"]),
    "platform": platform.system(), "release": platform.release(), "architecture": platform.machine(),
    "hardware": {k: safe_cmd(["sysctl", "-n", k]) for k in
                 ("hw.model","hw.ncpu","hw.memsize","machdep.cpu.brand_string")},
    "sdk": safe_cmd([str(args.dotnet.resolve()), "--version"]),
    "runtime": safe_cmd([str(args.dotnet.resolve()), "--list-runtimes"]),
    "seed": args.seed, "repeats": args.repeats, "cases": cases,
    "artifacts": {f.name: hashlib.sha256(f.read_bytes()).hexdigest()
                  for f in sorted(exe.parent.iterdir()) if f.is_file()},
    "harness_sources": {f.name: hashlib.sha256(f.read_bytes()).hexdigest()
                        for f in pathlib.Path(__file__).parent.iterdir() if f.is_file()},
}
(out / "environment.json").write_text(json.dumps(env, indent=2) + "\n")
rng = random.Random(args.seed)
order = 0
with (out / "manifest.jsonl").open("w") as manifest:
    for rep in range(args.repeats):
        mixed = cases.copy()
        rng.shuffle(mixed)
        for kind, n, variant, amount, trace in mixed:
            seed = args.seed + rep
            name = f"{order:03d}-{kind}-{n}-{variant}-{trace}-r{rep}"
            argv = [str(args.dotnet.resolve()), str(exe), kind, str(n), variant, str(amount), str(seed), trace]
            meta = dict(name=name, case=[kind,n,variant,amount,trace], rep=rep, seed=seed, start_activity=activity())
            started = time.monotonic()
            before = resource.getrusage(resource.RUSAGE_CHILDREN)
            with (out / (name + ".json")).open("w") as result, (out / (name + ".stderr")).open("w") as error:
                try:
                    completed = subprocess.run(argv, cwd=base, stdout=result, stderr=error, timeout=22)
                    meta["rc"] = completed.returncode
                except subprocess.TimeoutExpired:
                    meta["rc"] = "timeout"
            after = resource.getrusage(resource.RUSAGE_CHILDREN)
            meta.update(elapsed_s=time.monotonic()-started,
                        host_child_cpu_s=after.ru_utime+after.ru_stime-before.ru_utime-before.ru_stime,
                        end_activity=activity())
            manifest.write(json.dumps(meta) + "\n")
            manifest.flush()
            print(name, meta["rc"], round(meta["elapsed_s"], 3), flush=True)
            order += 1
            # Brief idle gap between trials; single child at any time.
            time.sleep(.04)
