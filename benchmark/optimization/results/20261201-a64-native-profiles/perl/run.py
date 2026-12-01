#!/usr/bin/env python3
"""Time and profile the frozen AArch64 Perl workload on Podish and OrbStack."""

import argparse
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
from statistics import median
import subprocess
import time


DIR = Path(__file__).resolve().parent
DEFAULT_MANIFEST = DIR / "workloads.json"
if not DEFAULT_MANIFEST.is_file() and len(DIR.parents) >= 5:
    DEFAULT_MANIFEST = DIR.parents[4] / "benchmark/optimization/results/20261126-joint-ranking/blind/workloads.json"
CASE_ID = "blind-perl-groups"
WORKDIR = "/opt/fiber-joint-blind-v1"
SCRATCH = ".perl-native-profile"
INPUT_HASH = "d0b9f472ebdaca6e1ec749e37bdfdc44ae8cfc3d4310f92b985b630cbf4176ed"
PERL_HASH = "a6097f7672f78105082b665344a2deef7f26be89833dc170fa573c0c64deba2b"
RUNTIME = ("/usr/bin/perl", "/lib/aarch64-linux-gnu/libc.so.6",
           "/lib/aarch64-linux-gnu/libm.so.6", "/lib/ld-linux-aarch64.so.1",
           "/usr/lib/aarch64-linux-gnu/libcrypt.so.1")
HOST_SETTINGS = {
    "default": [],
    "off": ["-XX:JitMode=off"],
    "exact": ["-XX:JitMode=exact"],
    "candidate": [],
}
CACHE_LAYOUTS = ("direct256", "hash256", "direct1024", "hash1024")
HOST_SETTINGS.update({layout: [] for layout in CACHE_LAYOUTS})


