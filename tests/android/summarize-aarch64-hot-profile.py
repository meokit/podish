#!/usr/bin/env python3
"""Summarize opt-in, per-TID AArch64 hot profile samples from a real Browser console."""
import argparse
from pathlib import Path
import re

KINDS = (
    "Undefined Address AddSubImmediate AddSubShifted AddSubExtended AddSubCarry "
    "LogicalImmediate LogicalShifted MoveWide Bitfield Extract ConditionalCompare ConditionalSelect "
    "DataOneSource DataTwoSource Multiply BranchImmediate BranchRegister BranchCondition CompareBranch "
    "TestBranch LoadStoreImmediate LoadStoreRegister LoadStorePair LoadLiteral LoadStoreExclusive "
    "LoadStoreAtomic Syscall Breakpoint System ScalarFloat Vector"
).split()
ARRAYS = {"first_samples", "jit_first_samples", "ineligible_kinds", "stops", "empty_stops",
          "unsupported_prefix"}
STOPS = ["complete_or_terminal", "non_retained", "unsupported_emitter", "missing_sentinel"]
HEADER = re.compile(r"\[egl probe hot profile\] pid=(\d+) tid=(\d+) (.*)")
THREAD = re.compile(r"\[egl probe thread\] pid=(\d+) tid=(\d+) .*?slice_ms=([\d.]+) ready_ms=([\d.]+)")


def parse_fields(text):
    values = {}
    for token in text.split():
        key, value = token.split("=", 1)
        if key == "hot_blocks" or key.startswith("global_"):
            continue
        if key in ARRAYS:
            values[key] = {int(k): int(v) for k, v in
                           (x.split(":") for x in value.split(",") if x)}
        else:
            values[key] = int(value)
    return values


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", type=Path)
    parser.add_argument("--tid", type=int, required=True)
    parser.add_argument("--start", type=float, required=True)
    parser.add_argument("--end", type=float, required=True)
    args = parser.parse_args()
    snapshots = []
    slice_ms = ready_ms = 0.0
    thread_samples = 0
    for line in args.log.read_text().splitlines():
        if not line.startswith("T+"):
            continue
        stamp = float(line.split()[0][2:].removesuffix("s"))
        match = HEADER.search(line)
        if match and int(match[2]) == args.tid:
            snapshots.append((stamp, parse_fields(match[3])))
        thread = THREAD.search(line)
        if thread and int(thread[2]) == args.tid and args.start <= stamp <= args.end:
            slice_ms += float(thread[3])
            ready_ms += float(thread[4])
            thread_samples += 1
    before = [s for s in snapshots if s[0] <= args.start]
    after = [s for s in snapshots if s[0] <= args.end]
    if not before or not after or before[-1][0] >= after[-1][0]:
        raise SystemExit("Need distinct before/after snapshots bracketing the measured interval")
    start_at, start = before[-1]
    end_at, end = after[-1]
    delta = {}
    for key, value in end.items():
        if key in ARRAYS:
            prior = start.get(key, {})
            delta[key] = {k: v - prior.get(k, 0) for k, v in value.items()}
        else:
            delta[key] = value - start.get(key, 0)
    print(f"tid={args.tid} snapshots={start_at:.3f}..{end_at:.3f} "
          f"thread_samples={thread_samples} slice_ms={slice_ms:.1f} ready_ms={ready_ms:.1f}")
    for key, value in delta.items():
        if key not in ARRAYS:
            print(f"{key}={value}")
        else:
            names = STOPS if key in ("stops", "empty_stops") else KINDS
            total = sum(value.values())
            print(f"{key} total={total}: " + ", ".join(
                f"{names[k]}={v}" for k, v in sorted(value.items(), key=lambda pair: -pair[1]) if v))
    if delta["decode_timing_samples"]:
        estimate = delta["decode_sample_ns"] * delta["decode_misses"] / delta["decode_timing_samples"] / 1e6
        print(f"sampled_decode_estimate_ms={estimate:.1f}")
    if slice_ms:
        print(f"module_builder_ms={delta['build_ns']/1e6:.2f} "
              f"install_ms={delta['install_ns']/1e6:.2f} (slice-boundary estimates only)")
    print("Note: entries are dynamic block entries; opcode samples are only first ordinals, not all retired opcodes.")


if __name__ == "__main__":
    main()
