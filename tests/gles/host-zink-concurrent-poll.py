"""Regression test for concurrent Zink timeline polling, linear copies, and context teardown."""
import ctypes as C
import mmap
import queue
import sys
import tempfile
import threading

zink, vk = C.CDLL(sys.argv[1]), C.CDLL(sys.argv[2])
ptr, i, u, u64 = C.c_void_p, C.c_int, C.c_uint, C.c_uint64


def bind(name, result, *args):
    fn = getattr(zink, name)
    fn.argtypes, fn.restype = args, result
    return fn


resolver = C.cast(vk.vk_icdGetInstanceProcAddr, ptr)
display = bind("podish_zink_initialize_direct", ptr, ptr)(resolver)
assert display
shutdown = bind("podish_zink_shutdown_direct", None)
assert bind("eglBindAPI", u, u)(0x30A0)
attrs = (i * 17)(0x3033, 1, 0x3040, 4, 0x3024, 8, 0x3023, 8, 0x3022, 8, 0x3021, 8,
                 0x3025, 24, 0x3026, 8, 0x3038)
config, count = ptr(), i()
assert bind("eglChooseConfig", u, ptr, ptr, ptr, i, ptr)(
    display, attrs, C.byref(config), 1, C.byref(count)) and count.value

create_ctx = bind("eglCreateContext", ptr, ptr, ptr, ptr, ptr)
create_surf = bind("eglCreatePbufferSurface", ptr, ptr, ptr, ptr)
make_current = bind("eglMakeCurrent", u, ptr, ptr, ptr, ptr)
destroy_ctx = bind("eglDestroyContext", u, ptr, ptr)
destroy_surf = bind("eglDestroySurface", u, ptr, ptr)
get_proc = bind("eglGetProcAddress", ptr, C.c_char_p)
submit_fence = bind("podish_zink_submit_fence", ptr)
poll_fence = bind("podish_zink_poll_fence", i, ptr)
import_draw = bind("podish_zink_import_draw_linear", ptr, ptr, u64)
submit_draw = bind("podish_zink_submit_draw_linear", i, ptr, u, u, u, ptr)
poll_linear = bind("podish_zink_poll_linear", i, ptr)
destroy_draw = bind("podish_zink_destroy_draw_linear", i, ptr)

ctx_attrs = (i * 3)(0x3098, 2, 0x3038)
surf_attrs = (i * 5)(0x3057, 64, 0x3056, 64, 0x3038)
ctx = create_ctx(display, config, None, ctx_attrs)
surf = create_surf(display, config, surf_attrs)
assert ctx and surf and make_current(display, surf, surf, ctx)

clear_color = C.CFUNCTYPE(None, C.c_float, C.c_float, C.c_float, C.c_float)(get_proc(b"glClearColor"))
clear = C.CFUNCTYPE(None, u)(get_proc(b"glClear"))
finish = C.CFUNCTYPE(None)(get_proc(b"glFinish"))

# First fence before any draw must retire cleanly (batch_id == 0).
empty_fence = submit_fence()
assert empty_fence and poll_fence(empty_fence) == 0

work: queue.Queue[tuple[str, int] | None] = queue.Queue()
errors: list[str] = []
retired = 0
retired_lock = threading.Lock()


def worker():
    global retired
    active: list[tuple[str, int]] = []
    stopping = False
    while True:
        while not active and not stopping:
            item = work.get()
            if item is None:
                stopping = True
            else:
                active.append(item)
        while True:
            try:
                item = work.get_nowait()
                if item is None:
                    stopping = True
                else:
                    active.append(item)
            except queue.Empty:
                break
        if not active and stopping:
            return
        remaining = []
        for kind, token in active:
            res = poll_linear(token) if kind == "linear" else poll_fence(token)
            if res == 1:
                remaining.append((kind, token))
            elif res == 0:
                with retired_lock:
                    retired += 1
            else:
                errors.append(f"{kind} poll failed: {res}")
                with retired_lock:
                    retired += 1
        active = remaining


thread = threading.Thread(target=worker, daemon=True)
thread.start()

length = (64 * 64 * 4 + mmap.PAGESIZE - 1) & ~(mmap.PAGESIZE - 1)
submitted = 0
with tempfile.TemporaryFile() as backing:
    backing.truncate(length)
    with mmap.mmap(backing.fileno(), length, access=mmap.ACCESS_WRITE) as data:
        addr = C.addressof(C.c_char.from_buffer(data))
        imported = import_draw(addr, length)
        assert imported
        try:
            for step in range(120):
                r = (step % 251) / 255.0
                clear_color(r, 0.25, 0.75, 1.0)
                clear(0x4000)
                # Multiple fences against the same batch + recycled batch states.
                for _ in range(12):
                    f = submit_fence()
                    assert f
                    work.put(("fence", f))
                    submitted += 1

                # Async linear copy retired on the background thread, verified after retirement.
                fmt = u(0x34324241)
                assert submit_draw(imported, 64, 64, 64 * 4, C.byref(fmt)) == 0
                work.put(("linear", imported))
                submitted += 1
                while True:
                    with retired_lock:
                        if retired >= submitted:
                            break
                assert data[0] == int(round(r * 255)) or abs(data[0] - int(round(r * 255))) <= 1

                # Create and immediately destroy a second context while its fences are polled concurrently.
                if step % 4 == 0:
                    ctx2 = create_ctx(display, config, None, ctx_attrs)
                    surf2 = create_surf(display, config, surf_attrs)
                    assert ctx2 and surf2 and make_current(display, surf2, surf2, ctx2)
                    clear_color(0.5, 0.5, 0.5, 1.0)
                    clear(0x4000)
                    for _ in range(12):
                        f2 = submit_fence()
                        assert f2
                        work.put(("fence", f2))
                        submitted += 1
                    assert make_current(display, surf, surf, ctx)
                    assert destroy_surf(display, surf2)
                    assert destroy_ctx(display, ctx2)

            work.put(None)
            thread.join(timeout=30)
            assert not thread.is_alive(), "poll worker timed out"
            assert not errors, errors
            assert retired == submitted, (retired, submitted)
        finally:
            finish()
            assert destroy_draw(imported) == 0

assert make_current(display, None, None, None)
assert destroy_surf(display, surf)
assert destroy_ctx(display, ctx)
shutdown()
print(f"PASS: concurrent Zink timeline polling ({retired} retired fences/linear copies, 0 races)")
