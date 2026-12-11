"""Host-only diagnostic: sample shared GPU publications through a real EGL image/optimal GL texture."""
import ctypes as C
import mmap
import os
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
read_formats = (bind(f"podish_{backend}_linear_read_formats", u, ptr)(display) if angle
                else bind(f"podish_{backend}_linear_read_formats", u)())
assert read_formats & ((1 << 1) | (1 << 2) | (1 << 5)) == ((1 << 1) | (1 << 2) | (1 << 5)), hex(read_formats)
context = bind("eglCreateContext", ptr, ptr, ptr, ptr, ptr)(
    display, config, None, (i * 3)(0x3098, 2, 0x3038))
surface = bind("eglCreatePbufferSurface", ptr, ptr, ptr, ptr)(
    display, config, (i * 5)(0x3057, 97, 0x3056, 63, 0x3038))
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
reader_format = {"BGRA": 0x34325241, "RGBA": 0x34324241, "RGBX": 0x34324258}[
    os.getenv("PODISH_TEST_READER_FORMAT", "BGRA")]
# RGBX deliberately samples an actual RGBA publication with non-opaque
# alpha; the reader must force alpha=1 without changing the other colors.
format_ = u(0x34324241 if reader_format == 0x34324258 else reader_format)
import_linear = bind(f"podish_{backend}_import_draw_linear", ptr, ptr, u64)
destroy = bind(f"podish_{backend}_destroy_draw_linear", i, ptr)
copy = bind(f"podish_{backend}_copy_draw_linear", i, ptr, u, u, u, ptr)

def shader(kind, code):
    name = gl("glCreateShader", u, u)(kind)
    strings = (C.c_char_p * 1)(code)
    gl("glShaderSource", None, u, i, ptr, ptr)(name, 1, strings, None)
    gl("glCompileShader", None, u)(name)
    ok = i()
    gl("glGetShaderiv", None, u, u, ptr)(name, 0x8b81, C.byref(ok))
    if not ok.value:
        log = C.create_string_buffer(4096)
        gl("glGetShaderInfoLog", None, u, i, ptr, ptr)(name, len(log), None, log)
        raise AssertionError(log.value)
    return name

def program(external=False):
    vertex = shader(0x8b31, b"attribute vec2 p; varying vec2 uv; void main(){gl_Position=vec4(p,0.,1.);uv=(p+1.)*.5;}")
    fragment = shader(0x8b30, (b"#extension GL_OES_EGL_image_external : require\n" if external else b"") +
        b"precision mediump float; varying vec2 uv; uniform " +
        (b"samplerExternalOES" if external else b"sampler2D") +
        b" image; void main(){gl_FragColor=texture2D(image,uv);}")
    name = gl("glCreateProgram", u)()
    for s in (vertex, fragment):
        gl("glAttachShader", None, u, u)(name, s)
    gl("glBindAttribLocation", None, u, u, C.c_char_p)(name, 0, b"p")
    gl("glLinkProgram", None, u)(name)
    ok = i()
    gl("glGetProgramiv", None, u, u, ptr)(name, 0x8b82, C.byref(ok))
    assert ok.value
    for s in (vertex, fragment):
        gl("glDeleteShader", None, u)(s)
    return name

