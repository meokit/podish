"""Host-only diagnostic: real GPU copy into file-backed pages, then inspect pixels."""
import ctypes as C
import mmap
import sys
import tempfile

angle = sys.argv[1] == "--angle"
es3_blit = "--es3-blit" in sys.argv
if es3_blit and not angle:
    raise SystemExit("ES3 blit test requires the actual ES3-capable host ANGLE profile")
if angle:
    from pathlib import Path
    directory = Path(sys.argv[2])
    lib = C.CDLL(str(directory / "libEGL.dylib"))
    native = C.CDLL(str(directory / "libGLESv2.dylib"))
else:
    lib, vk = C.CDLL(sys.argv[1]), C.CDLL(sys.argv[2])
    native = lib
backend = "angle" if angle else "zink"

def bind(name, result, *args):
    fn = getattr(native if name.startswith("podish_") else lib, name)
    fn.argtypes, fn.restype = args, result
    return fn

ptr, i, u, u64 = C.c_void_p, C.c_int, C.c_uint, C.c_uint64
if angle:
    proc = bind("eglGetProcAddress", ptr, C.c_char_p)
    platform = C.CFUNCTYPE(ptr, u, ptr, ptr)(proc(b"eglGetPlatformDisplayEXT"))
    display = platform(0x3202, None, (i * 3)(0x3203, 0x3489, 0x3038))
    assert display and bind("eglInitialize", u, ptr, ptr, ptr)(display, None, None)
else:
    resolver = C.cast(vk.vk_icdGetInstanceProcAddr, ptr)
    display = bind("podish_zink_initialize_direct", ptr, ptr)(resolver)
assert display
alignment = (bind(f"podish_{backend}_linear_alignment", u64, ptr)(display) if angle
             else bind(f"podish_{backend}_linear_alignment", u64)())
assert alignment and alignment <= mmap.PAGESIZE
assert bind("eglBindAPI", u, u)(0x30a0)
attributes = (i * 17)(0x3033, 1, 0x3040, 0x40 if es3_blit else 4, 0x3024, 8, 0x3023, 8,
                       0x3022, 8, 0x3021, 8, 0x3025, 24, 0x3026, 8, 0x3038)
config, count = ptr(), i()
assert bind("eglChooseConfig", u, ptr, ptr, ptr, i, ptr)(
    display, attributes, C.byref(config), 1, C.byref(count)) and count.value
android_format = (bind(f"podish_{backend}_linear_android_format", u, ptr, ptr)(display, config) if angle
                  else bind(f"podish_{backend}_linear_android_format", u, ptr)(config))
assert android_format == 1, android_format
context = bind("eglCreateContext", ptr, ptr, ptr, ptr, ptr)(
    display, config, None, (i * 3)(0x3098, 3 if es3_blit else 2, 0x3038))
surface = bind("eglCreatePbufferSurface", ptr, ptr, ptr, ptr)(
    display, config, (i * 5)(0x3057, 64, 0x3056, 64, 0x3038))
make = bind("eglMakeCurrent", u, ptr, ptr, ptr, ptr)
assert context and surface and make(display, surface, surface, context)
proc = bind("eglGetProcAddress", ptr, C.c_char_p)

def gl(name, result, *args):
    return C.CFUNCTYPE(result, *args)(proc(name.encode()))

