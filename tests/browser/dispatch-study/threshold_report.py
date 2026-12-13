"""Report JIT activity for Android Settings runs sharing one native symbol map."""

import argparse
from collections import Counter
import csv
import json
from pathlib import Path
import re
import runpy
import sys

profiler = runpy.run_path(
    str(
        Path(__file__).resolve().parents[2] / "android/summarize-browser-cpu-profile.py"
    )
)


def sample_times(path, result, symbols):
    """Clip both vCPU profiles to drag windows. Count inclusive builder and install stacks."""
    windows = [(d["start"], d["end"]) for d in result["profile"]["drags"]]
    times = Counter()
    for file in ["scroll.cpuprofile", "scroll-peer.cpuprofile"]:
        raw = json.loads((path / file).read_text())
        nodes = {
            n["id"]: profiler["attribution"](n["callFrame"], symbols)
            for n in raw["nodes"]
        }
        parents = {ch: n["id"] for n in raw["nodes"] for ch in n.get("children", [])}
        stacks = {}
        for leaf in nodes:
            index = leaf
            while index is not None:
                name = nodes[index][1]
                if name.startswith("fiberish::arm_jit::CompileArmWasmBlock("):
                    stacks[leaf] = "emit"
                    break
                if name.split(" ", 1)[0] == "InstallBrowserModule":
                    stacks[leaf] = "install"
                    break
                index = parents.get(index)
        t = previous = raw["startTime"] / 1000 - result["profileNavigationStart"] * 1000
        if t > windows[0][0]:
            raise ValueError(f"{file} starts after first drag")
        for idx, delta in zip(raw["samples"], raw["timeDeltas"], strict=True):
            t += delta / 1000
            if t <= previous:
                continue
            weight = sum(
                max(0, min(t, end) - max(previous, start)) for start, end in windows
            )
            previous = t
            times[nodes[idx][0]] += weight
            if idx in stacks:
                times[stacks[idx]] += weight
        if (
            raw["endTime"] / 1000 - result["profileNavigationStart"] * 1000
            < windows[-1][1]
        ):
            raise ValueError(f"{file} ends before last drag")
    return times


def summarize(path, result, symbols):
    if (
        not result["benchmarkCompleted"]
        or result["errors"]
        or result["jitInstallFailures"]
    ):
        raise ValueError(f"Unsuccessful benchmark in {path}")
    scroll, profile = result["scroll"], result["profile"]
    if len(scroll["drags"]) != 8 or len(profile["drags"]) != 6:
        raise ValueError(f"Expected eight ordinary and six profiled drags in {path}")
    stats = dict(re.findall(r"(\w+)=(\d+)", " ".join(result["smp"])))
    times = sample_times(path, result, symbols)
    with (path / "guest.log").open(errors="replace") as log:
        reclaims = sum("[GlobalCodeCacheReclaimed]" in line for line in log)

    def per_frame(key):
        return round(times[key] / profile["frames"], 3)

    return dict(
        run=path.name,
        first_frame_s=round(result["milestones"]["firstFrame"], 2),
        home_s=round(result["milestones"]["desktop"], 2),
        fps=round(scroll["fps"], 2),
        p95_ms=round(scroll["intervalsMs"]["p95"], 2),
        gaps_over_50_ms=scroll["gapsOver50Ms"],
        profile_fps=round(profile["fps"], 2),
        interpreter_ms_frame=per_frame("threaded interpreter handlers"),
        jit_ms_frame=per_frame("generated guest Wasm JIT"),
        linked_ms_frame=per_frame("linked guest Wasm blocks"),
        emit_ms_frame=per_frame("emit"),
        install_ms_frame=per_frame("install"),
        global_reclaims=reclaims,
        **{
            key: int(stats[key])
            for key in ("compiles", "peer_reuses", "local_reuses", "evictions")
        },
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("symbols", type=Path)
    parser.add_argument("runs", type=Path, nargs="+")
    args = parser.parse_args()
    symbols = profiler["load_symbols"](args.symbols)
    writer = None
    for path in args.runs:
        result = json.loads((path / "result.json").read_text())
        identity = [
            result[key] for key in ("chrome", "native", "image", "config", "query")
        ]
        if writer is None:
            baseline = identity
        elif identity != baseline:
            raise ValueError(f"Mismatched benchmark environment in {path}")
        row = summarize(path, result, symbols)
        if writer is None:
            writer = csv.DictWriter(sys.stdout, fieldnames=row, lineterminator="\n")
            writer.writeheader()
        writer.writerow(row)


if __name__ == "__main__":
    main()
