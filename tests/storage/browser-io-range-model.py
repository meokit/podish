#!/usr/bin/env python3
"""Model block granularity and verified RAM cache on actual uncached HTTP logs.

This is a trace replay, NOT a Browser timing benchmark. It assumes immutable
blocks retained in an unlimited persistent cache, a byte-budgeted RAM LRU,
and uses server completion order as an approximation of guest demand order.
No HTTP headers, crypto, storage CPU, or request overlap are modeled.
"""
from collections import OrderedDict
import argparse
import json
from pathlib import Path
import re

MIB = 1 << 20


def load_ranges(log, sidecar):
    sizes = {"/fixture/" + entry["blob"]["path"]: entry["blob"]["size"]
             for entry in sidecar["layers"]}
    ranges = []
    for row in log:
        path = row["path"]
        if path not in sizes:
            continue
        match = re.fullmatch(r"bytes=(\d+)-(\d+)", row.get("range") or "")
        if not match or row["status"] != 206 or row["body_bytes"] <= 0:
            raise ValueError(f"Not a completed bounded raw range: {row}")
        start, requested_end = map(int, match.groups())
        end = start + row["body_bytes"]
        if end != min(sizes[path], requested_end + 1):
            raise ValueError(f"Truncated or mismatched response: {row}")
        ranges.append((path, start, end))
    if not ranges:
        raise ValueError("No raw blob ranges")
    return sizes, ranges


def simulate(sizes, ranges, block_size, ram_budget, rtt_ms, mib_sec):
    persistent = set()
    resident = OrderedDict()
    resident_bytes = 0
    network = opfs = misses = opfs_reads = memory_hits = 0
    for path, start, end in ranges:
        for block in range(start // block_size, (end - 1) // block_size + 1):
            key = (path, block)
            size = min(block_size, sizes[path] - block * block_size)
            if key in resident:
                resident.move_to_end(key)
                memory_hits += 1
                continue
            if key in persistent:
                opfs += size
                opfs_reads += 1
            else:
                persistent.add(key)
                network += size
                misses += 1
            if size <= ram_budget:
                while resident_bytes + size > ram_budget:
                    _, evicted = resident.popitem(last=False)
                    resident_bytes -= evicted
                resident[key] = size
                resident_bytes += size
    # A perfect offline grouping of contiguous requested blocks could cut
    # requests further, without downloading gaps, but depends on future
    # knowledge and is only a lower bound on request count.
    extent_count = 0
    previous = None
    depth = 0
    for path, block in sorted(persistent):
        if previous != (path, block - 1) or depth == 4:
            extent_count += 1
            depth = 0
        depth += 1
        previous = (path, block)
    return {
        "block_kib": block_size // 1024, "ram_mib": ram_budget // MIB,
        "network_requests": misses, "network_bytes": network,
        "opfs_read_count": opfs_reads, "opfs_read_bytes": opfs,
        "memory_hit_count": memory_hits,
        "offline_extent_lower_bound": extent_count,
        "serial_network_ms_model": round(misses * rtt_ms + 1000 * network / (mib_sec * MIB), 1),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sidecar", type=Path)
    parser.add_argument("log", type=Path, nargs="+", help="Uncached case HTTP logs")
    parser.add_argument("--rtt-ms", type=float, default=100)
    parser.add_argument("--mib-sec", type=float, default=8)
    args = parser.parse_args()
    if args.rtt_ms < 0 or args.mib_sec <= 0:
        parser.error("Require nonnegative latency and positive bandwidth")
    sidecar = json.loads(args.sidecar.read_text())
    reports = []
    for path in args.log:
        sizes, ranges = load_ranges(json.loads(path.read_text()), sidecar)
        reports.append({
            "trace": str(path), "raw_requests": len(ranges),
            "raw_bytes": sum(end - start for _, start, end in ranges),
            "models": [simulate(sizes, ranges, k * 1024, m * MIB, args.rtt_ms, args.mib_sec)
                       for k in (128, 256, 512, 1024, 2048, 4096)
                       for m in (0, 8, 16, 32)],
        })
    print(json.dumps(reports, indent=2))


if __name__ == "__main__":
    main()
