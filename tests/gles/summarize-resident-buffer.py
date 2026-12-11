#!/usr/bin/env python3
"""Strictly summarize the three interleaved large-buffer wire runs per arm."""
import argparse
import collections
import json
import re
import statistics
from pathlib import Path

p = argparse.ArgumentParser()
p.add_argument("evidence", type=Path)
p.add_argument("--comparison", choices=("legacy-to-two", "two-to-one"), default="legacy-to-two")
a = p.parse_args()
phases = {"DATA": 16 * 1024 * 1024, "SUBDATA": 8 * 1024 * 1024,
          "UNMAP": 8 * 1024 * 1024, "FLUSH": 4 * 1024 * 1024}
result = {}
for variant in ("baseline", "candidate"):
    samples = collections.defaultdict(list)
    for repeat in (1, 2, 3):
        path = a.evidence / f"final-large-{variant}-r{repeat}"
        if path.with_suffix(".exit").read_text().strip() != "0":
            raise RuntimeError(f"{path.name}: failed strict wire")
        text = path.with_suffix(".log").read_text()
        for target in ("8892", "88ec"):
            if f"PASS: buffer target={target} exact data/subdata/map/flush/bounds" not in text:
                raise RuntimeError(f"{path.name}: missing target qualification")
            for phase, size in phases.items():
                # Terminal snapshots repeat markers, so require the exact
                # unique value rather than treating repeated lines as samples.
                data = set(re.findall(fr"BUFFER_{phase} target={target} bytes={size} elapsed_us=(\d+)", text))
                if len(data) != 1:
                    raise RuntimeError(f"{path.name}: missing/ambiguous {target} {phase}")
                samples[f"{target}-{phase}"].append(int(data.pop()))
        claims = [json.loads(x) for x in re.findall(r"RESIDENT_BUFFER_UPLOAD (\{[^\n]+\})", text)]
        if variant == "candidate" or a.comparison == "two-to-one":
            expected = collections.Counter({(76, phases["DATA"]): 2, (77, phases["SUBDATA"]): 2,
                                            (220, phases["UNMAP"]): 2, (233, phases["FLUSH"]): 2})
            angle_copies = 0 if a.comparison == "two-to-one" and variant == "candidate" else 1
            observed = collections.Counter((c["op"], c["bytes"]) for c in claims
                if c["angleHeapCopies"] == angle_copies and (angle_copies == 1 or c.get("claimed") is True))
            if observed != expected or len(claims) != 8:
                raise RuntimeError(f"{path.name}: wrong resident dispatch")
        elif claims:
            raise RuntimeError(f"{path.name}: baseline unexpectedly uses resident buffer")
    result[variant] = {key: {"samples_us": values, "median_us": statistics.median(values)}
                       for key, values in samples.items()}
print(json.dumps(result, indent=2))
