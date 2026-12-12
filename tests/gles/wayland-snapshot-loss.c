// Exercise the real Wayland presentation path with an already allocated dmabuf.
#include <assert.h>
#if defined(__APPLE__)
#define SYS_memfd_create 0 /* This probe never allocates a shared-memory slot. */
#endif
#include "../../graphics/guest/wayland.c"

static int calls;
int pg_call(uint32_t operation, const pg_arg args[PG_WORDS]) {
    (void)args;
    assert(operation == PG_PRESENT_WAYLAND_GPU);
    calls++;
    return -0x300E; // EGL_CONTEXT_LOST on the graphics wire
}

int main(void) {
    struct wl_egl_window native = {0};
    struct pg_wayland window = {.window = &native, .width = 16, .height = 16, .has_xrgb_dmabuf = 1};
    window.slots[0].buffer = (struct wl_proxy*)1;
    window.slots[0].pitch = 64;
    assert(pg_wayland_present(&window, 1, 16, 16) == -0x300E);
    assert(calls == 1);
    assert(window.has_xrgb_dmabuf && window.slots[0].buffer == (struct wl_proxy*)1);
    window.linear = 1;
    assert(pg_wayland_present(&window, 1, 16, 16) == -0x300E);
    assert(calls == 2);
    return 0;
}
