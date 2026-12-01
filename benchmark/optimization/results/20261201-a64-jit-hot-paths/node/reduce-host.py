#!/usr/bin/env python3
"""Match macOS sample leaf addresses to the corresponding JIT object snapshots."""

import argparse
from bisect import bisect_right
from collections import Counter
import csv
import json
from pathlib import Path
import re
import runpy
import subprocess

from reduce import read_ranges, group_counts, select_pcs


def active_leaves(path, definitions):
    stack = []
    leaves = Counter()

    def close(depth):
        while stack and stack[-1][0] >= depth:
            _, count, name, address, children = stack.pop()
            if stack:
                stack[-1][-1] += count
            if count > children and name not in definitions["WAIT_LEAVES"]:
                leaves[address] += count - children

    for line in path.read_text(errors="replace").splitlines():
        if line.startswith("Total number in stack"):
            break
        if definitions["SAMPLE_THREAD"].match(line):
            close(0)
        elif match := definitions["SAMPLE_FRAME"].match(line):
            prefix, count, name, _ = match.groups()
            depth = len(prefix)
            close(depth)
            address = re.search(r"\[0x([\da-f]+)[,\]]", line[match.end():])
            stack.append([depth, int(count), name, int(address[1], 16) if address else None, 0])
    close(0)
    return leaves


def object_mapping(entry_path, llvm_bin):
    stem = entry_path.name.removesuffix(".entries.csv")
    obj = entry_path.with_name(stem + ".o")
    sections = subprocess.check_output(
        [llvm_bin / "llvm-objdump", "--section-headers", "--syms", obj], text=True)
    section = re.search(r"^\s*\d+\s+__text\s+([\da-f]+)\s+([\da-f]+)\s+TEXT", sections, re.M)
    size, start = (int(value, 16) for value in section.groups())
    symbols = {
        name: int(address, 16)
        for address, name in re.findall(r"^([\da-f]+)\s+[^\n]*?__TEXT,__text\s+_(\S+)$", sections, re.M)
    }
    with entry_path.open(newline="") as source:
        slides = {int(row["host_entry"], 16) - symbols[row["member"]] for row in csv.DictReader(source)}
    if len(slides) != 1:
        raise ValueError("wrapper addresses disagree on text slide")
    slide, = slides
    with entry_path.with_name(stem + ".csv").open(newline="") as source:
        pages = {int(row["guest_pc"], 16) - int(row["offset"]) for row in csv.DictReader(source)}
    page, = pages
    lines = subprocess.check_output([llvm_bin / "llvm-dwarfdump", "--debug-line", obj], text=True)
    debug_locations = [
        (int(address, 16) + slide, page + (int(line) - 1) * 4 if int(line) and "end_sequence" not in flags else None)
        for address, line, flags in re.findall(r"^(0x[\da-f]+)\s+(\d+)\s+([^\n]*)$", lines, re.M)
    ]
    debug_locations.sort(key=lambda pair: pair[0])
    addresses, pcs = zip(*debug_locations) if debug_locations else ((), ())
    return (start + slide, start + slide + size, addresses, pcs)


def main():
    home = Path(__file__).resolve().parent
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("job", choices=("cold", "workers"))
    parser.add_argument("capture", type=Path, help="dump-host output folder")
    parser.add_argument("--previous", type=Path, required=True)
    parser.add_argument("--llvm-bin", type=Path, default=Path("/opt/homebrew/opt/llvm/bin"))
    args = parser.parse_args()
    metadata = json.loads((home / "sites.json").read_text())[args.job]
    ranges = read_ranges(metadata["ranges"])
    windows = read_ranges(metadata["windows"])
    definitions = runpy.run_path(str(args.previous / "summarize.py"))
    run = args.capture / "run"
    leaf_counts = active_leaves(run / "host.sample", definitions)
    if not leaf_counts:
        raise ValueError("sample has no active leaf observations")
    mappings = re.findall(r"^Untagged\s+([\da-f]+)-([\da-f]+)\s+\[128\.0M[^\]]+\] rwx/rwx",
                          (run / "vmmap.txt").read_text(errors="replace"), re.M)
    arena = tuple(int(address, 16) for address in mappings[0]) if len(mappings) == 1 else None

    objects = {}
    unresolved = {}
    for entry in sorted((args.capture / "dump").glob("*.entries.csv")):
        try:
            mapping = object_mapping(entry, args.llvm_bin)
            if arena and not arena[0] <= mapping[0] < mapping[1] <= arena[1]:
                raise ValueError("text range falls outside the executable arena snapshot")
            objects[entry.name] = mapping
        except (AttributeError, KeyError, ValueError, subprocess.CalledProcessError) as error:
            unresolved[entry.name] = str(error)

    matched = Counter()
    guest_pc_counts = Counter()
    no_debug_line = ambiguous = 0
    for address, count in leaf_counts.items():
        if address is None:
            continue
        matches = [(name, addresses, pcs) for name, (start, end, addresses, pcs) in objects.items()
                   if start <= address < end]
        if len(matches) > 1:
            ambiguous += count
        elif matches:
            name, addresses, pcs = matches[0]
            matched[name] += count
            index = bisect_right(addresses, address) - 1
            if index >= 0 and pcs[index] is not None:
                guest_pc_counts[pcs[index]] += count
            else:
                no_debug_line += count

    print(json.dumps({
        "active_leaf_samples": sum(leaf_counts.values()),
        "arena": [hex(address) for address in arena] if arena else None,
        "arena_leaf_samples": sum(count for address, count in leaf_counts.items()
                                  if address is not None and arena[0] <= address < arena[1]) if arena else None,
        "matched_object_samples": dict(matched),
        "mapped_objects": {name: [hex(start), hex(end)] for name, (start, end, _, _) in objects.items()},
        "unresolved_objects": unresolved,
        "ambiguous_samples": ambiguous,
        "samples_without_debug_line": no_debug_line,
        "ranges": group_counts(guest_pc_counts, ranges),
        "windows": group_counts(guest_pc_counts, windows),
        "selected_pcs": {hex(pc): count for pc, count in sorted(select_pcs(guest_pc_counts, ranges).items())},
    }, indent=2))


if __name__ == "__main__":
    main()
