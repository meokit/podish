"""Exercise real framework ownership in one process, without a guest."""
import ctypes
import sys

zink = ctypes.CDLL(sys.argv[1])
vk = ctypes.CDLL(sys.argv[2])
resolver = ctypes.cast(getattr(vk, "vkGetInstanceProcAddr", None)
                       or vk.vk_icdGetInstanceProcAddr, ctypes.c_void_p)

def bind(name, result, *args):
    fn = getattr(zink, name)
    fn.restype, fn.argtypes = result, args
    return fn

ptr = ctypes.c_void_p
direct = bind("podish_zink_initialize_direct", ptr, ptr)
release_direct = bind("podish_zink_shutdown_direct", None)
legacy = bind("podish_zink_initialize", ctypes.c_int, ptr)
release_legacy = bind("podish_zink_shutdown", None)
current = bind("podish_zink_get_egl_display", ptr)
create = bind("podish_zink_create_context", ptr, ctypes.c_bool, ctypes.c_int,
              ctypes.c_int, ctypes.c_bool)
destroy = bind("podish_zink_destroy_context", None, ptr)
make_current = bind("podish_zink_make_current", ctypes.c_int, ptr)
get_proc = bind("podish_zink_get_proc_address", ptr, ctypes.c_char_p)

display = direct(resolver)
assert display and current() == display
assert not direct(resolver)
assert legacy(resolver) == -1
release_legacy()
assert current() == display
release_direct()
assert not current()

assert legacy(resolver) == 0
display = current()
assert display
assert not direct(resolver)
release_direct()
assert current() == display
context = create(False, 2, 1, True)
assert context and make_current(context) == 0
get_string = ctypes.CFUNCTYPE(ctypes.c_char_p, ctypes.c_uint)(get_proc(b"glGetString"))
version = get_string(0x1F02)
assert version and not version.startswith(b"OpenGL ES"), version
print("Legacy desktop GL:", version.decode())
assert make_current(None) == 0
destroy(context)
release_legacy()
assert not current()

assert direct(resolver)
release_direct()
assert not current()
print("PASS: exclusive direct EGL / legacy VirGL display lease and reacquisition")
