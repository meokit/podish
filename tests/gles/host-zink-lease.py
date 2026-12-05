"""Exercise exclusive native EGL ownership and desktop GL without a guest."""
import ctypes as C
import sys

zink, vk = C.CDLL(sys.argv[1]), C.CDLL(sys.argv[2])
ptr, i, u = C.c_void_p, C.c_int, C.c_uint
resolver = C.cast(getattr(vk, "vkGetInstanceProcAddr", None)
                  or vk.vk_icdGetInstanceProcAddr, ptr)

def bind(name, result, *args):
    fn = getattr(zink, name)
    fn.restype, fn.argtypes = result, args
    return fn

direct = bind("podish_zink_initialize_direct", ptr, ptr)
release = bind("podish_zink_shutdown_direct", None)
display = direct(resolver)
assert display and not direct(resolver)
assert bind("eglBindAPI", u, u)(0x30a2)
config, count = ptr(), i()
attrs = (i * 11)(0x3033, 1, 0x3040, 8, 0x3024, 8, 0x3023, 8, 0x3022, 8, 0x3038)
assert bind("eglChooseConfig", u, ptr, ptr, ptr, i, ptr)(
    display, attrs, C.byref(config), 1, C.byref(count)) and count.value
context = bind("eglCreateContext", ptr, ptr, ptr, ptr, ptr)(
    display, config, None, (i * 5)(0x3098, 2, 0x30fb, 1, 0x3038))
surface = bind("eglCreatePbufferSurface", ptr, ptr, ptr, ptr)(
    display, config, (i * 5)(0x3057, 1, 0x3056, 1, 0x3038))
make = bind("eglMakeCurrent", u, ptr, ptr, ptr, ptr)
assert context and surface and make(display, surface, surface, context)
get_proc = bind("eglGetProcAddress", ptr, C.c_char_p)
version = C.CFUNCTYPE(C.c_char_p, u)(get_proc(b"glGetString"))(0x1f02)
assert version and not version.startswith(b"OpenGL ES"), version
print("Native desktop GL:", version.decode())
assert make(display, None, None, None)
assert bind("eglDestroySurface", u, ptr, ptr)(display, surface)
assert bind("eglDestroyContext", u, ptr, ptr)(display, context)
release()
assert direct(resolver)
release()
print("PASS: exclusive direct EGL display lease and reacquisition")
