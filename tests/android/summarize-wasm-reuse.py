#!/usr/bin/env python3
"""Read actual live-module and sampled hot-block counters from an EGL boot profile."""
import argparse
import json
from pathlib import Path
import re


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", type=Path)
    parser.add_argument("--tid", type=int, required=True)
    parser.add_argument("--end", type=float, required=True, help="Final sample timestamp before measured gate exits")
    args = parser.parse_args()
    hot = None
    print("Global live module exact-byte reuse (cumulative successful installs):")
    for line in args.log.read_text().splitlines():
        if "[wasm live reuse profile]" in line:
            sample = json.loads(line.split("[wasm live reuse profile] ", 1)[1])
            print(line.split()[0], json.dumps(sample, separators=(",", ":")))
        if not line.startswith("T+") or f"tid={args.tid} " not in line or "[egl probe hot profile]" not in line:
            continue
        stamp = float(line.split()[0][2:])
        if stamp <= args.end:
            hot = (stamp, dict(token.split("=", 1) for token in line.split("tid=", 1)[1].split()[1:]))
    if hot is None:
        raise SystemExit("No matching hot-block sample")
    stamp, fields = hot
    total = sum(int(value) for _, value in (entry.split(":") for entry in
               fields["first_samples"].split(",") if entry))
    print(f"Worker tid={args.tid} t={stamp:.3f} dynamic first-entry samples={total}")
    lower_total = 0
    for entry in fields["hot_blocks"].split(","):
        if not entry:
            continue
        pc, code_hash, estimate, lower, epochs, first, last = map(int, entry.rstrip(":").split(":"))
        lower_total += lower
        print(f"pc=0x{pc:x} codehash=0x{code_hash:x} estimate={estimate} lower={lower} "
              f"observed_epochs={epochs} cache_generations={first}..{last}")
    if total:
        print(f"top-12 lower-bound sample share={lower_total/total:.2%}")
    for key, value in fields.items():
        if key.startswith("global_"):
            print(f"{key}={value}")
    print("Use buckets: zero/one/2–7/8–63/>=64 sampled uses per slot; not exact execution counts.")
    print("Lifetime buckets (global JS): <1/<10/<100/<1000/>=1000 ms.")
    print("Live byte matches were compared exactly; worker code identity uses a bounded hashed sample.")


if __name__ == "__main__":
    main()
