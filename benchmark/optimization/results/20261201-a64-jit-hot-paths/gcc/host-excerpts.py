#!/usr/bin/env python3
"""Disassemble the matching integrated interpreter handlers and selected counter-free JIT objects."""
import argparse
import csv
from pathlib import Path
import re
import subprocess

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("root", type=Path)
p.add_argument("baseline", type=Path)
p.add_argument("output", type=Path)
p.add_argument("--objdump", default="/opt/homebrew/opt/llvm@21/bin/llvm-objdump")
args = p.parse_args()

def read_symbols(path):
    records = {}
    for line in path.read_text().splitlines():
        if match := re.match(r"^([a-f0-9]{16})\s+([Tt])\s+(\S+)$", line):
            address, _, name = match.groups()
            records[int(address, 16)] = name
    return records

stat = args.root / "captures/static"
jit = args.root / "captures/dump/cc1-default-trial0"
probe = read_symbols(stat / "probe-nm.txt")
baseline = read_symbols(stat / "baseline-nm.txt")
by_name = {name: address for address, name in baseline.items()}
with (args.root / "captures/counts/cc1-default-trial0.csv").open() as source:
    offsets = {int(row["pc"], 16): int(row["handler_offset"]) for row in csv.DictReader(source)
               if row["mode"] == "interp" and int(row["handler_offset"])}

def disasm(image, start, end, jit_lines=False):
    extra = ["--line-numbers", "--reloc"] if jit_lines else []
    raw = subprocess.check_output([args.objdump, "-d", *extra, f"--start-address={start:#x}",
                                   f"--stop-address={end:#x}", str(image)], text=True)
    # Remove the repetitive demangled template argument lists on local targets.
    return re.sub(r"\s+<(?:ltmp0[^>]*|__ZN8fiberish7aarch646detail15DispatchWrapper[^>]*)>(?=\n)",
                  "", raw).strip()

sections = []
for pc, name in [(0xc11790, "ldrh w1, [x19]"), (0xc11794, "b.ne 0xc11a58"),
                 (0xf61e20, "ldr x7, [x8, x6]"), (0xf61e24, "str x7, [x0, x6]"),
                 (0xf61e88, "cbnz w1, 0xf61e18")]:
    symbol = probe[offsets[pc]]
    start = by_name[symbol]
    end = min(address for address in baseline if address > start)
    sections += [f"Interpreter guest {pc:#x} ({name})\n{disasm(args.baseline, start, end)}"]

# These object identities and offsets record the published capture. New cold
# runs can select different members, so their symbol IDs/offsets can differ.
for recipe, start, end, description in [
    ("FiberArmJitPage_309", 0x0, 0x80, "guest 0xc11790 (line 485) and 0xc11794 (line 486)"),
    ("FiberArmJitPage_309", 0x618, 0x63c, "guest 0xc11790 replay after a failed guard"),
    ("FiberArmJitPage_19", 0x220, 0x28c, "guest 0xf61e20 (line 905) and 0xf61e24 (line 906)"),
    ("FiberArmJitBlock_32", 0x2c, 0x84, "guest 0xf61e88 (line 931), external linked branch and resolver"),
]:
    sections += [f"Counter-free JIT {recipe}, {description}\n{disasm(jit / (recipe + '.o'), start, end, True)}"]
args.output.write_text("\n\n".join(sections) + "\n", encoding="utf-8")
