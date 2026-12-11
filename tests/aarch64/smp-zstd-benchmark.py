#!/usr/bin/env python3
"""Run fresh Zstandard make builds in the ARM64 GCC OCI image under Podish."""

import argparse
from collections import defaultdict
import hashlib
import json
import os
from pathlib import Path
import re
import resource
import shutil
from statistics import median
import subprocess
import tempfile
import time


SOURCE_SHA256 = "eb33e51f49a15e023950cd7825ca74a4a2b43db8354825ac24fc1b7ee09e6fa3"
IMAGE_SHA256 = "4b7dec7edbee1a8fa73502fb4fa17634d1a71d2afd0ec3ccaae1372b9d2d28c3"
IMAGE_TAG = "docker.io/library/gcc:13-bookworm"
LIB_SHA256 = "78119fdb30e98f98f3b04ee7f4f4e83898b0f6887886fc0d382c076894450b41"
ROUNDTRIP = "262144,60820,4f2b21f9e23c85d1"


def match(pattern, output):
    matches = re.findall(pattern, output, re.M)
    if len(matches) != 1:
        raise ValueError(f"expected one {pattern!r}, found {len(matches)}")
    return matches[0]


def cc_overlap(output, jobs, expected_units):
    events = defaultdict(dict)
    for event, timestamp, pid, source in re.findall(
        r"^cc-event=(start|end),(\d+\.\d{6}),(\d+),([^,\r\n]+\.c)$", output, re.M
    ):
        seconds, microseconds = timestamp.split(".")
        events[pid, source][event] = int(seconds) * 1_000_000 + int(microseconds)
    if len(events) != expected_units or any(times.keys() != {"start", "end"} for times in events.values()):
        raise ValueError("unpaired compiler events or translation-unit count mismatch")

    boundaries = []
    for times in events.values():
        if times["start"] >= times["end"]:
            raise ValueError("non-positive compiler duration")
        boundaries.append((times["start"], 1))
        boundaries.append((times["end"], -1))
    timeline = sorted(boundaries)
    active = peak = 0
    duration = [0] * (jobs + 1)
    last = timeline[0][0]
    for now, delta in timeline:
        duration[active] += now - last
        active += delta
        if active < 0 or active > jobs:
            raise ValueError(f"invalid active compiler count {active}")
        peak = max(peak, active)
        last = now
    if active != 0 or peak != jobs:
        raise ValueError(f"expected {jobs} concurrently dispatched compiler commands, saw {peak}")
    overlapping = sum(duration[2:])
    return {
        "peak_cc": peak,
        "cc_seconds_by_active_count": [ticks / 1_000_000 for ticks in duration],
        "overlapping_cc_s": overlapping / 1_000_000,
        "overlapping_cc_fraction": overlapping / sum(duration),
    }


def parse_build(output, jobs, trace=False):
    if match(r"^jobs=(\d+)$", output) != str(jobs):
        raise ValueError("make job count mismatch")
    if match(r"^gcc=(.+)$", output) != "aarch64-linux-gnu 13.5.0":
        raise ValueError("unexpected GCC version or target")
    total, user, system = map(float, match(r"^make-time=([\d.]+) ([\d.]+) ([\d.]+)$", output))
    units = int(match(r"^c-translation-units=(\d+)$", output))
    if units != 33 or len(re.findall(r"^AS ", output, re.M)) != 1 or total <= 0:
        raise ValueError("unexpected translation-unit or assembly count")
    digest = match(r"^archive-sha256=([0-9a-f]{64})$", output)
    roundtrip = match(r"^roundtrip=(262144,\d+,[0-9a-f]{16})$", output)
    if digest != LIB_SHA256 or roundtrip != ROUNDTRIP:
        raise ValueError(f"unexpected archive or round-trip result: {digest}, {roundtrip}")
    result = {
        "jobs": jobs,
        "translation_units": units,
        "archive_sha256": digest,
        "roundtrip": roundtrip,
        "make_s": total,
        "guest_user_s": user,
        "guest_system_s": system,
        "guest_cpu_per_wall": (user + system) / total,
    }
    if trace:
        result.update(cc_overlap(output, jobs, units))
    return result