def hash_file(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def rooted(root, path):
    path = root / path.lstrip("/")
    return root / os.readlink(path).lstrip("/") if path.is_symlink() and os.readlink(path).startswith("/") else path


def frozen_case(args):
    return next(case for case in json.loads(args.manifest.read_text()) if case["id"] == CASE_ID)


def compile_command(args):
    case = frozen_case(args)
    perl, option, code, input_path = shlex.split(case["shell"])
    assert (perl, option, input_path, case["cwd"]) == ("/usr/bin/perl", "-ne", "records.txt", WORKDIR)
    if args.case == "startup":
        input_path = "/dev/null"
    if args.case == "scan":
        code = ""
    if args.case == "resident":
        code = f'BEGIN {{ @ARGV = ("records.txt") x {args.rounds}; }} ' + code
        return [perl, option, code]
    return [perl, option, code, input_path]


def expected_digest(args, work):
    frozen = frozen_case(args)["sha256"]
    if args.case == "frozen":
        return frozen
    if args.case == "scan":
        return hashlib.sha256(b"").hexdigest()
    if args.case == "startup":
        output = "".join(f"{g:02} 0 0\n" for g in range(97)).encode()
        return hashlib.sha256(output).hexdigest()
    counts = [0] * 97
    sums = [0] * 97
    for row in (work / "records.txt").read_bytes().splitlines():
        _, group, amount, _ = row.split(b"|")
        group, amount = int(group), int(amount)
        if amount % 3:
            counts[group] += 1
            sums[group] += amount
    single = "".join(f"{g:02} {counts[g]} {sums[g]}\n" for g in range(97)).encode()
    if hashlib.sha256(single).hexdigest() != frozen:
        raise RuntimeError("independent reference disagrees with frozen output")
    repeated = "".join(f"{g:02} {counts[g] * args.rounds} {sums[g] * args.rounds}\n" for g in range(97)).encode()
    return hashlib.sha256(repeated).hexdigest()


def arm_metadata(root):
    work = root / WORKDIR.lstrip("/")
    inputs = {path: hash_file(rooted(root, path)) for path in RUNTIME}
    inputs[f"{WORKDIR}/records.txt"] = hash_file(work / "records.txt")
    if inputs["/usr/bin/perl"] != PERL_HASH or inputs[f"{WORKDIR}/records.txt"] != INPUT_HASH:
        raise RuntimeError(f"unexpected frozen fixture under {root}: {inputs}")
    return inputs


def shell_script(args, batch, preload):
    command = shlex.join(compile_command(args))
    if preload:
        cpu = "PERL_PC_CPU_TIMER=1 " if args.cpu_timer else ""
        command = (f"{cpu}PERL_PC_INTERVAL_US={args.interval} "
                   f"LD_PRELOAD={WORKDIR}/{SCRATCH}/pc-sampler.so {command}")
    return "\n".join([
        "set -eu",
        "export LC_ALL=C LANG=C TZ=UTC",
        "unset PERL5LIB PERL5OPT PERL_UNICODE PERL_HASH_SEED PERL_PERTURB_KEYS LD_PRELOAD LD_LIBRARY_PATH",
        "cd " + WORKDIR,
        f"printf '%s\\n' ready > {SCRATCH}/ready",
        "TIMEFORMAT='perl-work %3R %3U %3S'",
        "time {",
        f"  for ((i=0; i<{batch}; i++)); do",
        f"    ({command}) > {SCRATCH}/output-$i",
        "  done",
        "}",
    ])


def checked_shell(args, command, root, batch, env, cwd=None, host_sample=None):
    work = root / WORKDIR.lstrip("/")
    scratch = work / SCRATCH
    scratch.mkdir(exist_ok=True)
    (scratch / "ready").unlink(missing_ok=True)
    for old in scratch.glob("*.pcs"):
        old.unlink()
    metadata = arm_metadata(root)
    expected = expected_digest(args, work)
    start = time.monotonic()
    for i in range(batch):
        (scratch / f"output-{i}").touch()
    with (scratch / "log").open("w+") as log:
        with subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
                              env=env, cwd=cwd) as process:
            try:
                if host_sample:
                    while not (scratch / "ready").exists() and process.poll() is None and time.monotonic() - start < 20:
                        time.sleep(0.02)
                    if process.poll() is not None or not (scratch / "ready").exists():
                        raise RuntimeError("Podish exited before the sampling marker")
                    with host_sample.with_suffix(".sample.log").open("w") as sample_log:
                        subprocess.run(["/usr/bin/sample", str(process.pid), str(args.sample_seconds), "1",
                                        "-file", str(host_sample)], check=True, stdout=sample_log,
                                       stderr=subprocess.STDOUT, timeout=args.sample_seconds + 20)
                    perfmap = Path(f"/tmp/perf-{process.pid}.map")
                    if perfmap.is_file():
                        host_sample.with_suffix(".perfmap").write_bytes(perfmap.read_bytes())
                code = process.wait(timeout=args.timeout)
            except BaseException:
                process.kill()
                raise
        elapsed = time.monotonic() - start
        log.seek(0)
        output = log.read()
    if code:
        raise RuntimeError(f"exit {code}:\n{output}")
    match = re.search(r"^perl-work (\d+\.\d+) (\d+\.\d+) (\d+\.\d+)$", output, re.M)
    if not match:
        raise RuntimeError(f"timing marker missing:\n{output}")
    for i in range(batch):
        actual = hash_file(scratch / f"output-{i}")
        if actual != expected:
            raise RuntimeError(f"sample {i}: output {actual}, expected {expected}")
    record = dict(wall_s=float(match[1]), user_s=float(match[2]), system_s=float(match[3]), launch_s=elapsed,
                  per_call_ms=float(match[1]) * 1000 / batch, batch=batch, sha256=expected, inputs=metadata)
    if args.action == "guest-pc":
        files = sorted(scratch.glob("*.pcs"))
        if len(files) != batch:
            raise RuntimeError(f"expected {batch} PC dumps, got {len(files)}:\n{output}")
        record["pc_dumps"] = {path.name: path.read_text() for path in files}
    return record


def native_arm(args):
    preload = args.action == "guest-pc"
    env = dict(PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", HOME="/root",
               USER="root", LOGNAME="root", LC_ALL="C", LANG="C", TZ="UTC")
    command = ["taskset", "-c", args.vm_cpus, "chroot", str(args.vm_root), "/bin/bash", "--noprofile",
               "--norc", "-c", shell_script(args, args.native_batch, preload)]
    if args.action != "native-perf":
        return checked_shell(args, command, args.vm_root, args.native_batch, env)
    work = args.vm_root / WORKDIR.lstrip("/")
    data = work / SCRATCH / "perf.data"
    frequency = ["-c", str(args.perf_period)] if args.perf_period else ["-F", "997"]
    command = [args.perf, "record", "-e", "cpu-clock:u", *frequency, "-o", str(data), "--", *command]
    result = checked_shell(args, command, args.vm_root, args.native_batch, env)
    samples = subprocess.check_output([args.perf, "script", "--symfs", str(args.vm_root), "--show-mmap-events", "-i", str(data),
                                       "-F", "comm,pid,ip,sym,dso"], text=True, env=env)
    result["perf_script"] = samples
    return result


