#!/usr/bin/env python3
"""Audit current Vulkan 1.1 registry coverage (not a CTS assertion).

The former restricted-profile markdown matrix is retained as history.
"""
import argparse
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "graphics/bridge"))
from abi import VULKAN_FULL
from vulkan_codegen import REGISTRY, STRUCTURES, layout

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--check", action="store_true", help="audit without writing files (the default)")
parser.parse_args()
core = REGISTRY["core"]["1.1"]
exported = {entry[0] for entry in VULKAN_FULL}
assert set(core["commands"]) <= exported
aggregates = [name for name in core["types"] if name in STRUCTURES]
for name in aggregates:
    assert layout(name).size > 0
promoted = {name for name, ext in REGISTRY["promoted"].items()
            if ext["promotionPath"][-1] == "VK_VERSION_1_1"}
assert promoted <= set(REGISTRY["extensions"]) | set(REGISTRY["blacklist"])
print(f"PASS: {len(core['commands'])} core 1.1 commands, {len(aggregates)} aggregate spellings, "
      f"{len(promoted)} promoted extension groups audited")
