"""Host-only diagnostic: real GPU copy into file-backed pages, then inspect pixels."""
import ctypes as C
import mmap
import sys
import tempfile

lib, vk = C.CDLL(sys.argv[1]), C.CDLL(sys.argv[2])

def bind(name, result, *args):
    fn = getattr(lib, name)
    fn.argtypes, fn.restype = args, result
    return fn

ptr, i, u, u64 = C.c_void_p, C.c_int, C.c_uint, C.c_uint64
resolver = C.cast(getattr(vk, "vkGetInstanceProcAddr", None)
                  or vk.vk_icdGetInstanceProcAddr, ptr)
display = bind("podish_zink_initialize_direct", ptr, ptr)(resolver)
assert display
alignment = bind("podish_zink_linear_alignment", u64)()
assert alignment and alignment <= mmap.PAGESIZE
assert bind("eglBindAPI", u, u)(0x30a0)
attributes = (i * 17)(0x3033, 1, 0x3040, 4, 0x3024, 8, 0x3023, 8,
                       0x3022, 8, 0x3021, 8, 0x3025, 24, 0x3026, 8, 0x3038)
config, count = ptr(), i()
assert bind("eglChooseConfig", u, ptr, ptr, ptr, i, ptr)(
    display, attributes, C.byref(config), 1, C.byref(count)) and count.value
context = bind("eglCreateContext", ptr, ptr, ptr, ptr, ptr)(
    display, config, None, (i * 3)(0x3098, 2, 0x3038))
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
import_linear = bind("podish_zink_import_draw_linear", ptr, ptr, u64)
destroy = bind("podish_zink_destroy_draw_linear", i, ptr)
copy = bind("podish_zink_copy_draw_linear", i, ptr, u, u, u, ptr)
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
            assert copy(imported, 64, 64, 256, C.byref(format_)) == 0
            gl("glGetIntegerv", None, u, ptr)(0x8ca6, C.byref(bound))
            assert bound.value == fbo.value
            assert data[:4] == bytes([0, 255, 0, 255])
            assert data[64 * 32 * 4:64 * 32 * 4 + 4] == bytes([255, 0, 0, 255])
            gl("glBindFramebuffer", None, u, u)(0x8d40, 0)
            gl("glDeleteFramebuffers", None, i, ptr)(1, C.byref(fbo))
            gl("glDeleteRenderbuffers", None, i, ptr)(1, C.byref(rb))
            assert error() == 0
        finally:
            assert destroy(imported) == 0
assert make(display, None, None, None)
assert bind("eglDestroyContext", u, ptr, ptr)(display, context)
assert bind("eglDestroySurface", u, ptr, ptr)(display, surface)
bind("podish_zink_shutdown_direct", None)()
print("PASS: native Zink GPU copy, real alignment, cached import, two color patterns and orientation")