def vm_arm(args):
    command = [str(args.orb), "-m", args.vm, "sudo", "-n", "python3", "/mnt/mac" + str(Path(__file__).resolve()),
               "--native-child", "--vm-root", str(args.vm_root), "--case", args.case, "--rounds", str(args.rounds),
               "--native-batch", str(args.native_batch), "--vm-cpus", args.vm_cpus, "--action", args.action,
               "--interval", str(args.interval), "--perf", args.perf, "--perf-period", str(args.perf_period),
               "--timeout", str(args.timeout),
               "--manifest", "/mnt/mac" + str(args.manifest.resolve())]
    if args.cpu_timer:
        command.append("--cpu-timer")
    process = subprocess.run(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                             text=True, timeout=args.timeout + 30)
    if process.returncode:
        raise RuntimeError(f"VM exit {process.returncode}:\n{process.stdout}")
    return json.loads(process.stdout)


def podish_arm(args, arm):
    cli = args.candidate_cli if arm == "candidate" or arm in CACHE_LAYOUTS else args.cli
    command = [str(args.dotnet), str(cli), "run", "--rm", "--rootfs", str(args.rootfs), "--log-driver", "none",
               "--memory", "1G", "--vcpus", "1", *HOST_SETTINGS[arm], "--", "/bin/bash", "--noprofile", "--norc",
               "-c", shell_script(args, args.podish_batch, args.action == "guest-pc")]
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(("FIBERCPU_", "PODISH_", "DYLD_", "DOTNET_STARTUP_HOOKS"))}
    env.update(PODISH_SKIP_BLOCKS_EXPORT="1", DOTNET_TieredCompilation="0")
    if args.action == "jit":
        env["FIBERCPU_LLVM_JIT_SCHEDULER_TRACE"] = str(args.output.with_suffix(".jit.csv").resolve())
        if args.retired:
            env["FIBERCPU_ARM_JIT_PROFILE"] = str(args.output.with_suffix(".retired.csv").resolve())
    if args.action == "host":
        env["DOTNET_PerfMapEnabled"] = "3"
    if arm in CACHE_LAYOUTS:
        env["FIBERCPU_ARM_INDIRECT_CACHE_LAYOUT"] = arm
    if args.action == "cache":
        path = args.output.with_suffix(".cache.csv").resolve()
        path.unlink(missing_ok=True)
        env["FIBERCPU_ARM_INDIRECT_CACHE_STATS"] = str(path)
    result = checked_shell(args, command, args.rootfs, args.podish_batch, env, cli.parent,
                           args.output.with_suffix(".sample").resolve() if args.action == "host" else None)
    result["package"] = {name: hash_file(cli.parent / name) for name in (cli.name, "libfibercpu.dylib")}
    if args.action == "cache":
        fields = ("capacity", "fold_shift", "probes", "hits", "valid_pc_collision_misses", "inserts")
        rows = [dict(zip(fields, map(int, line.split(",")), strict=True)) for line in path.read_text().splitlines()]
        result["cache"] = {"per_cache": rows, "totals": {field: sum(row[field] for row in rows) for field in fields[2:]}}
    return result


