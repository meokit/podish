#!/usr/bin/env python3
"""Extract raw per-app SurfaceFlinger history, never gameplay FPS.

A history sample is finite and can repeat the same old rows. The desired
time is not a presentation or completed frame. A zero or pending actual
time is explicitly unavailable. Preserve all three reported timestamps.
"""
import argparse
import csv
import json
import re
from pathlib import Path

MARKER = "GAME_ADMISSION "
PENDING = 9223372036854775807


def parse(text):
    snapshot = None
    history = None
    result = []
    for raw in text.splitlines():
        line = raw.strip()
        # Older guest proc-stat diagnostic lines had no trailing newline.
        # Accept a marker appended to one of those raw lines, not adjacent
        # timestamps reconstructed from interleaved Browser kmsg fragments.
        if line.startswith("THREAD ") and MARKER in line:
            line = MARKER + line.split(MARKER, 1)[1]
        if line.startswith(MARKER + "SURFACE_LATENCY_SNAPSHOT_"):
            snapshot = line.rsplit("_", 1)[1]
            history = None
        elif line.startswith(MARKER + "SURFACE_LATENCY_BEGIN "):
            history = {"snapshot": snapshot, "layer": line.split("SURFACE_LATENCY_BEGIN ", 1)[1],
                       "refresh_period_ns": None, "rows": [], "exit_code": None}
        elif history is not None:
            if line.startswith(MARKER + "SURFACE_LATENCY_RC="):
                value = line.split("=", 1)[1]
                history["exit_code"] = int(value) if value.isdecimal() else None
            elif line == MARKER + "SURFACE_LATENCY_END":
                result.append(history)
                history = None
            elif re.fullmatch(r"\d+\s+\d+\s+\d+", line):
                history["rows"].append(tuple(map(int, line.split())))
            elif history["refresh_period_ns"] is None and line.isdecimal():
                history["refresh_period_ns"] = int(line)
    return result


def save(log, out):
    samples = parse(log.read_text(errors="replace"))
    rows_out = out / "surface-latency.csv"
    summary = []
    with rows_out.open("w", newline="") as f:
        writer = csv.writer(f)
        writer.writerow(["snapshot", "layer", "desired_ns", "actual_present_ns", "ready_ns"])
        for h in samples:
            rows = h["rows"]
            writer.writerows([h["snapshot"], h["layer"], *row] for row in rows)
            summary.append({k: v for k, v in h.items() if k != "rows"} |
                           {"row_count": len(rows),
                            "nonzero_desired_rows": sum(0 < r[0] < PENDING for r in rows),
                            "completed_present_rows": sum(0 < r[1] < PENDING for r in rows),
                            "ready_rows": sum(0 < r[2] < PENDING for r in rows)})
    report = {"status": "DIAGNOSTIC_ONLY" if samples else "UNAVAILABLE",
              "reason": "Finite layer history, no validated scene or continuous benchmark window",
              "source": str(log), "samples": summary}
    (out / "surface-latency-summary.json").write_text(json.dumps(report, indent=2) + "\n")
    return report


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("log", type=Path)
    ap.add_argument("out", type=Path, help="Existing per-run artifact directory")
    args = ap.parse_args()
    print(json.dumps(save(args.log, args.out), indent=2))
