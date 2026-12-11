#!/usr/bin/env python3
"""Enumerate the selected real native EGL implementation's framebuffer configs.

This is a host capability diagnostic, not a claim that the guest exposes or
can present all enumerated formats. Optionally attempt actual ES2/ES3
context creation and ESSL 300 compilation. No Android app or software
fallback runs.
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


def enumerate_configs(angle_dir=None, zink_library=None, zink_driver=None, *, probe_contexts=False):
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
        result = {"backend": "native-angle-metal" if angle_dir else "native-zink-kosmickrisp",
                "scope": "host EGL configuration only; guest support not established",
                "config_count": count.value,
                "distinct_configs": [dict(zip(ATTRIBUTES, row)) for row in distinct],
                "rgb888_no_alpha_pbuffer_depth16": any(
                    (row["red"], row["green"], row["blue"], row["alpha"]) == (8, 8, 8, 0)
                    and row["depth"] >= 16 and row["surface_type"] & 1
                    and row["renderable_type"] & 4 for row in rows)}
        if probe_contexts:
            # Function pointers alone are not evidence of an available GL
            # profile: EGL and Mesa may return dispatch stubs for unsupported
            # entry points. Attempt actual context creation on the same
            # RGBA8/D24/S8 pbuffer class used by HostGlLibrary.
            matches = [cfg for cfg, row in zip(configs, rows)
                       if tuple(row[k] for k in ("red", "green", "blue", "alpha",
                                                "depth", "stencil")) == (8, 8, 8, 8, 24, 8)
                       and row["surface_type"] & 1 and row["renderable_type"] & 4]
            if not matches:
                raise RuntimeError("No representative RGBA8/D24/S8 ES2 pbuffer config")
            create = bind("eglCreateContext", P, P, P, P, P)
            pbuffer = bind("eglCreatePbufferSurface", P, P, P, P)
            current = bind("eglMakeCurrent", U, P, P, P, P)
            destroy_ctx = bind("eglDestroyContext", U, P, P)
            destroy_surface = bind("eglDestroySurface", U, P, P)
            error = bind("eglGetError", I)
            profiles = []
            for version in (2, 3):
                # Select a matching ES3 config if advertised; otherwise try
                # the ES2 control config to record the actual rejection.
                candidate = next((cfg for cfg, row in zip(configs, rows)
                                  if cfg in matches and
                                  row["renderable_type"] & (64 if version == 3 else 4)),
                                 matches[0])
                row = {"requested_version": version}
                error()
                context = create(display, candidate, None, (I * 3)(0x3098, version, 0x3038))
                row["context_created"] = bool(context)
                row["egl_create_error"] = hex(error())
                if context:
                    surface = None
                    try:
                        surface = pbuffer(display, candidate, (I * 5)(0x3057, 16, 0x3056, 16, 0x3038))
                        row["made_current"] = bool(surface and current(display, surface, surface, context))
                        row["egl_current_error"] = hex(error())
                        if row["made_current"]:
                            string = C.CFUNCTYPE(C.c_char_p, U)(proc(b"glGetString"))
                            for key, enum in (("renderer", 0x1f01), ("version", 0x1f02),
                                              ("shading_language_version", 0x8b8c)):
                                value = string(enum)
                                row[key] = value.decode() if value else None
                            get_int = C.CFUNCTYPE(None, U, P)(proc(b"glGetIntegerv"))
                            for key, enum in (("max_texture_image_units", 0x8872),
                                              ("max_vertex_attribs", 0x8869)):
                                value = I()
                                get_int(enum, C.byref(value))
                                row[key] = value.value
                            if version == 3:
                                gl_error = C.CFUNCTYPE(U)(proc(b"glGetError"))
                                for key, enum in (("max_tf_separate_attribs", 0x8c8b),
                                                  ("max_tf_separate_components", 0x8c80),
                                                  ("max_tf_interleaved_components", 0x8c8a)):
                                    value = I(-1)
                                    get_int(enum, C.byref(value))
                                    row[key] = value.value
                                    row[key + "_error"] = hex(gl_error())
                                extensions = string(0x1f03) or b""
                                row["ext_transform_feedback"] = b"GL_EXT_transform_feedback" in extensions.split()
                                gen_tf = C.CFUNCTYPE(None, I, P)(proc(b"glGenTransformFeedbacks"))
                                delete_tf = C.CFUNCTYPE(None, I, P)(proc(b"glDeleteTransformFeedbacks"))
                                tf = U()
                                gen_tf(1, C.byref(tf))
                                row["gen_tf_error"] = hex(gl_error())
                                row["gen_tf_created"] = bool(tf.value)
                                if tf.value:
                                    delete_tf(1, C.byref(tf))
                            # Actual compiler check, not the presence of a
                            # glCompileShader function pointer.
                            make_shader = C.CFUNCTYPE(U, U)(proc(b"glCreateShader"))
                            shader_source = C.CFUNCTYPE(None, U, I, P, P)(proc(b"glShaderSource"))
                            compile_shader = C.CFUNCTYPE(None, U)(proc(b"glCompileShader"))
                            shader_iv = C.CFUNCTYPE(None, U, U, P)(proc(b"glGetShaderiv"))
                            delete_shader = C.CFUNCTYPE(None, U)(proc(b"glDeleteShader"))
                            shader = make_shader(0x8b31)  # GL_VERTEX_SHADER
                            if not shader:
                                raise RuntimeError("Unable to create host vertex shader")
                            try:
                                source = C.c_char_p(b"#version 300 es\nvoid main(){gl_Position=vec4(0.0);}")
                                shader_source(shader, 1, C.byref(source), None)
                                compile_shader(shader)
                                compiled = I()
                                shader_iv(shader, 0x8b81, C.byref(compiled))
                                row["essl300_vertex_shader_compiled"] = bool(compiled.value)
                            finally:
                                delete_shader(shader)
                    finally:
                        current(display, None, None, None)
                        if surface:
                            destroy_surface(display, surface)
                        destroy_ctx(display, context)
                profiles.append(row)
            result["context_profiles"] = profiles
            result["rgb888_no_alpha_es3_pbuffer_depth16"] = any(
                tuple(row[k] for k in ("red", "green", "blue", "alpha")) == (8, 8, 8, 0)
                and row["depth"] >= 16 and row["surface_type"] & 1
                and row["renderable_type"] & 64 for row in rows)
        return result
    finally:
        close()


def main():
    p = argparse.ArgumentParser(description=__doc__)
    mode = p.add_mutually_exclusive_group(required=True)
    mode.add_argument("--angle-dir", type=Path)
    mode.add_argument("--zink-library", type=Path)
    p.add_argument("--zink-driver", type=Path)
    p.add_argument("--probe-contexts", action="store_true",
                   help="Attempt real ES2/ES3 context creation and query the actual GL/GLSL versions")
    args = p.parse_args()
    if bool(args.zink_library) != bool(args.zink_driver):
        p.error("Zink requires both the EGL library and its Vulkan driver")
    print(json.dumps(enumerate_configs(args.angle_dir, args.zink_library, args.zink_driver,
                                       probe_contexts=args.probe_contexts), indent=2))


if __name__ == "__main__":
    main()