def cpu_seconds():
    usage = resource.getrusage(resource.RUSAGE_CHILDREN)
    return usage.ru_utime + usage.ru_stime


def podish_build(args, fixture, jobs, label, trace=False):
    command = [
        str(args.dotnet), str(args.cli), "run", "--rm", "--log-driver", "none",
        "--vcpus", "4", "--fs-backend", "overlay-tmpfs", "--platform", "linux/arm64",
        "-XX:JitMode=exact", "-v", f"./{fixture.name}:/benchmark:ro", IMAGE_TAG,
        "--", "/bin/bash", "/benchmark/smp-zstd-build.sh", str(jobs),
    ]
    if trace:
        command.append("trace")
    environment = dict(os.environ, PODISH_PREFIX=str(args.store / ".fiberpod"))
    for flag in ("FIBERCPU_ARM_JIT_TRACE", "PODISH_QUIESCENCE_TRACE"):
        environment.pop(flag, None)
    cpu_begin = cpu_seconds()
    started = time.monotonic()
    run = subprocess.run(command, cwd=args.store, env=environment, capture_output=True, text=True, timeout=1200)
    elapsed = time.monotonic() - started
    cpu = cpu_seconds() - cpu_begin
    output = run.stdout + run.stderr
    log = args.out / f"{label}-j{jobs}.log"
    log.write_text(output, encoding="utf-8")
    if run.returncode:
        raise RuntimeError(f"zstd build exited with {run.returncode}; see {log}")
    row = parse_build(output, jobs, trace)
    row.update(label=label, cli_s=elapsed, host_cpu_s=cpu)
    print(json.dumps(row), flush=True)
    return row


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", required=True, type=lambda arg: Path(arg).resolve())
    parser.add_argument("--cli", required=True, type=lambda arg: Path(arg).resolve())
    parser.add_argument("--store", required=True, type=lambda arg: Path(arg).resolve())
    parser.add_argument("--archive", required=True, type=lambda arg: Path(arg).resolve())
    parser.add_argument("--out", required=True, type=lambda arg: Path(arg).resolve())
    parser.add_argument("--repetitions", type=int, default=3)
    parser.add_argument("--trace", action="store_true", help="also run a separate -j4 compiler-overlap diagnostic")
    args = parser.parse_args()
    if args.repetitions < 1:
        parser.error("repetitions must be positive")
    if hashlib.sha256(args.archive.read_bytes()).hexdigest() != SOURCE_SHA256:
        parser.error("the Zstandard release archive checksum differs")
    image = args.store / ".fiberpod/oci/images/arm64@docker.io_library_gcc_13-bookworm/image.json"
    if json.loads(image.read_text(encoding="utf-8"))["ManifestDigest"] != f"sha256:{IMAGE_SHA256}":
        parser.error(f"expected the pinned GCC image manifest in {image}")
    args.out.mkdir()

    fixture_sources = Path(__file__).resolve().parent
    with tempfile.TemporaryDirectory(dir=args.store, prefix="podish-zstd-") as temp:
        fixture = Path(temp)
        shutil.copyfile(args.archive, fixture / "zstd-1.5.7.tar.gz")
        for name in ("smp-zstd-build.sh", "smp-zstd-roundtrip.c"):
            shutil.copyfile(fixture_sources / name, fixture / name)

        rows = []
        for trial in range(-1, args.repetitions + int(args.trace)):
            traced = trial == args.repetitions
            label = "trace" if traced else "warmup" if trial < 0 else f"trial-{trial}"
            order = (4,) if traced else (1, 4) if trial % 2 == 0 else (4, 1)
            pair = {}
            for jobs in order:
                pair[jobs] = podish_build(args, fixture, jobs, label, traced)
            if trial >= 0 and not traced:
                rows.append(pair)

    for metric in ("make_s", "cli_s", "guest_cpu_per_wall", "host_cpu_s"):
        serial = [pair[1][metric] for pair in rows]
        parallel = [pair[4][metric] for pair in rows]
        ratios = [serial[i] / parallel[i] for i in range(len(rows))]
        print(json.dumps({
            "metric": metric, "j1": median(serial), "j4": median(parallel),
            "paired_j1_div_j4": median(ratios), "range": [min(ratios), max(ratios)],
        }), flush=True)


if __name__ == "__main__":
    main()
