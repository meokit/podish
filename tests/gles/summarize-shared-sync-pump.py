#!/usr/bin/env python3
"""Summarize paired same-runtime resident upload arms."""
import argparse
import json
import re
import statistics
from pathlib import Path

p = argparse.ArgumentParser()
p.add_argument("evidence", type=Path)
p.add_argument("--comparison", choices=("pump", "backing-run"), default="pump")
a = p.parse_args()
summary = {}
for size in ("2160", "4k"):
    for pump in (("sync", "coop") if a.comparison == "pump" else ("baseline", "candidate")):
        phases = [[], []]
        for repeat in (1, 2, 3):
            path = a.evidence / f"perf-{size}-{pump}-r{repeat}"
            if path.with_suffix(".exit").read_text().strip() != "0":
                raise RuntimeError(f"{path.name}: failed wire")
            text = path.with_suffix(".log").read_text()
            pins = [json.loads(x) for x in re.findall(r"RESIDENT_PIN_COST (\{[^\n]+\})", text)]
            replies = [json.loads(x) for x in re.findall(r"RESIDENT_UPLOAD_SETTLED (\{[^\n]+\})", text)]
            sources = [json.loads(x) for x in re.findall(r"RESIDENT_UPLOAD_EXTERNAL (\{[^\n]+\})", text)]
            if len(pins) != 2 or len(replies) != 2 or len(sources) != 2:
                raise RuntimeError(f"{path.name}: incomplete trace")
            for i, phase in enumerate(("SUBIMAGE", "IMAGE")):
                source = sources[i]
                if not source["claimed"] or not replies[i]["deferred"] or replies[i]["result"] != 0:
                    raise RuntimeError(f"{path.name}: wrong direct upload path")
                elapsed = re.search(rf"LARGE_{phase} \S+ bytes=\d+ rc=0 elapsed_ms=(\d+)", text)
                if not elapsed:
                    raise RuntimeError(f"{path.name}: missing guest timing")
                row = dict(pin_ms=pins[i]["pinMs"], release_ms=pins[i]["releaseMs"],
                           settlement_ms=replies[i]["ms"], guest_ms=int(elapsed[1]))
                if size == "4k":
                    progress = re.search(rf"UPLOAD_CONCURRENT {'sub' if i == 0 else 'image'}_progress=(\d+)", text)
                    if not progress:
                        raise RuntimeError(f"{path.name}: missing concurrent progress")
                    row["progress"] = int(progress[1])
                phases[i].append(row)
        summary[f"{size}-{pump}"] = {
            label: {"samples": rows, "median": {
                key: statistics.median(row[key] for row in rows) for key in rows[0]}}
            for label, rows in zip(("subimage", "image"), phases)
        }
print(json.dumps(summary, indent=2))
