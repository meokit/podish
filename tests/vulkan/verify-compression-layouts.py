#!/usr/bin/env python3
"""Audit reviewed compressed image formats against the fixed Vulkan-Headers vk.xml.

This is a test/registry audit only. Normal guest ELF generation and bridge
build do not require the native SDK or vk.xml.
"""
import argparse
import hashlib
import pathlib
import re
import sys
import xml.etree.ElementTree as ET

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "graphics/bridge"))
from update_vulkan_registry import SHA256, REVISION

parser = argparse.ArgumentParser()
parser.add_argument("vkxml", type=pathlib.Path)
parser.add_argument("--complete", action="store_true", help="require every ETC2/EAC and ASTC LDR format")
args = parser.parse_args()
data = args.vkxml.read_bytes()
assert hashlib.sha256(data).hexdigest() == SHA256, "not the pinned registry " + REVISION
xml = ET.fromstring(data)
values = {e.get("name"): int(e.get("value")) for e in xml.findall("enums[@name='VkFormat']/enum")
          if e.get("value") is not None and e.get("value").isdigit()}
registry = {}
for f in xml.findall("formats/format"):
    if f.get("compressed") in ("ETC2", "EAC", "ASTC LDR"):
        name = f.get("name")
        w, h, depth = map(int, f.get("blockExtent").split(","))
        if depth != 1 or name not in values:
            continue # optional 3D/HDR/extension formats are not the LDR 2D core family
        registry[values[name]] = (name, w, h, int(f.get("blockSize")))
assert len(registry) == 38
source = (ROOT / "Podish.Core/Graphics/DirectVulkanTextureCopyLayout.cs").read_text()
reviewed = {int(f): (int(w), int(h), int(b)) for f,w,h,b in re.findall(r"new\((\d+),\s*(\d+),\s*(\d+),\s*(\d+)\)",source)
            if int(w) != 1 or int(h) != 1}
fixtures = (ROOT / "tests/vulkan/shaders/compressed-fixtures.h").read_text()
actual = {name:(int(w),int(h),int(b)) for name,w,h,b in
          re.findall(r"\{(VK_FORMAT_\w+_BLOCK),\s*(\d+),\s*(\d+),\s*(\d+),",fixtures)}
assert set(reviewed) <= set(registry), "unreviewed/non-LDR compressed format"
assert all(reviewed[f] == registry[f][1:] for f in reviewed), "production block geometry drift"
assert actual == {registry[f][0]: reviewed[f] for f in reviewed}, "GPU fixture coverage/layout drift"
if args.complete:
    assert set(reviewed) == set(registry), "missing family member"
print(f"PASS: {len(reviewed)}/{len(registry)} ETC2/EAC+ASTC LDR formats match pinned block geometry and GPU fixtures")
