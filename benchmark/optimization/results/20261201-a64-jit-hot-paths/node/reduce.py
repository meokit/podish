#!/usr/bin/env python3
"""Reduce fixed ELF PC samples and per-PC path counters for the Node probes."""

import argparse
from collections import Counter, defaultdict
import csv
import json
from pathlib import Path


HERE = Path(__file__).resolve().parent


def read_ranges(groups):
    return {name: tuple(int(value, 16) for value in bounds)
            for name, bounds in groups.items()}


def group_counts(pcs, groups):
    return {name: sum(count for pc, count in pcs.items() if start <= pc < end)
            for name, (start, end) in groups.items()}


def select_pcs(pcs, groups):
    return {pc: count for pc, count in pcs.items()
            if any(start <= pc < end for start, end in groups.values())}


def summarize_samples(path, native_dso, ranges, windows):
    pcs = Counter()
    total = 0
    with path.open() as source:
        for line in source:
            if native_dso:
                fields = line.split()
                if not fields:
                    continue
                pc, dso = fields
                total += 1
                if dso != f"({native_dso})":
                    continue
            else:
                if not line.startswith("pc,"):
                    continue
                pc = line.split(",")[1].strip()
                total += 1
            pcs[int(pc, 16)] += 1

    if not total:
        raise ValueError(f"no samples in {path}")
    return {
        "total": total,
        "ranges": group_counts(pcs, ranges),
        "windows": group_counts(pcs, windows),
        "selected_pcs": {hex(pc): count
                         for pc, count in sorted(select_pcs(pcs, ranges).items())},
    }


def summarize_counts(path, groups):
    selected = {name: defaultdict(Counter) for name in groups}
    with path.open(newline="") as source:
        rows = csv.DictReader(source)
        if not {"pc", "mode", "retired"}.issubset(rows.fieldnames or []):
            raise ValueError(f"unrecognized counter schema in {path}")
        for row in rows:
            pc = int(row.pop("pc"), 16)
            mode = row.pop("mode")
            row.pop("handler_offset", None)
            row.pop("threads", None)
            counts = {name: int(value) for name, value in row.items() if value}
            for name, (start, end) in groups.items():
                if start <= pc < end:
                    selected[name][mode].update(counts)
    if not any(selected.values()):
        raise ValueError(f"no selected counter rows in {path}")
    return selected


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("job", choices=("cold", "workers"))
    parser.add_argument("--native", type=Path, help="perf script -F ip,dso output")
    parser.add_argument("--guest", type=Path, help="cooperative guest PC CSV")
    parser.add_argument("--counts", type=Path, help="shared path counter CSV")
    parser.add_argument("--ranges", action="store_true", help="print function ranges for the probe")
    args = parser.parse_args()
    sites = json.loads((HERE / "sites.json").read_text())[args.job]
    ranges = read_ranges(sites["ranges"])
    windows = read_ranges(sites["windows"])
    if args.ranges:
        for start, end in ranges.values():
            print(hex(start), hex(end))
        return

    result = {}
    if args.native:
        result["native_user_clock_samples"] = summarize_samples(
            args.native, sites["elf_dso"], ranges, windows)
    if args.guest:
        result["podish_cooperative_pc_samples"] = summarize_samples(
            args.guest, None, ranges, windows)
    if args.counts:
        result["path_counts"] = summarize_counts(args.counts, {**ranges, **windows})
    if not result:
        parser.error("supply at least one input or --ranges")
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
