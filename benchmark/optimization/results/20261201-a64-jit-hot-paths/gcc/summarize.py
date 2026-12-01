#!/usr/bin/env python3
"""Join address-filtered AArch64 path counters to guest instructions and anchors."""
import argparse
from collections import Counter
import csv
import json
from pathlib import Path
import re

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("captures", type=Path)
parser.add_argument("ranges", type=Path)
parser.add_argument("output", type=Path)
parser.add_argument("--sites", type=Path, help="Retain detailed rows for these PCs, one per line")
args = parser.parse_args()
sites = {int(line.partition("#")[0], 0) for line in args.sites.read_text().splitlines()
         if line.partition("#")[0].strip()} if args.sites else None

functions = []
for line in args.ranges.read_text(encoding="utf-8").splitlines():
    source, _, desc = line.partition("#")
    if source.strip():
        start, end = map(lambda addr: int(addr, 0), source.split())
        functions.append((start, end, desc.strip()))

def load_counts(file):
    rows = {}
    with file.open(newline="", encoding="utf-8") as source:
        for row in csv.DictReader(source):
            pc = int(row.pop("pc"), 16)
            mode = row.pop("mode")
            counts = {key: int(value) for key, value in row.items()}
            external = sum(counts[key] for key in ("link_hit", "link_miss", "link_budget"))
            counts["taken_internal"] = counts["branch_taken"] - external
            counts["end_internal"] = counts["internal"] - counts["taken_internal"]
            if counts["taken_internal"] < 0 or counts["end_internal"] < 0:
                raise ValueError((file, hex(pc), mode, counts))
            rows.setdefault(pc, {})[mode] = counts
    return rows

def reduce_rows(rows):
    rows = tuple(rows)
    by_mode = {}
    for mode in ("interp", "jit"):
        totals = Counter()
        for entry in rows:
            totals.update({key: value for key, value in entry.get(mode, {}).items()
                           if key not in ("handler_offset", "threads")})
        by_mode[mode] = dict(totals)
    return by_mode

assembly = {}
for start, _, _ in functions:
    asm_file = args.captures / "static" / f"guest-0x{start:x}.txt"
    if not asm_file.exists():
        continue
    for line in asm_file.read_text(encoding="utf-8").splitlines():
        match = re.match(r"^\s*([\da-f]+):\s+([\da-f]{8})\s+(\S+)\s*(.*)", line)
        if match:
            pc, word, mnemonic, operands = match.groups()
            assembly[int(pc, 16)] = {"word": word, "mnemonic": mnemonic, "operands": operands}

paths = {}
for capture in sorted((args.captures / "counts").glob("*.csv")):
    counts = load_counts(capture)
    ranges = {}
    for start, end, name in functions:
        selected = {pc: value for pc, value in counts.items() if start <= pc < end}
        overlap = [pc for pc, record in selected.items()
                   if record.get("interp", {}).get("retired", 0) and record.get("jit", {}).get("retired", 0)]
        branch = []
        for pc in overlap:
            asm = assembly.get(pc, {})
            if re.fullmatch(r"b(?:\.[a-z]+)?|[ct]b[n]?z", asm.get("mnemonic", "")):
                match = re.search(r"(?:^|,\s*)([\da-f]+)\s+<", asm["operands"])
                if match and (target := int(match.group(1), 16)) < pc:
                    branch.append({"pc": hex(pc), "target": hex(target), "target_in_function": start <= target < end,
                                   "branch_taken": {mode: selected[pc][mode]["branch_taken"]
                                                    for mode in ("interp", "jit")}, **asm})
        memory = []
        for pc in overlap:
            record = selected[pc]
            if all(record[mode]["memory_fast"] or record[mode]["memory_replay"] for mode in ("interp", "jit")):
                memory.append(pc)
        ordered = sorted(overlap, key=lambda pc: min(selected[pc][mode]["retired"] for mode in ("interp", "jit")),
                         reverse=True)
        ranges[name] = {
            "address_range": [hex(start), hex(end)],
            "covered_pcs": {mode: sum(record.get(mode, {}).get("retired", 0) != 0 for record in selected.values())
                             for mode in ("interp", "jit")},
            "same_retired_pcs": len(overlap),
            "same_memory_pcs": len(memory),
            "same_retired_totals": reduce_rows(selected[pc] for pc in overlap),
            "totals": reduce_rows(selected.values()),
            "taken_backward_branches": sorted(branch, key=lambda item: int(item["pc"], 16)),
            "top_same_pc": [hex(pc) for pc in ordered[:12]],
            "pcs": {hex(pc): {"instruction": assembly.get(pc), **value}
                    for pc, value in sorted(selected.items()) if sites is None or pc in sites},
        }
    paths[capture.stem] = ranges

timings = {phase: [record for file in sorted((args.captures / phase).glob("*.json"))
                   for record in json.loads(file.read_text())] for phase in ("baseline", "counts", "dump")}
args.output.write_text(json.dumps({"timings": timings, "captures": paths}, indent=2) + "\n", encoding="utf-8")
