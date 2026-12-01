#!/usr/bin/env python3
"""Summarize compiler occupancy and generated guest coverage from separate trace runs."""

import argparse
from collections import Counter
import csv
import json
from pathlib import Path
import runpy


def pool_profile(path, markers=None):
    events = Counter()
    active_ns = Counter()
    worker_cpu_ns = 0
    max_queue = 0
    max_active = 0
    previous_time = None
    previous_active = 0
    make_active_ns = Counter()
    make_finished_cpu_ns = 0
    region_installs = 0
    installed_members = 0
    config = None
    total_reported_cpu = None
    with path.open(newline="") as capture:
        for row in csv.reader(capture):
            match row:
                case ["pool_config", workers, budget, fifo]:
                    config = dict(workers=int(workers), budget_percent=int(budget), fifo_cap=int(fifo))
                case ["pool", time, event, active, queued, credit, cpu]:
                    time, active, queued, credit, cpu = map(int, (time, active, queued, credit, cpu))
                    if markers and not markers["launched_ns"] <= time <= markers["finished_ns"]:
                        raise ValueError(f"queue and Podish PID {markers['pid']} clocks differ in {path}")
                    events[event] += 1
                    max_queue = max(max_queue, queued)
                    max_active = max(max_active, active)
                    if previous_time is not None:
                        active_ns[previous_active] += time - previous_time
                        if markers:
                            left = max(previous_time, markers["start"])
                            right = min(time, markers["end"])
                            if right > left:
                                make_active_ns[previous_active] += right - left
                    previous_time, previous_active = time, active
                    worker_cpu_ns += cpu
                    if markers and markers["start"] <= time <= markers["end"]:
                        make_finished_cpu_ns += cpu
                    if event == "finish" and not cpu:
                        events["finish_zero_cpu"] += 1
                case ["arm_region_install", _, members]:
                    region_installs += 1
                    installed_members += int(members)
                case ["worker_cpu_ns", duration]:
                    total_reported_cpu = int(duration)
    if config is None or total_reported_cpu is None or not events:
        raise ValueError(f"incomplete queue trace in {path}")
    if max_active > config["workers"] or max_queue > config["fifo_cap"]:
        raise ValueError(f"invalid queue trace in {path}")
    result = {
        "settings": config, "events": dict(events), "max_active": max_active, "max_queued": max_queue,
        "elapsed_ns_by_active_workers_between_events": dict(sorted(active_ns.items())),
        "finished_job_cpu_ns": worker_cpu_ns, "total_reported_worker_cpu_ns": total_reported_cpu,
        "region_installs": region_installs, "region_installed_members": installed_members,
    }
    if markers:
        if sum(make_active_ns.values()) < markers["end"] - markers["start"] - 100_000_000:
            raise ValueError(f"queue timestamps do not span the make window in {path}")
        result["make_window"] = {
            "elapsed_ns": markers["end"] - markers["start"],
            "elapsed_ns_by_active_workers": dict(sorted(make_active_ns.items())),
            "jobs_finishing_in_window_cpu_ns": make_finished_cpu_ns,
        }
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("trace_dir", type=Path)
    parser.add_argument("gcc_summarizer", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--runs", type=Path, help="profile run JSON with optional make markers")
    args = parser.parse_args()
    retired_profile = runpy.run_path(str(args.gcc_summarizer))["retired_profile"]
    markers = {}
    if args.runs:
        runs = json.loads(args.runs.read_text())["workloads"]
        for workload, results in runs.items():
            for trial in results["pairs"]:
                for arm, result in trial["observations"].items():
                    markers[f"{workload}-{arm}-trial{trial['trial']}"] = result.get("profile_clock")
    profiles = {}
    for trace in sorted(args.trace_dir.glob("*.queue.csv")):
        name = trace.name.removesuffix(".queue.csv")
        retirement = retired_profile(trace.with_name(f"{name}.retired.csv"))
        counts = retirement["instructions"]
        retirement["generated_fraction"] = (counts["exact_retired"] + counts["region_retired"]) / counts["guest_retired"]
        profiles[name] = {"queue": pool_profile(trace, markers.get(name)), "retirement": retirement}
    if not profiles:
        raise ValueError(f"missing queue traces in {args.trace_dir}")
    args.output.write_text(json.dumps(profiles, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
