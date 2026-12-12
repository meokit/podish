#define _GNU_SOURCE
#include "wayland.h"
#include "drm_gpu.h"
#include "transport.h"
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdlib.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <unistd.h>
#include <wayland-egl-backend.h>

struct wl_proxy;
struct wl_event_queue;
struct wl_display;

/* libwayland uses these request and event descriptors to marshal linux-dmabuf v3. */
struct wl_interface;
struct wl_message {
    const char* name;
    const char* signature;
    const struct wl_interface** types;
};
struct wl_interface {
    const char* name;
    int version, method_count;
    const struct wl_message* methods;
    int event_count;
    const struct wl_message* events;
};

static const struct wl_interface dmabuf_params;
static const struct wl_interface* params_type[] = {&dmabuf_params};
static const struct wl_interface* buffer_type[1];
static const struct wl_message params_requests[] = {
    {"destroy", "", NULL},
    {"add", "huuuuu", NULL},
    {"create", "iiuu", NULL},
};
static const struct wl_message params_events[] = {
    {"created", "n", buffer_type},
    {"failed", "", NULL},
};
static const struct wl_interface dmabuf_params = {
    "zwp_linux_buffer_params_v1", 3, 3, params_requests, 2, params_events};
static const struct wl_message dmabuf_requests[] = {
    {"destroy", "", NULL},
    {"create_params", "n", params_type},
};
static const struct wl_message dmabuf_events[] = {
    {"format", "u", NULL},
    {"modifier", "3uuu", NULL},
};
static const struct wl_interface dmabuf_interface = {"zwp_linux_dmabuf_v1", 3, 2, dmabuf_requests, 2, dmabuf_events};
static const uint32_t xrgb8888 = 0x34325258u;

/* Shared Stage 7b allocator and the explicit-sync protocol. Only the
 * native-window callbacks and Wayland client stay in guest code. */
#define PG_GPU_VERSION 0x8004b800u
#define PG_GPU_ALIGN 0x8004b802u
#define PG_GPU_ALLOC 0xc010b801u
struct linear_alloc {
    uint64_t size;
    uint32_t flags;
    int32_t fd;
};
_Static_assert(sizeof(struct linear_alloc) == 16, "shared GPU ABI");
static const struct wl_message surface_sync_requests[] = {
    {"destroy", "", NULL},
    {"set_acquire_fence", "h", NULL},
    {"get_release", "n", NULL},
};
static const struct wl_interface surface_sync_interface = {
    "zwp_linux_surface_synchronization_v1", 1, 3, surface_sync_requests, 0, NULL};
static const struct wl_interface* get_sync_types[] = {&surface_sync_interface, NULL};
static const struct wl_message explicit_sync_requests[] = {
    {"destroy", "", NULL},
    {"get_synchronization", "no", get_sync_types},
};
static const struct wl_interface explicit_sync_interface = {
    "zwp_linux_explicit_synchronization_v1", 1, 2, explicit_sync_requests, 0, NULL};

/* Resolve Wayland only when creating a Wayland surface. fbdev has no Wayland dependency. */
static struct {
    struct wl_proxy* (*marshal)(struct wl_proxy*, uint32_t, const struct wl_interface*, uint32_t version,
                                uint32_t flags, ...);
    uint32_t (*version)(struct wl_proxy*);
    int (*listen)(struct wl_proxy*, void (**)(void), void*);
    struct wl_proxy* (*wrap)(void*);
    void (*set_queue)(struct wl_proxy*, struct wl_event_queue*);
    void (*destroy)(struct wl_proxy*);
    void (*destroy_wrapper)(void*);
    struct wl_event_queue* (*create_queue)(struct wl_display*);
    void (*destroy_queue)(struct wl_event_queue*);
    int (*roundtrip)(struct wl_display*, struct wl_event_queue*);
    int (*dispatch)(struct wl_display*, struct wl_event_queue*);
    int (*flush)(struct wl_display*);
    const struct wl_interface *registry, *shm, *pool, *buffer, *surface;
    int ready;
} wl;

static pthread_once_t load_once = PTHREAD_ONCE_INIT;