def summarize(pairs, arms):
    median_ms = {arm: median(pair["results"][arm]["per_call_ms"] for pair in pairs) for arm in arms}
    control = "native" if "native" in arms else arms[0]
    ratios = {}
    for arm in arms:
        if arm == control:
            continue
        each = [pair["results"][arm]["per_call_ms"] / pair["results"][control]["per_call_ms"] for pair in pairs]
        ratios[arm] = dict(median=median(each), min=min(each), max=max(each))
    return dict(median_ms=median_ms, ratio_control=control, ratios=ratios)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, default=DEFAULT_MANIFEST)
    parser.add_argument("--rootfs", type=Path)
    parser.add_argument("--vm-root", type=Path)
    parser.add_argument("--vm", default="fibercpu-coremark")
    parser.add_argument("--orb", type=Path, default=Path.home() / ".orbstack/bin/orb")
    parser.add_argument("--dotnet", type=Path)
    parser.add_argument("--cli", type=Path)
    parser.add_argument("--candidate-cli", type=Path)
    parser.add_argument("--vm-cpus", default="0")
    parser.add_argument("--case", choices=("frozen", "startup", "scan", "resident"), required=True)
    parser.add_argument("--action", choices=("timing", "guest-pc", "native-perf", "host", "jit", "cache"), default="timing")
    parser.add_argument("--arms", choices=("native", *HOST_SETTINGS), nargs="+", default=["native", "default"])
    parser.add_argument("--native-batch", type=int, default=12)
    parser.add_argument("--podish-batch", type=int, default=3)
    parser.add_argument("--rounds", type=int, default=60)
    parser.add_argument("--pairs", type=int, default=3)
    parser.add_argument("--warmups", type=int, default=1)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--interval", type=int, default=2000)
    parser.add_argument("--cpu-timer", action="store_true")
    parser.add_argument("--sample-seconds", type=int, default=5)
    parser.add_argument("--retired", action="store_true", help="Enable AArch64 coverage in a diagnostic build")
    parser.add_argument("--perf", default="perf")
    parser.add_argument("--perf-period", type=int, default=0, help="Fixed native CPU-clock sample period in nanoseconds")
    parser.add_argument("--timeout", type=int, default=240)
    parser.add_argument("--lock", type=Path, default=Path("/tmp/x86emu-agsci-benchmark.lock"))
    parser.add_argument("--native-child", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args()
    if min(args.rounds, args.native_batch, args.podish_batch, args.pairs) < 1 or args.warmups < 0:
        parser.error("invalid batch, round, warmup or pair count")
    if args.native_child:
        print(json.dumps(native_arm(args)))
        return
    if not args.output:
        parser.error("--output is required")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    if args.action != "timing" and len(args.arms) != 1:
        parser.error("select one arm when collecting a profile")
    if args.retired and args.action != "jit":
        parser.error("--retired requires JIT profiling")
    if (args.action == "native-perf" and args.arms != ["native"] or
            args.action in ("host", "jit") and "native" in args.arms):
        parser.error("selected profiler does not support this arm")
    if "native" in args.arms and not args.vm_root:
        parser.error("--vm-root is required for native")
    if any(arm != "native" for arm in args.arms) and not all((args.rootfs, args.dotnet, args.cli)):
        parser.error("--rootfs, --dotnet and --cli are required for Podish")
    if any(arm == "candidate" or arm in CACHE_LAYOUTS for arm in args.arms) and not args.candidate_cli:
        parser.error("--candidate-cli is required for the candidate")
    if args.action == "cache" and args.arms[0] not in CACHE_LAYOUTS:
        parser.error("cache profiling requires a factorial layout")
    report = dict(case=args.case, rounds=args.rounds, action=args.action, arms=args.arms, rows=[])
    trials = range(-args.warmups, args.pairs) if args.action == "timing" else range(1)
    with args.lock.open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        for trial in trials:
            if len(args.arms) <= 3:
                order = args.arms if trial % 2 == 0 else args.arms[::-1]
            else:
                offset = trial % len(args.arms)
                order = args.arms[offset:] + args.arms[:offset]
            results = {}
            for arm in order:
                result = vm_arm(args) if arm == "native" else podish_arm(args, arm)
                if "pc_dumps" in result:
                    target = args.output.with_suffix(".pcs")
                    target.mkdir(exist_ok=True)
                    for name, data in result.pop("pc_dumps").items():
                        (target / name).write_text(data)
                    result["pc_dump_files"] = sorted(path.name for path in target.glob("*.pcs"))
                if "perf_script" in result:
                    args.output.with_suffix(".perf.txt").write_text(result.pop("perf_script"))
                if results and result["inputs"] != next(iter(results.values()))["inputs"]:
                    raise RuntimeError("Perl ELF, input or shared-library hashes differ across arms")
                results[arm] = result
                print(trial, arm, result["per_call_ms"], result["sha256"], flush=True)
            report["rows"].append(dict(trial=trial, warmup=trial < 0, order=order, results=results))
            if trial >= 0 and args.action == "timing":
                report["summary"] = summarize([row for row in report["rows"] if not row["warmup"]], args.arms)
            args.output.write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    main()