error = gl("glGetError", u)
assert error() == 0
clear_color = gl("glClearColor", None, *([C.c_float] * 4))
clear = gl("glClear", None, u)
enable = gl("glEnable", None, u)
disable = gl("glDisable", None, u)
scissor = gl("glScissor", None, i, i, i, i)
length = (64 * 64 * 4 + mmap.PAGESIZE - 1) & ~(mmap.PAGESIZE - 1)
import_linear = bind(f"podish_{backend}_import_draw_linear", ptr, ptr, u64)
destroy = bind(f"podish_{backend}_destroy_draw_linear", i, ptr)
copy = bind(f"podish_{backend}_copy_draw_linear", i, ptr, u, u, u, ptr)
with tempfile.TemporaryFile() as backing:
    backing.truncate(length)
    with mmap.mmap(backing.fileno(), length, access=mmap.ACCESS_WRITE) as data:
        address = C.addressof(C.c_char.from_buffer(data))
        assert not import_linear(address + 1, length)
        imported = import_linear(address, length)
        assert imported
        try:
            format_ = u()
            assert copy(imported, 64, 64, 255, C.byref(format_)) < 0
            # First swap may occur before any default draw (real Android
            # GLThread does this while initializing). A legal pbuffer swap
            # must have an actual allocated default color attachment.
            format_.value = 0x34324241
            assert copy(imported, 64, 64, 256, C.byref(format_)) == 0
            assert format_.value == 0x34324241 and error() == 0
            if angle:
                # ANGLE explicitly initializes only its newly allocated,
                # otherwise undefined attachment, not an existing frame.
                assert data[:64 * 64 * 4] == bytes(64 * 64 * 4)
            format_.value = 0
            for bottom_color, bottom_bytes in [
                ((1, 0, 0, 1), bytes([0, 0, 255, 255])),
                ((0, 0, 1, 1), bytes([255, 0, 0, 255])),
            ]:
                clear_color(0, 1, 0, 1)
                clear(0x4000)
                enable(0xc11)
                scissor(0, 0, 64, 32)
                clear_color(*bottom_color)
                clear(0x4000)
                disable(0xc11)
                assert error() == 0
                assert copy(imported, 64, 64, 256, C.byref(format_)) == 0
                assert format_.value == 0x34325258
                # Diagnostic only: no readback in the real presentation path.
                assert data[:64 * 32 * 4] == bytes([0, 255, 0, 255]) * (64 * 32)
                assert data[64 * 32 * 4:64 * 64 * 4] == bottom_bytes * (64 * 32)
                assert error() == 0

            if es3_blit:
                # GLES3 games normally render to an offscreen target and use
                # a reversed destination rectangle to flip it for the window.
                # Validate both the GL default framebuffer and actual shared
                # presentation rows, not just GL state or a uniform clear.
                fb, texture = u(), u()
                gl("glGenFramebuffers", None, i, ptr)(1, C.byref(fb))
                gl("glGenTextures", None, i, ptr)(1, C.byref(texture))
                gl("glBindTexture", None, u, u)(0xde1, texture)
                gl("glTexImage2D", None, u, i, i, i, i, i, u, u, ptr)(0xde1, 0, 0x8058, 64, 64, 0, 0x1908, 0x1401, None)
                gl("glTexParameteri", None, u, u, i)(0xde1, 0x2801, 0x2600)
                gl("glBindFramebuffer", None, u, u)(0x8d40, fb)
                gl("glFramebufferTexture2D", None, u, u, u, u, i)(0x8d40, 0x8ce0, 0xde1, texture, 0)
                assert gl("glCheckFramebufferStatus", u, u)(0x8d40) == 0x8cd5
                clear_color(0, 1, 0, 1)
                clear(0x4000)
                enable(0xc11)
                scissor(0, 0, 64, 32)
                clear_color(1, 0, 0, 1)
                clear(0x4000)
                disable(0xc11)
                gl("glBindFramebuffer", None, u, u)(0x8ca9, 0) # GL_DRAW_FRAMEBUFFER
                gl("glBlitFramebuffer", None, *([i] * 8), u, u)(0, 0, 64, 64, 0, 64, 64, 0, 0x4000, 0x2600)
                assert error() == 0
                gl("glBindFramebuffer", None, u, u)(0x8ca8, 0) # GL_READ_FRAMEBUFFER
                pixel = (C.c_ubyte * 4)()
                read = gl("glReadPixels", None, i, i, i, i, u, u, ptr)
                read(1, 1, 1, 1, 0x1908, 0x1401, pixel)
                assert bytes(pixel) == bytes([0, 255, 0, 255]), ("GL bottom", bytes(pixel))
                read(1, 62, 1, 1, 0x1908, 0x1401, pixel)
                assert bytes(pixel) == bytes([255, 0, 0, 255]), ("GL top", bytes(pixel))
                format_.value = 0x34325258
                assert copy(imported, 64, 64, 256, C.byref(format_)) == 0
                assert data[:4] == bytes([0, 0, 255, 255]), ("shared top", data[:4])
                assert data[-4:] == bytes([0, 255, 0, 255]), ("shared bottom", data[-4:])
                assert error() == 0
                gl("glDeleteFramebuffers", None, i, ptr)(1, C.byref(fb))
                gl("glDeleteTextures", None, i, ptr)(1, C.byref(texture))
                print("PASS: actual ES3 reversed blit and top-first shared presentation")

            format_.value = 0x34325241
            clear_color(0.25, 0.5, 0.75, 0.5)
            clear(0x4000)
            assert copy(imported, 64, 64, 256, C.byref(format_)) == 0
            assert format_.value == 0x34325241
            assert data[:4] == bytes([191, 128, 64, 128]), data[:4]
            format_.value = 0x34324241
            assert copy(imported, 64, 64, 256, C.byref(format_)) == 0
            assert format_.value == 0x34324241
            assert data[:4] == bytes([64, 128, 191, 128]), data[:4]
            format_.value = 0x12345678
            assert copy(imported, 64, 64, 256, C.byref(format_)) < 0
            assert data[:4] == bytes([64, 128, 191, 128])
            format_.value = 0x34325258
            clear_color(0, 1, 0, 1)
            clear(0x4000)
            enable(0xc11)
            scissor(0, 0, 64, 32)
            clear_color(0, 0, 1, 1)
            clear(0x4000)
            disable(0xc11)

            read_surface = bind("eglCreatePbufferSurface", ptr, ptr, ptr, ptr)(
                display, config, (i * 5)(0x3057, 64, 0x3056, 64, 0x3038))
            assert read_surface and make(display, read_surface, read_surface, context)
            clear_color(0, 0, 0, 1)
            clear(0x4000)
            assert make(display, surface, read_surface, context)
            assert copy(imported, 64, 64, 256, C.byref(format_)) == 0
            assert data[:4] == bytes([0, 255, 0, 255])
            assert make(display, surface, surface, context)
            assert bind("eglDestroySurface", u, ptr, ptr)(display, read_surface)

            # Swapping an EGL draw surface must not copy the guest's bound
            # user FBO or disturb its binding.
            fbo, rb, bound = u(), u(), i()
            gl("glGenFramebuffers", None, i, ptr)(1, C.byref(fbo))
            gl("glGenRenderbuffers", None, i, ptr)(1, C.byref(rb))
            gl("glBindFramebuffer", None, u, u)(0x8d40, fbo)
            gl("glBindRenderbuffer", None, u, u)(0x8d41, rb)
            gl("glRenderbufferStorage", None, u, u, i, i)(0x8d41, 0x8056, 64, 64)
            gl("glFramebufferRenderbuffer", None, u, u, u, u)(0x8d40, 0x8ce0, 0x8d41, rb)
            assert gl("glCheckFramebufferStatus", u, u)(0x8d40) == 0x8cd5
            clear_color(0, 0, 0, 1)
            clear(0x4000)
            enable(0xDEAD)  # pending guest GL error must survive presentation
            assert copy(imported, 64, 64, 256, C.byref(format_)) == 0
            assert error() == 0x0500 and error() == 0
            gl("glGetIntegerv", None, u, ptr)(0x8ca6, C.byref(bound))
            assert bound.value == fbo.value
            assert data[:4] == bytes([0, 255, 0, 255])
            assert data[64 * 32 * 4:64 * 32 * 4 + 4] == bytes([255, 0, 0, 255])
            fresh = bind("eglCreatePbufferSurface", ptr, ptr, ptr, ptr)(
                display, config, (i * 5)(0x3057, 64, 0x3056, 64, 0x3038))
            assert fresh and make(display, fresh, fresh, context)
            clear_color(1, 0, 1, 1)
            clear(0x4000)  # only the private FBO, not the new default target
            format_.value = 0x34324241
            assert copy(imported, 64, 64, 256, C.byref(format_)) == 0
            gl("glGetIntegerv", None, u, ptr)(0x8ca6, C.byref(bound))
            assert bound.value == fbo.value
            pixel = (C.c_ubyte * 4)()
            gl("glReadPixels", None, i, i, i, i, u, u, ptr)(0, 0, 1, 1, 0x1908, 0x1401, pixel)
            assert tuple(pixel) == (255, 0, 255, 255) and error() == 0
            if angle:
                assert data[:64 * 64 * 4] == bytes(64 * 64 * 4)
            assert make(display, surface, surface, context)
            assert bind("eglDestroySurface", u, ptr, ptr)(display, fresh)
            gl("glBindFramebuffer", None, u, u)(0x8d40, 0)
            gl("glDeleteFramebuffers", None, i, ptr)(1, C.byref(fbo))
            gl("glDeleteRenderbuffers", None, i, ptr)(1, C.byref(rb))
            assert error() == 0
        finally:
            assert destroy(imported) == 0
assert make(display, None, None, None)
assert bind("eglDestroyContext", u, ptr, ptr)(display, context)
assert bind("eglDestroySurface", u, ptr, ptr)(display, surface)
if angle:
    bind("podish_angle_reset_linear_cache", None)()
    assert bind("eglTerminate", u, ptr)(display)
else:
    bind("podish_zink_shutdown_direct", None)()
print(f"PASS: native {backend} GPU copy, real alignment, cached import, two color patterns and orientation")