static void load_wayland(void) {
    void* lib = dlopen("libwayland-client.so.0", RTLD_NOW | RTLD_LOCAL);
    if (!lib)
        return;
#define LOAD(member, symbol)                                                                                           \
    do {                                                                                                               \
        wl.member = dlsym(lib, symbol);                                                                                \
        if (!wl.member)                                                                                                \
            goto fail;                                                                                                 \
    } while (0)
    LOAD(marshal, "wl_proxy_marshal_flags");
    LOAD(version, "wl_proxy_get_version");
    LOAD(listen, "wl_proxy_add_listener");
    LOAD(wrap, "wl_proxy_create_wrapper");
    LOAD(set_queue, "wl_proxy_set_queue");
    LOAD(destroy, "wl_proxy_destroy");
    LOAD(destroy_wrapper, "wl_proxy_wrapper_destroy");
    LOAD(create_queue, "wl_display_create_queue");
    LOAD(destroy_queue, "wl_event_queue_destroy");
    LOAD(roundtrip, "wl_display_roundtrip_queue");
    LOAD(dispatch, "wl_display_dispatch_queue");
    LOAD(flush, "wl_display_flush");
    LOAD(registry, "wl_registry_interface");
    LOAD(shm, "wl_shm_interface");
    LOAD(pool, "wl_shm_pool_interface");
    LOAD(buffer, "wl_buffer_interface");
    LOAD(surface, "wl_surface_interface");
#undef LOAD
    buffer_type[0] = wl.buffer;
    get_sync_types[1] = wl.surface;
    wl.ready = 1;
    return;
fail:
    dlclose(lib);
}

struct slot {
    struct wl_proxy* buffer;
    void* pixels;
    size_t bytes;
    int busy;
    int prime_fd;
    uint32_t pitch;
};

enum { SHM_SLOTS = 2, GPU_SLOTS = 3 };

struct pg_wayland {
    struct wl_egl_window* window;
    struct wl_display* display;
    struct wl_event_queue* queue;
    struct wl_proxy* surface;
    struct wl_proxy* shm;
    struct wl_proxy* dmabuf;
    struct wl_proxy* explicit_sync;
    struct wl_proxy* surface_sync;
    int linear;
    uint32_t alignment;
    int render_fd;
    int has_xrgb_dmabuf;
    struct slot slots[GPU_SLOTS];
    int width, height;
};

static void dmabuf_format(void* data, struct wl_proxy* dmabuf, uint32_t format) {
    (void)data;
    (void)dmabuf;
    (void)format;
}

static void dmabuf_modifier(void* data, struct wl_proxy* dmabuf, uint32_t format, uint32_t high, uint32_t low) {
    (void)dmabuf;
    struct pg_wayland* window = data;
    if (format == xrgb8888 && ((uint64_t)high << 32 | low) == (window->linear ? 0 : DRM_FORMAT_MOD_INVALID))
        window->has_xrgb_dmabuf = 1;
}

static const struct {
    void (*format)(void*, struct wl_proxy*, uint32_t);
    void (*modifier)(void*, struct wl_proxy*, uint32_t, uint32_t, uint32_t);
} dmabuf_listener = {dmabuf_format, dmabuf_modifier};

static void global(void* data, struct wl_proxy* registry, uint32_t name, const char* interface, uint32_t version) {
    struct pg_wayland* window = data;
    if (!window->shm && strcmp(interface, "wl_shm") == 0)
        window->shm = wl.marshal(registry, 0, wl.shm, 1, 0, name, "wl_shm", 1u, NULL);
    if (window->linear && !window->explicit_sync && version >= 1 &&
        strcmp(interface, explicit_sync_interface.name) == 0)
        window->explicit_sync =
            wl.marshal(registry, 0, &explicit_sync_interface, 1, 0, name, explicit_sync_interface.name, 1u, NULL);
    if (window->render_fd >= 0 && !window->dmabuf && version >= 3 && strcmp(interface, dmabuf_interface.name) == 0) {
        window->dmabuf = wl.marshal(registry, 0, &dmabuf_interface, 3, 0, name, dmabuf_interface.name, 3u, NULL);
        if (window->dmabuf)
            wl.listen(window->dmabuf, (void (**)(void))&dmabuf_listener, window);
    }
}
static void global_remove(void* data, struct wl_proxy* registry, uint32_t name) {
    (void)data;
    (void)registry;
    (void)name;
}

