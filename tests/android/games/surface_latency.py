#!/usr/bin/env python3
"""Extract diagnostic history and validate opt-in Q03 per-app presents.

A history sample is finite and can repeat the same old rows. The desired
time is not a presentation or completed frame. A zero or pending actual
time is explicitly unavailable. Preserve all three reported timestamps.
"""
import argparse
import base64
import csv
import json
import re
import subprocess
from pathlib import Path
from frame_metrics import calculate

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


# The Q03 protocol is deliberately separate from finite admission snapshots.
# All clock bounds and actual-present timestamps belong to guest CLOCK_MONOTONIC.
Q03_MARKER = MARKER + "Q03_PRESENT_"
NS = 1_000_000_000


def q03_guest_script(out):
    """Build the standalone guest test clock and return a self-contained shell snippet.

    /proc/uptime is scheduler-relative in this emulator, not the same epoch as
    SurfaceFlinger. The helper uses clock_gettime(CLOCK_MONOTONIC) directly.
    """
    out = Path(out)
    here = Path(__file__).resolve().parent
    obj, elf = out / "q03-clock.o", out / "q03-clock.elf"
    subprocess.run(["clang", "--target=aarch64-linux-gnu", "-c",
                    str(here / "q03-clock.S"), "-o", str(obj)], check=True)
    subprocess.run(["ld.lld", "-static", "-nostdlib", "-z", "max-page-size=4096",
                    "-o", str(elf), str(obj)], check=True)
    obj.unlink()
    encoded = base64.b64encode(elf.read_bytes()).decode("ascii")
    return (here / "q03-measure.sh").read_text().replace("@Q03_CLOCK_BASE64@", encoded)


def _target_layer(layer, package, activity):
    components = {activity}
    if activity.startswith(package + "."):
        components.add(activity[len(package):])
    return any(re.fullmatch(re.escape(f"SurfaceView[{package}/{a}](BLAST)#") + r"\d+", layer)
               for a in components)


def _measure_window(window, package, activity, seconds, target_fps):
    """Fail closed if the rolling history does not prove complete coverage."""
    faults = window["faults"]
    start, end = window["start_ns"], window["end_ns"]
    obs = window["observed_end_ns"]
    polls = window["polls"]
    if not _target_layer(window["layer"], package, activity):
        faults.append("missing or non-exact target game SurfaceView BLAST layer")
    if window["collector_status"] != "OK":
        faults.append(f"collector status: {window['collector_status']}")
    if start < 0 or end - start != seconds * NS:
        faults.append("invalid fixed window bounds")
    if obs is not None and obs >= start:
        window["actual_elapsed_s"] = (obs-start)/NS
    elif obs is not None:
        faults.append("invalid observed end")
    if not polls or len(polls) < 2:
        faults.append("missing rolling snapshots")
    else:
        if polls[0]["after_ns"] > start or polls[-1]["before_ns"] < end:
            faults.append("snapshots do not bracket full window")
        if obs is None:
            # Last complete poll supplies an unambiguous actual end clock.
            window["actual_elapsed_s"] = (polls[-1]["after_ns"] - start)/NS
        elif obs != polls[-1]["after_ns"]:
            faults.append("observed end does not match final query clock")
    merged = []
    previous = []
    preceding_after = None
    period = None
    for expected, poll in enumerate(polls):
        before, after = poll["before_ns"], poll["after_ns"]
        if (poll["index"] != expected or not poll["closed"] or
                poll["exit_code"] != 0 or poll["expected_rows"] != len(poll["rows"]) or
                not poll["rows"] or poll["refresh_period_ns"] is None):
            faults.append("incomplete, failed or nonconsecutive history poll")
            continue
        p = poll["refresh_period_ns"]
        if p <= 0 or (period is not None and p != period):
            faults.append("invalid or changed refresh period")
        period = p
        if not 0 < before <= after or (preceding_after is not None and before < preceding_after):
            faults.append("invalid or reversed poll clocks")
        preceding_after = after
        if any(value > PENDING for row in poll["rows"] for value in row):
            faults.append("invalid timestamp outside signed 64-bit domain")
        actuals = [row[1] for row in poll["rows"] if 0 < row[1] < PENDING]
        if any(b <= a for a, b in zip(actuals, actuals[1:])):
            faults.append("actual-present history is not strictly increasing")
        if any(ts > after for ts in actuals):
            faults.append("actual-present timestamp outside query clock")
        if not actuals:
            faults.append("no completed actual-present timestamps in history")
            previous = []
            continue
        if not merged:
            merged = list(actuals)
        else:
            # Each old suffix must recur as a new prefix. Never sort timestamps
            # or infer coverage from desired, ready or display refresh counts.
            overlap = 0
            for n in range(min(len(previous), len(actuals)), 0, -1):
                if previous[-n:] == actuals[:n]:
                    overlap = n
                    break
            if overlap == 0:
                faults.append("rolling history overlap absent; frames may have been overwritten")
            new = actuals[overlap:]
            if new and new[0] <= merged[-1]:
                faults.append("overlapping history introduces reversed timestamps")
            merged.extend(new)
        previous = actuals
    frames = [ts for ts in merged if start <= ts < end]
    window["observed_unique_actual_in_window"] = len(set(frames))
    window["refresh_period_ns"] = period
    if len(frames) < 2:
        faults.append("fewer than two new completed presents within window")
    if faults:
        window["metrics"] = None
        window["status"] = "UNAVAILABLE"
        window["frames"] = []
        return
    try:
        window["metrics"] = calculate(frames, start, end, target_fps)
    except ValueError as ex:
        faults.append(str(ex))
        window["metrics"] = None
        window["status"] = "UNAVAILABLE"
        window["frames"] = []
        return
    window["frames"] = frames
    window["status"] = "MEASURED"


