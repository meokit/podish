#!/usr/bin/env python3
"""Install a bounded, first-use block profile into an existing cache sidecar.

Input is either getImageCacheStats() JSON or the results.json produced by
tests/storage/browser-storage-stress.py (select its training case with --case).
The block digest must match the target sidecar; old traces cannot silently
prefetch data from a changed image. Does not modify the TAR or index.
"""
import argparse
import json
from pathlib import Path
import re

MAX_BLOCKS = 128


def trace_from(data, case):
    if "cases" in data:
        matches = [row for row in data["cases"] if row["name"] == case]
        if len(matches) != 1 or matches[0]["status"] != "pass":
            raise ValueError("Select one successful training run with --case")
        data = matches[0]["page"]["cache"]
    return data["demandTrace"]


def add_profile(sidecar, trace, name, limit=MAX_BLOCKS):
    if not re.fullmatch(r"[a-zA-Z0-9_-]{1,64}", name):
        raise ValueError("Profile name must contain 1–64 ASCII letters, digits, underscores or dashes")
    if sidecar["version"] != 1 or sidecar["blockSize"] != 1024 * 1024:
        raise ValueError("Unsupported cache sidecar")
    if not 1 <= limit <= MAX_BLOCKS:
        raise ValueError(f"Profile limit must be 1–{MAX_BLOCKS} blocks")
    blobs = {layer["blob"]["path"]: layer["blob"]["blocks"] for layer in sidecar["layers"]}
    items = []
    seen = set()
    for path, block, digest in trace:
        if (path not in blobs or type(block) is not int or not 0 <= block < len(blobs[path])
                or blobs[path][block] != digest):
            raise ValueError(f"Stale or invalid trace block: {path!r} {block!r}")
        if digest not in seen and len(items) < limit:
            items.append([path, block, digest])
            seen.add(digest)
    if not items:
        raise ValueError("No trace blocks")
    sidecar.setdefault("prefetchProfiles", {})[name] = items
    return len(items)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sidecar", type=Path, help="Target image-cache.json (updated atomically)")
    parser.add_argument("trace", type=Path, help="Captured stats or browser benchmark results.json")
    parser.add_argument("name")
    parser.add_argument("--case", default="cache-1-on-cold")
    parser.add_argument("--limit", type=int, default=MAX_BLOCKS)
    args = parser.parse_args()
    sidecar = json.loads(args.sidecar.read_text())
    trace = trace_from(json.loads(args.trace.read_text()), args.case)
    count = add_profile(sidecar, trace, args.name, args.limit)
    temp = args.sidecar.with_suffix(".json.tmp")
    temp.write_text(json.dumps(sidecar, separators=(",", ":")) + "\n")
    temp.replace(args.sidecar)
    print(f"Added profile {args.name!r}: {count} blocks")


if __name__ == "__main__":
    main()
