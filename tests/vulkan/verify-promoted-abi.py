#!/usr/bin/env python3
"""Compare the reviewed promoted wire sizes and sTypes to pinned LP64 headers.
Uses a C compiler only in this ABI audit; never in guest library generation.
"""
import argparse
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "graphics/bridge"))
from abi import VULKAN_INVENTORY, VULKAN_PROMOTED_STRUCTURES

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("headers", type=Path)
p.add_argument("--cc", default="clang")
args = p.parse_args()
lines = ["#include <stddef.h>", "#include <vulkan/vulkan.h>", '_Static_assert(sizeof(void*) == 8, "LP64 required");']
for name, stype, size in VULKAN_PROMOTED_STRUCTURES:
    constant = VULKAN_INVENTORY["structures"][name]["members"][0]["values"]
    lines.extend([f'_Static_assert(sizeof({name}) == {size}, "{name} size");',
                  f'_Static_assert({constant} == {stype}, "{name} sType");',
                  f'_Static_assert(offsetof({name}, pNext) == 8, "{name} pNext");'])
for name, member, offset in [
    ("VkPhysicalDeviceProperties", "limits.maxImageDimension2D", 300),
    ("VkPhysicalDeviceProperties", "limits.maxImageArrayLayers", 312),
    ("VkPhysicalDeviceProperties", "limits.maxPushConstantsSize", 328),
    ("VkPhysicalDeviceProperties", "limits.maxMemoryAllocationCount", 332),
    ("VkPhysicalDeviceProperties", "limits.maxBoundDescriptorSets", 360),
    ("VkPhysicalDeviceProperties", "limits.maxViewports", 572),
    ("VkPhysicalDeviceProperties", "limits.maxViewportDimensions[0]", 576),
    ("VkPhysicalDeviceProperties", "limits.maxViewportDimensions[1]", 580),
    ("VkPhysicalDeviceProperties", "limits.maxFramebufferWidth", 660),
    ("VkPhysicalDeviceProperties", "limits.maxFramebufferHeight", 664),
    ("VkPhysicalDeviceProperties", "limits.maxFramebufferLayers", 668),
    ("VkPhysicalDeviceProperties", "limits.maxColorAttachments", 688),
    ("VkPhysicalDeviceFeatures2", "features", 16), ("VkPhysicalDeviceProperties2", "properties", 16),
    ("VkPhysicalDeviceMemoryProperties2", "memoryProperties", 16), ("VkQueueFamilyProperties2", "queueFamilyProperties", 16),
    ("VkFormatProperties2", "formatProperties", 16), ("VkImageFormatProperties2", "imageFormatProperties", 16),
    ("VkPhysicalDeviceImageFormatInfo2", "format", 16), ("VkPhysicalDeviceImageFormatInfo2", "flags", 32),
    ("VkPhysicalDeviceSparseImageFormatInfo2", "samples", 24), ("VkPhysicalDeviceSparseImageFormatInfo2", "tiling", 32),
    ("VkMemoryRequirements2", "memoryRequirements", 16), ("VkBufferMemoryRequirementsInfo2", "buffer", 16),
    ("VkImageMemoryRequirementsInfo2", "image", 16), ("VkImageSparseMemoryRequirementsInfo2", "image", 16),
    ("VkBindBufferMemoryInfo", "buffer", 16), ("VkBindBufferMemoryInfo", "memory", 24),
    ("VkBindBufferMemoryInfo", "memoryOffset", 32), ("VkBindImageMemoryInfo", "image", 16),
    ("VkBindImageMemoryInfo", "memory", 24), ("VkBindImageMemoryInfo", "memoryOffset", 32),
    ("VkMemoryMapInfo", "flags", 16), ("VkMemoryMapInfo", "memory", 24), ("VkMemoryMapInfo", "offset", 32),
    ("VkMemoryMapInfo", "size", 40), ("VkMemoryUnmapInfo", "memory", 24),
    ("VkPhysicalDeviceDriverProperties", "driverID", 16), ("VkPhysicalDeviceDriverProperties", "driverName", 20),
    ("VkPhysicalDeviceDriverProperties", "driverInfo", 276)]:
    lines.append(f'_Static_assert(offsetof({name}, {member}) == {offset}, "{name}.{member}");')
with tempfile.TemporaryDirectory() as d:
    source = Path(d) / "abi.c"
    source.write_text("\n".join(lines))
    subprocess.run([args.cc, "-std=c11", "-Wall", "-Werror", "-fsyntax-only", "-I", str(args.headers), str(source)], check=True)
print(f"PASS: {len(VULKAN_PROMOTED_STRUCTURES)} promoted LP64 structure layouts and sTypes")