def parse_q03(text, package, activity, target_fps):
    """Parse explicit guest Q03 records, retaining failure reasons and raw rows."""
    faults = []
    windows = []
    window = poll = None
    protocol = warm = None
    complete = False
    for raw in text.splitlines():
        line = raw.strip()
        if not line.startswith(Q03_MARKER):
            continue
        value = line.removeprefix(Q03_MARKER)
        parts = value.split()
        cmd = parts[0] if parts else ""
        try:
            if complete:
                raise ValueError("trailing marker after Q03_PRESENT_END")
            if cmd == "BEGIN" and len(parts) == 4 and protocol is None:
                protocol = tuple(int(v) for v in parts[1:])
                if min(protocol) <= 0:
                    raise ValueError("invalid schedule")
            elif protocol is None:
                raise ValueError("missing Q03_PRESENT_BEGIN")
            elif cmd == "WARMUP" and len(parts) == 3 and warm is None:
                warm = tuple(map(int, parts[1:]))
            elif cmd == "WINDOW" and len(parts) >= 5 and window is None:
                idx, start, end = map(int, parts[1:4])
                if idx != len(windows)+1:
                    raise ValueError("nonconsecutive window IDs")
                window = {"index": idx, "start_ns": start, "end_ns": end,
                          "layer": " ".join(parts[4:]), "polls": [],
                          "source": "surfaceflinger_layer_presented", "faults": [],
                          "observed_end_ns": None, "collector_status": "INCOMPLETE",
                          "actual_elapsed_s": None}
                windows.append(window)
            elif cmd == "WINDOW_ELAPSED" and len(parts) == 3 and window is not None:
                w, observed = map(int, parts[1:])
                if w != window["index"] or window["observed_end_ns"] is not None:
                    raise ValueError("misplaced elapsed marker")
                window["observed_end_ns"] = observed
            elif cmd == "POLL" and len(parts) == 7 and window is not None and poll is None:
                w, idx, before, after, rc, row_count = map(int, parts[1:])
                if w != window["index"]:
                    raise ValueError("wrong poll window")
                poll = {"index": idx, "before_ns": before, "after_ns": after,
                        "exit_code": rc, "expected_rows": row_count,
                        "refresh_period_ns": None, "rows": [], "closed": False}
                window["polls"].append(poll)
            elif cmd in ("PERIOD", "ROW", "END_POLL") and poll is not None:
                w, p = map(int, parts[1:3])
                if w != window["index"] or p != poll["index"]:
                    raise ValueError("wrong history identity")
                if cmd == "PERIOD" and len(parts) == 4 and poll["refresh_period_ns"] is None:
                    poll["refresh_period_ns"] = int(parts[3])
                elif cmd == "ROW" and len(parts) == 7:
                    ordinal, desired, actual, ready = map(int, parts[3:])
                    if ordinal != len(poll["rows"]) or min(desired, actual, ready) < 0:
                        raise ValueError("missing, reordered, or invalid row")
                    poll["rows"].append((desired, actual, ready))
                elif cmd == "END_POLL" and len(parts) == 3:
                    poll["closed"] = True
                    poll = None
                else:
                    raise ValueError("invalid or repeated history marker")
            elif cmd == "WINDOW_END" and len(parts) == 3 and window is not None and poll is None:
                if int(parts[1]) != window["index"]:
                    raise ValueError("wrong ended window")
                window["collector_status"] = parts[2]
                window = None
            elif cmd == "END" and len(parts) == 1 and window is None and poll is None:
                complete = True
            else:
                raise ValueError("unexpected or failed collector marker: " + cmd)
        except (ValueError, IndexError) as ex:
            faults.append(str(ex))
    if protocol is None:
        faults.append("no Q03 collection protocol")
        protocol = (0,0,0)
    if not complete:
        faults.append("collector did not complete")
    if len(windows) != protocol[2]:
        faults.append("scheduled window count not fulfilled")
    warmup_elapsed = None if warm is None else (warm[1]-warm[0])/NS
    if (warm is None or warm[0] <= 0 or warmup_elapsed < protocol[0]
            or (windows and windows[0]["start_ns"] < warm[1])):
        faults.append("warmup unavailable or shorter than requested")
    if any(b["start_ns"] < a["end_ns"] for a,b in zip(windows,windows[1:])):
        faults.append("measurement windows overlap")
    for w in windows:
        _measure_window(w, package, activity, protocol[1], target_fps)
        if faults:
            w["faults"].append("invalid collection protocol")
            w["status"] = "UNAVAILABLE"
            w["metrics"] = None
            w["frames"] = []
    measured = sum(w["status"] == "MEASURED" for w in windows)
    standard = not faults and measured == 3 and protocol == (15,60,3)
    status = ("MEASURED_STANDARD_PROTOCOL" if standard else
              "MEASURED_PARTIAL_PROTOCOL" if measured else "UNAVAILABLE")
    return {"status": status, "standard_q03": standard,
            "source": "surfaceflinger_layer_presented", "clock": "CLOCK_MONOTONIC",
            "target_package": package, "target_activity": activity, "target_fps":target_fps,
            "requested_warmup_s": protocol[0], "actual_warmup_s": warmup_elapsed,
            "requested_window_s": protocol[1], "requested_repeats": protocol[2],
            "measured_windows": measured, "faults": faults, "windows": windows,
            "scene_validation": "External visual gameplay and lifecycle evidence required"}


