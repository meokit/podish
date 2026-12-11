#!/usr/bin/env python3
"""Audit all generated LP64 aggregate layouts against the pinned C headers."""
import argparse
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "graphics/bridge"))
from vulkan_codegen import GUEST, HOST, STRUCTURES, layout

NDK = "/opt/homebrew/share/android-ndk/toolchains/llvm/prebuilt/darwin-x86_64/bin/aarch64-linux-android33-clang"
# The disabled Android loader extension is deliberately absent from public
# Khronos headers. These private HAL declarations mirror the loader ABI.
PRIVATE = """
typedef VkFlags VkSwapchainImageUsageFlagsANDROID;
typedef struct VkNativeBufferUsage2ANDROID { uint64_t consumer, producer; } VkNativeBufferUsage2ANDROID;
typedef struct VkNativeBufferANDROID {
    VkStructureType sType; const void *pNext; const void *handle;
    int stride, format, usage; VkNativeBufferUsage2ANDROID usage2;
} VkNativeBufferANDROID;
typedef struct VkSwapchainImageCreateInfoANDROID {
    VkStructureType sType; const void *pNext; VkSwapchainImageUsageFlagsANDROID usage;
} VkSwapchainImageCreateInfoANDROID;
typedef struct VkPhysicalDevicePresentationPropertiesANDROID {
    VkStructureType sType; void *pNext; VkBool32 sharedImage;
} VkPhysicalDevicePresentationPropertiesANDROID;
"""


def source(profile):
    lines = ["#include <stddef.h>", "#include <vulkan/vulkan.h>", PRIVATE,
             '_Static_assert(sizeof(void*) == 8, "LP64 required");',
             '#if !defined(__aarch64__) && !defined(__arm64__)', '#error Expected ARM64 target', '#endif']
    members = 0
    for name in sorted(STRUCTURES):
        l = layout(name, profile)
        lines.extend([f'_Static_assert(sizeof({name}) == {l.size}, "{name} size");',
                      f'_Static_assert(_Alignof({name}) == {l.align}, "{name} align");'])
        for f in l.fields:
            # offsetof is forbidden on C bitfields. No selected structure has
            # bitfields; fail instead of silently reducing coverage.
            if f.bit_offset is not None:
                raise ValueError(f"Need bitfield storage audit for {name}.{f.name}")
            lines.append(f'_Static_assert(offsetof({name}, {f.name}) == {f.offset}, "{name}.{f.name}");')
            members += 1
    return "\n".join(lines), members


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("headers", type=Path)
    p.add_argument("--host-clang", default="clang")
    p.add_argument("--guest-clang", default=NDK)
    args = p.parse_args()
    (ROOT / ".tmp").mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT / ".tmp") as tmp:
        c = Path(tmp) / "audit.c"
        for profile, cc, flags in [(HOST, args.host_clang, ["-arch", "arm64"]), (GUEST, args.guest_clang, [])]:
            code, members = source(profile)
            c.write_text(code)
            subprocess.run([cc, *flags, "-std=c11", "-fsyntax-only", "-ferror-limit=0",
                            "-I", str(args.headers), str(c)], check=True)
            print(f"{profile.name}: {len(STRUCTURES)} aggregates, {members} member offsets, zero differences")


if __name__ == "__main__":
    main()