static const struct {
    void (*global)(void*, struct wl_proxy*, uint32_t, const char*, uint32_t);
    void (*remove)(void*, struct wl_proxy*, uint32_t);
} registry_listener = {global, global_remove};

static void released(void* data, struct wl_proxy* buffer) {
    (void)buffer;
    ((struct slot*)data)->busy = 0;
}

static const struct {
    void (*release)(void*, struct wl_proxy*);
} buffer_listener = {released};

static void destroyed(void* data) {
    struct pg_wayland* window = data;
    window->window = NULL;
}

struct pg_wayland* pg_wayland_create(void* display, struct wl_egl_window* native, int linear) {
    if (!display || !native || native->version != WL_EGL_WINDOW_VERSION || !native->surface || native->driver_private)
        return NULL;

    pthread_once(&load_once, load_wayland);
    if (!wl.ready)
        return NULL;
    struct pg_wayland* window = calloc(1, sizeof(*window));
    if (!window)
        return NULL;
    window->display = display;
    window->linear = linear;
    window->render_fd = open(linear ? "/dev/podish-gpu" : "/dev/dri/renderD128", O_RDWR | O_CLOEXEC);
    uint32_t caps = 0;
    if (linear) {
        if (window->render_fd < 0 || ioctl(window->render_fd, PG_GPU_VERSION, &caps) < 0 || caps != 1 ||
            ioctl(window->render_fd, PG_GPU_ALIGN, &window->alignment) < 0 || !window->alignment ||
            (window->alignment & (window->alignment - 1)))
            goto fail;
    } else if (window->render_fd >= 0 && (ioctl(window->render_fd, DRM_QUERY_GPU, &caps) < 0 || !(caps & 2))) {
        close(window->render_fd);
        window->render_fd = -1;
    }
    window->queue = wl.create_queue(display);
    if (!window->queue)
        goto fail;

    struct wl_proxy* wrapper = wl.wrap(display);
    if (!wrapper)
        goto fail;
    wl.set_queue(wrapper, window->queue);
    struct wl_proxy* registry = wl.marshal(wrapper, 1, wl.registry, wl.version(wrapper), 0, NULL);
    wl.destroy_wrapper(wrapper);
    if (!registry)
        goto fail;
    wl.listen(registry, (void (**)(void))&registry_listener, window);
    int status = wl.roundtrip(display, window->queue);
    wl.destroy(registry);
    if (status < 0 || (!linear && !window->shm))
        goto fail;
    if (window->dmabuf && wl.roundtrip(display, window->queue) < 0)
        goto fail;

    window->surface = wl.wrap(native->surface);
    if (!window->surface)
        goto fail;
    wl.set_queue(window->surface, window->queue);
    if (linear) {
        if (!window->explicit_sync || !window->dmabuf || !window->has_xrgb_dmabuf)
            goto fail;
        window->surface_sync =
            wl.marshal(window->explicit_sync, 1, &surface_sync_interface, 1, 0, NULL, window->surface);
        if (!window->surface_sync)
            goto fail;
    }
    window->window = native;
    native->driver_private = window;
    native->destroy_window_callback = destroyed;
    return window;
fail:
    pg_wayland_destroy(window);
    return NULL;
}

static void clear_slot(struct slot* slot) {
    if (slot->buffer)
        wl.marshal(slot->buffer, 0, NULL, wl.version(slot->buffer), 1);
    if (slot->pixels)
        munmap(slot->pixels, slot->bytes);
    if (slot->pitch)
        close(slot->prime_fd);
    *slot = (struct slot){0};
}

void pg_wayland_destroy(struct pg_wayland* window) {
    if (!window)
        return;
    if (window->window) {
        window->window->driver_private = NULL;
        window->window->destroy_window_callback = NULL;
    }
    for (int i = 0; i < GPU_SLOTS; ++i)
        clear_slot(&window->slots[i]);
    if (window->surface_sync)
        wl.marshal(window->surface_sync, 0, NULL, 1, 1);
    if (window->explicit_sync)
        wl.marshal(window->explicit_sync, 0, NULL, 1, 1);
    if (window->shm)
        wl.destroy(window->shm);
    if (window->dmabuf)
        wl.marshal(window->dmabuf, 0, NULL, wl.version(window->dmabuf), 1);
    if (window->render_fd >= 0)
        close(window->render_fd);
    if (window->surface)
        wl.destroy_wrapper(window->surface);
    if (window->queue)
        wl.destroy_queue(window->queue);
    free(window);
}

