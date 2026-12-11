#!/usr/bin/env python3
"""Summarize actual native-transfer-contract logs, retaining run/sample identity."""
import argparse
import csv
import json
import math
import re
import statistics
from collections import defaultdict
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("evidence", type=Path, help="directory containing gles-angle and gles-zink")
args = parser.parse_args()
rows = []
for backend in ("angle", "zink"):
    directory = args.evidence / f"gles-{backend}"
    found = False
    for log in sorted(directory.glob("*.log")):
        match = re.fullmatch(r"(\d+)-(baseline|candidate)\.log", log.name)
        if not match:
            continue
        found = True
        run, variant = match.groups()
        data = log.read_text()
        if "PASS native-transfer-contract" not in data or "FAIL line=" in data:
            raise SystemExit(f"Unqualified run: {log}")
        backing = "buffer"
        width = height = 0
        for line in data.splitlines():
            texture = re.search(r"TEXTURE width=(\d+) height=(\d+) backing=(\S+)", line)
            if texture:
                width, height = map(int, texture.groups()[:2])
                backing = texture.group(3)
            sample = re.search(r"SAMPLE op=(\S+) phase=(\S+) bytes=(\d+) iteration=(\d+) api_ns=(\d+)", line)
            if sample:
                op, phase, size, iteration, ns = sample.groups()
                # Identical 512-square output readbacks are pooled across the
                # source texture groups. Keep the source in the raw CSV.
                rows.append(dict(backend=backend, variant=variant, run=int(run),
                                 op=op, phase=phase, bytes=int(size), iteration=int(iteration),
                                 backing=backing, source_width=width,
                                 source_height=height, api_ns=int(ns)))
    if not found:
        raise SystemExit(f"No qualified logs in {directory}")
if not rows:
    raise SystemExit("No qualified samples")
with (args.evidence / "samples.csv").open("w", newline="") as f:
    writer = csv.DictWriter(f, fieldnames=list(rows[0]))
    writer.writeheader()
    writer.writerows(rows)
groups = defaultdict(list)
for r in rows:
    backing = r["backing"] if r["op"].startswith(("Tex", "Finish")) else "all"
    key = (r["backend"], r["op"], r["phase"], r["bytes"], backing)
    groups[(key, r["variant"])].append(r["api_ns"])
def metrics(samples, size, op):
    samples = sorted(samples)
    result = dict(n=len(samples), p50_us=statistics.median(samples)/1000,
                  p95_us=samples[math.ceil(.95*len(samples))-1]/1000,
                  max_us=samples[-1]/1000)
    if not op.startswith("Finish"):
        result["effective_api_mib_s"] = (size * len(samples) / 1048576) / (sum(samples)/1e9)
    return result
report = []
for key in sorted({key for key, _ in groups}):
    backend, op, phase, size, backing = key
    base = groups[key, "baseline"]
    candidate = groups[key, "candidate"]
    if not base or len(base) != len(candidate):
        raise SystemExit(f"Mismatched sample counts: {key}")
    report.append(dict(backend=backend, op=op, phase=phase, bytes=size, backing=backing,
                       baseline=metrics(base, size, op), candidate=metrics(candidate, size, op)))
(args.evidence / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
print(f"{len(rows)} qualified samples, {len(report)} paired groups")