def save_q03(log, out, package, activity, target_fps):
    """Save raw and validated actual-only CSVs; unavailable is never zero FPS."""
    try:
        text = Path(log).read_text(errors="replace")
    except FileNotFoundError:
        text = ""
    report = parse_q03(text, package, activity, target_fps)
    out = Path(out)
    with (out / "q03-present-history.csv").open("w", newline="") as stream, \
         (out / "q03-present-frames.csv").open("w", newline="") as frame_stream:
        raw = csv.writer(stream, lineterminator="\n")
        frames = csv.writer(frame_stream, lineterminator="\n")
        raw.writerow(["window", "layer", "poll", "before_ns", "after_ns",
                      "desired_ns", "actual_present_ns", "ready_ns"])
        frames.writerow(["window", "layer", "timestamp_ns"])
        for window in report["windows"]:
            window["poll_summary"] = []
            for poll in window.pop("polls"):
                window["poll_summary"].append(
                    {key: value for key,value in poll.items() if key!="rows"} |
                    {"row_count": len(poll["rows"]),
                     "completed_present_rows": sum(0 < r[1] < PENDING for r in poll["rows"]),
                     "empty_actual_rows": sum(r[1] == 0 for r in poll["rows"]),
                     "pending_actual_rows": sum(r[1] == PENDING for r in poll["rows"])})
                raw.writerows([window["index"], window["layer"], poll["index"],
                               poll["before_ns"], poll["after_ns"], *r] for r in poll["rows"])
            frames.writerows([window["index"], window["layer"], ts] for ts in window.pop("frames"))
    (out / "q03-present-summary.json").write_text(json.dumps(report, indent=2) + "\n")
    return report


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("log", type=Path)
    ap.add_argument("out", type=Path, help="Existing per-run artifact directory")
    args = ap.parse_args()
    print(json.dumps(save(args.log, args.out), indent=2))