int pg_wayland_size(struct pg_wayland* window, int* width, int* height) {
    if (!window->window)
        return -1;
    *width = window->window->width;
    *height = window->window->height;
    return 0;
}

static int alloc_shm_slot(struct pg_wayland* window, struct slot* slot, int width, int height) {
    const size_t bytes = (size_t)width * height * 4;
    int fd = (int)syscall(SYS_memfd_create, "podish-egl", 1u /* MFD_CLOEXEC */);
    if (fd < 0)
        return -1;
    if (ftruncate(fd, (off_t)bytes) < 0) {
        close(fd);
        return -1;
    }
    void* pixels = mmap(NULL, bytes, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    if (pixels == MAP_FAILED) {
        close(fd);
        return -1;
    }
    struct wl_proxy* pool = wl.marshal(window->shm, 0, wl.pool, 1, 0, NULL, fd, (int)bytes);
    close(fd);
    if (!pool) {
        munmap(pixels, bytes);
        return -1;
    }
    struct wl_proxy* buffer =
        wl.marshal(pool, 0, wl.buffer, 1, 0, NULL, 0, width, height, width * 4, 1u /* XRGB8888 */);
    wl.marshal(pool, 1, NULL, wl.version(pool), 1);
    if (!buffer) {
        munmap(pixels, bytes);
        return -1;
    }
    *slot = (struct slot){.buffer = buffer, .pixels = pixels, .bytes = bytes};
    wl.listen(buffer, (void (**)(void))&buffer_listener, slot);
    return 0;
}

static void buffer_created(void* data, struct wl_proxy* params, struct wl_proxy* buffer) {
    (void)params;
    *(struct wl_proxy**)data = buffer;
}

static void buffer_failed(void* data, struct wl_proxy* params) {
    (void)data;
    (void)params;
}

static const struct {
    void (*created)(void*, struct wl_proxy*, struct wl_proxy*);
    void (*failed)(void*, struct wl_proxy*);
} params_listener = {buffer_created, buffer_failed};

static int alloc_gpu_slot(struct pg_wayland* window, struct slot* slot, int width, int height) {
    int fd;
    uint32_t pitch;
    uint64_t modifier;
    if (window->linear) {
        pitch = (uint32_t)width * 4;
        uint64_t bytes = (uint64_t)pitch * (uint32_t)height;
        uint64_t alignment = window->alignment;
        struct linear_alloc alloc = {.size = (bytes + alignment - 1) & ~(alignment - 1), .fd = -1};
        if (!bytes || alloc.size > 32u * 1024u * 1024u || ioctl(window->render_fd, PG_GPU_ALLOC, &alloc) < 0)
            return -1;
        fd = alloc.fd;
        modifier = 0;
    } else {
        uint32_t bo[5] = {(uint32_t)width, (uint32_t)height, xrgb8888};
        if (ioctl(window->render_fd, DRM_CREATE_GPU_BO, bo) < 0)
            return -1;
        struct drm_prime_handle prime = {.handle = bo[3], .flags = O_CLOEXEC | O_RDWR, .fd = -1};
        int exported = ioctl(window->render_fd, DRM_PRIME_HANDLE_TO_FD, &prime);
        uint32_t close_args[2] = {bo[3], 0};
        ioctl(window->render_fd, DRM_GEM_CLOSE, close_args);
        if (exported < 0)
            return -1;
        fd = prime.fd;
        pitch = bo[4];
        modifier = DRM_FORMAT_MOD_INVALID;
    }

    struct wl_proxy* buffer = NULL;
    uint32_t version = wl.version(window->dmabuf);
    struct wl_proxy* params = wl.marshal(window->dmabuf, 1, &dmabuf_params, version, 0, NULL);
    if (params) {
        wl.listen(params, (void (**)(void))&params_listener, &buffer);
        wl.marshal(params, 1, NULL, version, 0, fd, 0u, 0u, pitch, (uint32_t)(modifier >> 32), (uint32_t)modifier);
        wl.marshal(params, 2, NULL, version, 0, width, height, xrgb8888, 0u);
        int status = wl.roundtrip(window->display, window->queue);
        wl.marshal(params, 0, NULL, version, 1);
        if (status < 0 && buffer) {
            wl.destroy(buffer);
            buffer = NULL;
        }
    }
    if (!buffer) {
        close(fd);
        return -1;
    }
    *slot = (struct slot){.buffer = buffer, .prime_fd = fd, .pitch = pitch};
    wl.listen(buffer, (void (**)(void))&buffer_listener, slot);
    return 0;
}

static void disable_dmabuf(struct pg_wayland* window) {
    window->has_xrgb_dmabuf = 0;
    for (int i = 0; i < GPU_SLOTS; i++)
        clear_slot(&window->slots[i]);
}

int pg_wayland_present(struct pg_wayland* window, uint32_t surface, int width, int height) {
    if (!window->window)
        return -0x300B;
    if (window->width != width || window->height != height) {
        for (int i = 0; i < GPU_SLOTS; ++i)
            clear_slot(&window->slots[i]);
        window->width = width;
        window->height = height;
    }
    struct slot* slot = NULL;
    const int slots = window->has_xrgb_dmabuf ? GPU_SLOTS : SHM_SLOTS;
    for (;;) {
        for (int i = 0; i < slots; ++i) {
            if (!window->slots[i].busy) {
                slot = &window->slots[i];
                break;
            }
        }
        if (slot)
            break;
        if (wl.dispatch(window->display, window->queue) < 0)
            return -0x300B;
    }
    int acquire = -1;
    if (window->linear) {
        /* Never switch explicit GPU backing to wl_shm or PG_FRAME. */
        if ((!slot->buffer && alloc_gpu_slot(window, slot, width, height) < 0))
            return -0x3003;
        acquire = pg_gl(PG_PRESENT_WAYLAND_GPU, surface, (uint32_t)slot->prime_fd, slot->pitch);
        if (acquire < 0)
            return acquire;
    } else {
        int gpu_result = 0;
        if (!slot->buffer && window->has_xrgb_dmabuf)
            gpu_result = alloc_gpu_slot(window, slot, width, height);
        if (gpu_result >= 0 && slot->pitch)
            gpu_result = pg_gl(PG_PRESENT_WAYLAND_GPU, surface, (uint32_t)slot->prime_fd, slot->pitch);
        // Context loss is terminal for this rendering session; do not hide it
        // behind the ordinary dmabuf-to-shm compatibility fallback.
        if (gpu_result == -0x300E)
            return gpu_result;
        if (gpu_result < 0) {
            disable_dmabuf(window);
            slot = &window->slots[0];
        }
        if (!slot->buffer && alloc_shm_slot(window, slot, width, height) < 0)
            return -0x3003;
        if (!slot->pitch) {
            int result = pg_gl(PG_FRAME, surface, pg_ptr(slot->pixels), (uint32_t)slot->bytes);
            if (result < 0)
                return result;
        }
    }

    uint32_t version = wl.version(window->surface);
    int dx = window->window->dx;
    int dy = window->window->dy;
    if (version >= 5 && (dx || dy))
        wl.marshal(window->surface, 10, NULL, version, 0, dx, dy); /* wl_surface.offset */
    wl.marshal(window->surface, 1, NULL, version, 0, slot->buffer, version >= 5 ? 0 : dx, version >= 5 ? 0 : dy);
    if (version >= 4)
        wl.marshal(window->surface, 9, NULL, version, 0, 0, 0, width, height); /* damage_buffer */
    else
        wl.marshal(window->surface, 2, NULL, version, 0, 0, 0, INT32_MAX, INT32_MAX);
    if (acquire >= 0) {
        wl.marshal(window->surface_sync, 1, NULL, 1, 0, acquire);
        close(acquire);
    }
    wl.marshal(window->surface, 6, NULL, version, 0); /* commit */
    slot->busy = 1;
    window->window->dx = 0;
    window->window->dy = 0;
    window->window->attached_width = width;
    window->window->attached_height = height;
    if (wl.flush(window->display) < 0 && errno != EAGAIN)
        return -0x300B;
    return 0;
}
