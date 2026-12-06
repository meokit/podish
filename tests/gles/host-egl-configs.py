#!/usr/bin/env python3
"""Enumerate the selected real native EGL implementation's framebuffer configs.

This is a host capability diagnostic, not a claim that the guest exposes or
can present all enumerated formats. No Android app or software fallback runs.
"""
import argparse
import ctypes as C
import json
from pathlib import Path

P, I, U = C.c_void_p, C.c_int, C.c_uint
ATTRIBUTES = {
    "red": 0x3024, "green": 0x3023, "blue": 0x3022, "alpha": 0x3021,
    "depth": 0x3025, "stencil": 0x3026, "buffer_size": 0x3020,
    "surface_type": 0x3033, "renderable_type": 0x3040, "conformant": 0x3042,
}


def enumerate_configs(angle_dir=None, zink_library=None, zink_driver=None):
    egl = C.CDLL(str(angle_dir / "libEGL.dylib" if angle_dir else zink_library))
    # Keep GLES and Vulkan implementation handles alive for the EGL display.
    native = C.CDLL(str(angle_dir / "libGLESv2.dylib" if angle_dir else zink_driver))

    def bind(name, result, *args, resolve=False):
        try:
            fn = getattr(egl, name)
        except AttributeError:
            if not resolve:
                raise
            address = proc(name.encode())
            if not address:
                raise RuntimeError(f"EGL entry unavailable: {name}")
            return C.CFUNCTYPE(result, *args)(address)
        fn.argtypes, fn.restype = args, result
        return fn

    proc = bind("eglGetProcAddress", P, C.c_char_p)
    if angle_dir:
        platform = C.CFUNCTYPE(P, U, P, P)(proc(b"eglGetPlatformDisplayEXT"))
        display = platform(0x3202, None, (I * 3)(0x3203, 0x3489, 0x3038))
        if not display or not bind("eglInitialize", U, P, P, P)(display, None, None):
            raise RuntimeError("Metal ANGLE display initialization failed")
        close = lambda: bind("eglTerminate", U, P)(display)
    else:
        display = bind("podish_zink_initialize_direct", P, P)(C.cast(native.vk_icdGetInstanceProcAddr, P))
        if not display:
            raise RuntimeError("Native Zink display initialization failed")
        close = bind("podish_zink_shutdown_direct", None)
    try:
        if not bind("eglBindAPI", U, U)(0x30a0):
            raise RuntimeError("EGL OpenGL ES API unavailable")
        get = bind("eglGetConfigs", U, P, P, I, P, resolve=True)
        attr = bind("eglGetConfigAttrib", U, P, P, I, P, resolve=True)
        count = I()
        if not get(display, None, 0, C.byref(count)) or not 0 < count.value <= 4096:
            raise RuntimeError("Invalid EGL config count")
        configs = (P * count.value)()
        if not get(display, configs, len(configs), C.byref(count)):
            raise RuntimeError("EGL config enumeration failed")
        rows = []
        for cfg in configs[:count.value]:
            row = {}
            for label, key in ATTRIBUTES.items():
                value = I()
                if not attr(display, cfg, key, C.byref(value)):
                    raise RuntimeError(f"EGL config attribute unavailable: {label}")
                row[label] = value.value
            rows.append(row)
        distinct = sorted({tuple(row.values()) for row in rows})
        return {"backend": "native-angle-metal" if angle_dir else "native-zink-kosmickrisp",
                "scope": "host EGL configuration only; guest support not established",
                "config_count": count.value,
                "distinct_configs": [dict(zip(ATTRIBUTES, row)) for row in distinct],
                "rgb888_no_alpha_pbuffer_depth16": any(
                    (row["red"], row["green"], row["blue"], row["alpha"]) == (8, 8, 8, 0)
                    and row["depth"] >= 16 and row["surface_type"] & 1
                    and row["renderable_type"] & 4 for row in rows)}
    finally:
        close()


def main():
    p = argparse.ArgumentParser(description=__doc__)
    mode = p.add_mutually_exclusive_group(required=True)
    mode.add_argument("--angle-dir", type=Path)
    mode.add_argument("--zink-library", type=Path)
    p.add_argument("--zink-driver", type=Path)
    args = p.parse_args()
    if bool(args.zink_library) != bool(args.zink_driver):
        p.error("Zink requires both the EGL library and its Vulkan driver")
    print(json.dumps(enumerate_configs(args.angle_dir, args.zink_library, args.zink_driver), indent=2))


if __name__ == "__main__":
    main()
