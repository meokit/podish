"""Host-only diagnostic: retained EGLImage FBO texture -> actual shared GPU backing."""
import ctypes as C
import mmap
import sys
import tempfile

angle = sys.argv[1] == "--angle"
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
attributes = (i * 17)(0x3033, 1, 0x3040, 4, 0x3024, 8, 0x3023, 8,
                       0x3022, 8, 0x3021, 8, 0x3025, 24, 0x3026, 8, 0x3038)
config, count = ptr(), i()
assert bind("eglChooseConfig", u, ptr, ptr, ptr, i, ptr)(
    display, attributes, C.byref(config), 1, C.byref(count)) and count.value
android_format = (bind(f"podish_{backend}_linear_android_format", u, ptr, ptr)(display, config) if angle
                  else bind(f"podish_{backend}_linear_android_format", u, ptr)(config))
assert android_format == 1, android_format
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

width, height, pitch = 97, 63, 512
length = (pitch * height + mmap.PAGESIZE - 1) & ~(mmap.PAGESIZE - 1)
texture, sibling, fbo = u(), u(), u()
gen = gl("glGenTextures", None, i, ptr)
bindtex = gl("glBindTexture", None, u, u)
gen(1, C.byref(texture))
bindtex(0xde1, texture)
gl("glTexImage2D", None, u, i, i, i, i, i, u, u, ptr)(
    0xde1, 0, 0x1908, width, height, 0, 0x1908, 0x1401, None)
gl("glTexParameteri", None, u, u, i)(0xde1, 0x2801, 0x2600)
assert error() == 0
capture = bind(f"podish_{backend}_capture_write_texture", ptr, u, u, u)
release = bind(f"podish_{backend}_destroy_write_texture", None, ptr)
source = capture(texture.value, width, height)
assert source
create_image = C.CFUNCTYPE(ptr, ptr, ptr, u, ptr, ptr)(proc(b"eglCreateImageKHR"))
destroy_image = C.CFUNCTYPE(u, ptr, ptr)(proc(b"eglDestroyImageKHR"))
if angle:
    native_buffer = bind("podish_angle_write_texture_client_buffer", ptr, ptr)(source)
    assert native_buffer
    image = create_image(display, None, 0x34a7, native_buffer, (i * 1)(0x3038))
else:
    image = create_image(display, context, 0x30b1, texture.value, (i * 1)(0x3038))
assert image, hex(bind("eglGetError", i)())
gen(1, C.byref(sibling))
bindtex(0xde1, sibling)
gl("glEGLImageTargetTexture2DOES", None, u, ptr)(0xde1, image)
assert error() == 0
# Destroy original EGLImage token/source texture name: the actual GL
# sibling and opaque native writer source still name the optimal storage.
assert destroy_image(display, image)
gl("glDeleteTextures", None, i, ptr)(1, C.byref(texture))
gl("glGenFramebuffers", None, i, ptr)(1, C.byref(fbo))
gl("glBindFramebuffer", None, u, u)(0x8d40, fbo)
gl("glFramebufferTexture2D", None, u, u, u, u, i)(0x8d40, 0x8ce0, 0xde1, sibling, 0)
assert gl("glCheckFramebufferStatus", u, u)(0x8d40) == 0x8cd5
assert error() == 0
import_linear = bind(f"podish_{backend}_import_draw_linear", ptr, ptr, u64)
destroy = bind(f"podish_{backend}_destroy_draw_linear", i, ptr)
copy = bind(f"podish_{backend}_copy_write_linear", i, ptr, ptr, u, u, u, ptr)
with tempfile.TemporaryFile() as backing:
    backing.truncate(length)
    with mmap.mmap(backing.fileno(), length, access=mmap.ACCESS_WRITE) as data:
        imported = import_linear(C.addressof(C.c_char.from_buffer(data)), length)
        assert imported
        data[:] = b"\xa5" * length
        for bottom, bottom_pixel in [((1, 0, 0, .5), bytes([255, 0, 0, 128])),
                                     ((0, 0, 1, .25), bytes([0, 0, 255, 64]))]:
            gl("glBindFramebuffer", None, u, u)(0x8d40, fbo)
            clear_color(0, 1, 0, 1)
            clear(0x4000)
            enable(0xc11)
            scissor(0, 0, width, height // 2)
            clear_color(*bottom)
            clear(0x4000)
            disable(0xc11)
            assert error() == 0
            # The writer copy does not depend on the current FBO binding.
            gl("glBindFramebuffer", None, u, u)(0x8d40, 0)
            format_ = u(0x34324241)
            enable(0xDEAD)
            rc = copy(imported, source, width, height, pitch, C.byref(format_))
            assert rc == 0, rc
            assert error() == 0x0500 and error() == 0
            assert format_.value == 0x34324241
            top, lower = bytes(data[:4]), bytes(data[(height-1)*pitch:(height-1)*pitch+4])
            # EGLImage texture row zero is native buffer row zero, unlike a window swap.
            assert top == bottom_pixel and lower == bytes([0, 255, 0, 255]), (top, lower, bottom_pixel)
            assert bytes(data[width*4:pitch]) == b"\xa5" * (pitch-width*4)
        assert destroy(imported) == 0
gl("glDeleteFramebuffers", None, i, ptr)(1, C.byref(fbo))
gl("glDeleteTextures", None, i, ptr)(1, C.byref(sibling))
gl("glFinish", None)()
release(source)
assert make(display, None, None, None)
assert bind("eglDestroyContext", u, ptr, ptr)(display, context)
assert bind("eglDestroySurface", u, ptr, ptr)(display, surface)
if angle:
    bind("podish_angle_reset_linear_cache", None)()
    assert bind("eglTerminate", u, ptr)(display)
else:
    bind("podish_zink_shutdown_direct", None)()
print(f"PASS: native {backend} real EGLImage sibling FBO -> retained optimal source -> RGBA shared GPU copy")