def draw_sample(prog, target, texture, y=None):
    gl("glUseProgram", None, u)(prog)
    gl("glBindTexture", None, u, u)(target, texture)
    vertices = (C.c_float * 6)(-1, -1, 3, -1, -1, 3)
    gl("glVertexAttribPointer", None, u, i, u, C.c_ubyte, i, ptr)(0, 2, 0x1406, 0, 0, vertices)
    gl("glEnableVertexAttribArray", None, u)(0)
    gl("glViewport", None, i, i, i, i)(0, 0, width, height)
    gl("glDrawArrays", None, u, i, i)(4, 0, 3)
    gl("glFinish", None)()
    assert error() == 0
    # Diagnostic readback only: assert actual pixels from the GPU sampler.
    pixel = (C.c_ubyte * 4)()
    gl("glReadPixels", None, i, i, i, i, u, u, ptr)(width // 2, height // 2 if y is None else y, 1, 1, 0x1908, 0x1401, pixel)
    assert error() == 0
    return tuple(pixel)

get_string = gl("glGetString", C.c_char_p, u)
extensions = get_string(0x1f03)
external = angle and b"GL_OES_EGL_image_external" in extensions.split()
target = 0x8d65 if external else 0x0de1
print("Sampling target", hex(target), "BGRA extension", b"GL_EXT_texture_format_BGRA8888" in extensions.split())
prog = program(external)
texture = u()
gl("glGenTextures", None, i, ptr)(1, C.byref(texture))
gl("glBindTexture", None, u, u)(target, texture)
for parameter, value in ((0x2801, 0x2600), (0x2800, 0x2600), (0x2802, 0x812f), (0x2803, 0x812f)):
    gl("glTexParameteri", None, u, u, i)(target, parameter, value)
assert error() == 0
with tempfile.TemporaryFile() as backing:
    backing.truncate(length)
    with mmap.mmap(backing.fileno(), length, access=mmap.ACCESS_WRITE) as data:
        address = C.addressof(C.c_char.from_buffer(data))
        producer = import_linear(address, length)
        assert producer
        create_image = C.CFUNCTYPE(ptr, ptr, ptr, u, ptr, ptr)(proc(b"eglCreateImageKHR"))
        destroy_image = C.CFUNCTYPE(u, ptr, ptr)(proc(b"eglDestroyImageKHR"))
        if angle:
            reader = bind("podish_angle_import_read_linear", ptr, ptr, ptr, u64, u, u, u, u)(
                display, address, length, width, height, pitch, reader_format)
            assert reader
            image = create_image(display, None, 0x34a7, reader, (i * 1)(0x3038))
            assert image, hex(bind("eglGetError", i)())
            gl("glEGLImageTargetTexture2DOES", None, u, ptr)(target, image)
            assert error() == 0
        else:
            internal = {0x34325241: 0x80e1, 0x34324241: 0x1908, 0x34324258: 0x1907}[reader_format]
            gl("glTexImage2D", None, u, i, i, i, i, i, u, u, ptr)(
                target, 0, internal, width, height, 0, internal, 0x1401, None)
            assert error() == 0
            reader = bind("podish_zink_import_read_linear", ptr, ptr, u64)(address, length)
            assert reader
            refresh = bind("podish_zink_copy_linear_to_texture", i, ptr, u, u, u, u, u)
            image = create_image(display, context, 0x30b1, texture.value, (i * 1)(0x3038))
            assert image, hex(bind("eglGetError", i)())
        # A second texture sibling must see the same storage; do not make
        # one optimal copy per guest texture binding.
        sibling = u()
        gl("glGenTextures", None, i, ptr)(1, C.byref(sibling))
        gl("glBindTexture", None, u, u)(target, sibling)
        for parameter, value in ((0x2801, 0x2600), (0x2800, 0x2600), (0x2802, 0x812f), (0x2803, 0x812f)):
            gl("glTexParameteri", None, u, u, i)(target, parameter, value)
        gl("glEGLImageTargetTexture2DOES", None, u, ptr)(target, image)
        assert error() == 0
        for color, expected in (((1, 0, 0, .5), (255, 0, 0, 128)), ((0, 1, 0, 1), (0,255,0,255))):
            clear_color(*color)
            clear(0x4000)
            assert copy(producer, width, height, pitch, C.byref(format_)) == 0
            if reader_format == 0x34324258:
                expected = expected[:3] + (255,)
            if not angle:
                result = refresh(reader, texture.value, width, height, pitch, reader_format)
                assert result == 0, result
            clear_color(0, 0, 0, 0)
            clear(0x4000)
            pixel = draw_sample(prog, target, texture)
            assert pixel == expected, (pixel, expected)
            # Sample the same publication again without copying/uploading.
            clear(0x4000)
            assert draw_sample(prog, target, sibling) == expected

        # Window swap transforms GL bottom-first draw storage to top-first
        # native buffer rows, while an EGLImage reader aliases those rows
        # directly. Its texture y=0 must sample actual buffer row zero.
        clear_color(0, 1, 0, 1)
        clear(0x4000)
        enable(0xc11)
        scissor(0, 0, width, height // 2)
        clear_color(1, 0, 0, 1)
        clear(0x4000)
        disable(0xc11)
        assert copy(producer, width, height, pitch, C.byref(format_)) == 0
        if not angle:
            assert refresh(reader, texture.value, width, height, pitch, reader_format) == 0
        clear_color(0, 0, 0, 0)
        clear(0x4000)
        assert draw_sample(prog, target, texture, y=1) == (0, 255, 0, 255)
        assert draw_sample(prog, target, sibling, y=height-2) == (255, 0, 0, 255)
        print("PASS: native EGLImage reader preserves native buffer row order")

        gl("glDeleteTextures", None, i, ptr)(2, (u * 2)(texture.value, sibling.value))
        gl("glFinish", None)()
        assert destroy_image(display, image)
        if angle:
            bind("podish_angle_destroy_read_linear", None, ptr)(reader)
        else:
            assert destroy(reader) == 0
        assert destroy(producer) == 0
gl("glDeleteProgram", None, u)(prog)
assert make(display, None, None, None)
assert bind("eglDestroyContext", u, ptr, ptr)(display, context)
assert bind("eglDestroySurface", u, ptr, ptr)(display, surface)
if angle:
    bind("podish_angle_reset_linear_cache", None)()
    assert bind("eglTerminate", u, ptr)(display)
else:
    bind("podish_zink_shutdown_direct", None)()
print(f"PASS: {backend} GPU sampling of two publications in format {reader_format:08x} through one native reader import and GL texture")
