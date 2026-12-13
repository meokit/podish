"""Count slots and adjacent successors in sampled Settings FAMS block records."""

import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path


def collect(trace):
    run = json.loads((trace / "result.json").read_text())
    windows = [
        (drag["start"] / 1000, drag["end"] / 1000)
        for group in ("scroll", "profile")
        for drag in run[group]["drags"]
    ]
    counts = Counter()
    pairs = defaultdict(Counter)
    with (trace / "console.log").open() as log:
        for line in log:
            if "warning FAMS " not in line:
                continue
            timestamp = float(line.split()[0])
            if not any(start <= timestamp < end for start, end in windows):
                continue
            for lane, size, *slots in json.loads(line.split(" FAMS ", 1)[1]):
                counts.update(slots)
                # Slot 0 counts a block exit and stays in the denominator.
                for current, successor in zip(slots, slots[1:] + [0]):
                    pairs[current][successor] += 1
    if not counts:
        raise ValueError("No sampled handler blocks during the drag windows")
    return counts, pairs


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("trace", type=Path)
    parser.add_argument("out", type=Path)
    args = parser.parse_args()
    counts, pairs = collect(args.trace)
    args.out.mkdir(parents=True, exist_ok=True)
    for name, data in (("counts", counts), ("pairs", pairs)):
        (args.out / f"{name}.json").write_text(json.dumps(data, sort_keys=True) + "\n")
