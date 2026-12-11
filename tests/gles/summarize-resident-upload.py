#!/usr/bin/env python3
"""Summarize the controlled 9-arm resident upload wait-budget experiment."""
import argparse
import json
import math
import re
import statistics
from pathlib import Path

p = argparse.ArgumentParser()
p.add_argument("evidence", type=Path)
a = p.parse_args()
summary = {}
for size in (64, 256, 1024):
    for budget in (0, 500, 2000):
        name = f"bench-{size}-w{budget}"
        root = a.evidence / name
        if (root.with_suffix(".exit")).read_text().strip() != "0":
            raise RuntimeError(f"{name}: failed fixture")
        text = root.with_suffix(".log").read_text()
        settled = [json.loads(m.group(1)) for m in re.finditer(r"RESIDENT_UPLOAD_SETTLED (\{[^\n]+\})", text)]
        selected = [json.loads(m.group(1)) for m in re.finditer(r"RESIDENT_UPLOAD_EXTERNAL (\{[^\n]+\})", text)]
        if (len(settled) != 22 or len(selected) != 22 or
                any(not s["claimed"] or s["bytes"] != size*size*4 for s in selected) or
                any(s["result"] != 0 or s["waitUs"] != budget or s["bytes"] != size*size*4 for s in settled)):
            raise RuntimeError(f"{name}: missing direct source or settlement")
        warm = settled[2:]
        times = sorted(s["ms"] for s in warm)
        summary[name] = {
            "samples": len(warm),
            "immediate": sum(not s["deferred"] for s in warm),
            "p50_ms": statistics.median(times),
            "p95_ms": times[math.ceil(len(times)*.95)-1],
            "p99_ms": times[math.ceil(len(times)*.99)-1],
            "cold_ms": [s["ms"] for s in settled[:2]],
        }
print(json.dumps(summary, indent=2))
