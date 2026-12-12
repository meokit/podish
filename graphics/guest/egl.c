#define _GNU_SOURCE
#if defined(PODISH_ANDROID_WINDOW)
#include "android-window.h"
#endif
#include "gbm_egl.h"
#include "transport.h"
#include "wayland.h"
#define EGLAPI PODISH_EXPORT
#include <EGL/egl.h>
#include <dlfcn.h>
#include <limits.h>
#include <pthread.h>
#include <stdlib.h>
#if defined(PODISH_ANDROID_WINDOW)
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <time.h>
#include <unistd.h>
#endif

#define PG_PLATFORM_GBM 0x31D7
#define PG_GBM_ARGB8888 0x34325241
#define PG_GBM_XRGB8888 0x34325258
#define PG_PLATFORM_WAYLAND 0x31D8
#define PG_PLATFORM_DEVICE 0x313F
#define PG_DEVICE_ATTRIBUTE 0x322C
#define PG_DRM_RENDER_NODE_FILE 0x3377
#define PG_BAD_DEVICE 0x322B
#define PG_DEVICE ((void*)(uintptr_t)1)
#define PG_PLATFORM_SURFACELESS 0x31DD
#define PG_PLATFORM_ANDROID 0x3141
#define PG_NATIVE_BUFFER_ANDROID 0x3140
#define PG_ANDROID_RGBA_8888 1
#define PG_ANDROID_RGBX_8888 2
#define PG_ANDROID_RECORDABLE 0x3142
#define PG_ANDROID_FRAMEBUFFER_TARGET 0x3147
#define PG_SYNC_NATIVE_FENCE 0x3144
#define PG_SYNC_NATIVE_FENCE_FD 0x3145
#define PG_SYNC_NATIVE_FENCE_SIGNALED 0x3146
#define PG_CONFIG ((EGLConfig)(uintptr_t)1)
#define PG_OPAQUE_CONFIG ((EGLConfig)(uintptr_t)2)
#define PG_MAX_SIZE 4096
#define PG_LINUX_DMA_BUF 0x3270
#define PG_DMA_FOURCC 0x3271
#define PG_DMA_FD 0x3272
#define PG_DMA_OFFSET 0x3273
#define PG_DMA_PITCH 0x3274
#define PG_IMAGE_PRESERVED 0x30D2
#define EGL_CONTEXT_MINOR_VERSION_KHR 0x30FB
#define EGL_CONTEXT_FLAGS_KHR 0x30FC
#define EGL_CONTEXT_OPENGL_DEBUG_BIT_KHR 0x0001
#define EGL_OPENGL_ES3_BIT_KHR 0x0040

enum surface_kind { PBUFFER, FBDEV, WAYLAND, FBDEV_PBUFFER, GBM, ANDROID_WINDOW };
struct context {
    uint32_t id;
    EGLint version;
    int opaque;
    struct context* next;
};
struct surface {
    uint32_t id;
    enum surface_kind kind;
    int width, height;
    int references, deleted;
    int opaque;
    struct pg_wayland* window;
    void* gbm_window;
#if defined(PODISH_ANDROID_WINDOW)
    struct pg_android_window* android_window;
    // The native window's acquired slot is mutable. A native swap reserves
    // it independently of the display-wide object-list mutex.
    int android_swapping;
#endif
    struct surface* next;
};
struct image {
    uint32_t id;
    struct image* next;
};
#if defined(PODISH_ANDROID_WINDOW)
struct fence_sync {
    uintptr_t id;
    int fd;
    EGLenum type;
    EGLint condition;
    struct fence_sync* next;
};
#endif
struct display {
    EGLenum platform;
    void* native;
    int managed_gbm;
    int initialized;
    EGLint renderable, surface_types, conformant, presentation, native_visual;
    EGLint opaque_surfaces;
    struct context* contexts;
    struct surface* surfaces;
    struct image* images;
#if defined(PODISH_ANDROID_WINDOW)
    struct fence_sync* fences;
    uint64_t initialization_epoch;
#endif
    struct display* next;
};

// Browser retains the original managed Android profile; native producer
// windows do not imply native-buffer image import or no-config contexts.
static int android_window_supported(const struct display* d) {
    return d->platform == PG_PLATFORM_ANDROID && (d->surface_types & EGL_WINDOW_BIT) &&
           ((d->presentation & ~PG_PRESENT_ANDROID_FENCE) == 0 || (d->presentation & PG_PRESENT_ANDROID_LINEAR));
}

static int android_managed_supported(const struct display* d) {
    return android_window_supported(d) && (d->presentation & ~PG_PRESENT_ANDROID_FENCE) == 0;
}

static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
static struct display* displays;
#if defined(PODISH_ANDROID_WINDOW)
static uintptr_t next_fence_id = 1;
#endif
static _Thread_local EGLint error = EGL_SUCCESS;
static _Thread_local struct display* current;
static _Thread_local uint32_t current_context;
static _Thread_local struct surface *current_read, *current_draw;
static pthread_key_t thread_binding_key;
static pthread_once_t thread_binding_once = PTHREAD_ONCE_INIT;
static int thread_binding_ready;

static struct {
    int (*is_device)(void*);
    int (*begin)(void*, void*, struct pg_gbm_geometry*);
    void (*buffers)(void*, const uint32_t*);
    void (*end)(void*);
    void (*publish)(void*, uint32_t);
    int ready;
} gbm;
static pthread_once_t gbm_once = PTHREAD_ONCE_INIT;

static void load_gbm(void) {
    void* lib = dlopen("libgbm.so.1", RTLD_NOW | RTLD_LOCAL);
    if (!lib)
        return;
    gbm.is_device = dlsym(lib, "podish_gbm_is_device");
    gbm.begin = dlsym(lib, "podish_gbm_begin");
    gbm.buffers = dlsym(lib, "podish_gbm_set_buffers");
    gbm.end = dlsym(lib, "podish_gbm_end");
    gbm.publish = dlsym(lib, "podish_gbm_publish");
    gbm.ready = gbm.is_device && gbm.begin && gbm.buffers && gbm.end && gbm.publish;
    if (!gbm.ready)
        dlclose(lib);
}

static int gbm_device(void* native) {
    pthread_once(&gbm_once, load_gbm);
    return gbm.ready ? gbm.is_device(native) : 0;
}

static void release_binding(void* bound) {
    (void)bound;
    eglReleaseThread();
}

static void register_binding_key(void) {
    thread_binding_ready = pthread_key_create(&thread_binding_key, release_binding) == 0;
}

static void unlock(pthread_mutex_t** guard) {
    pthread_mutex_unlock(*guard);
}
#define WITH_LOCK                                                                                                      \
    pthread_mutex_t* guard __attribute__((cleanup(unlock))) = &lock;                                                   \
    pthread_mutex_lock(guard)

static int fail(EGLint value) {
    error = value;
    return EGL_FALSE;
}

static int called(int result) {
    if (result >= 0)
        return EGL_TRUE;
    if (result <= -EGL_NOT_INITIALIZED && result >= -0x300E)
        return fail(-result);
    return fail(EGL_BAD_ACCESS);
}

static int narrow_attributes(const EGLAttrib* attrs, EGLint* output, size_t pairs) {
    if (!attrs) {
        output[0] = EGL_NONE;
        return EGL_TRUE;
    }
    for (size_t i = 0; i < pairs; ++i) {
        const EGLAttrib key = attrs[i * 2];
        if (key == EGL_NONE) {
            output[i * 2] = EGL_NONE;
            return EGL_TRUE;
        }
        const EGLAttrib value = attrs[i * 2 + 1];
        if (key < INT_MIN || key > INT_MAX || value < INT_MIN || value > INT_MAX)
            return fail(EGL_BAD_ATTRIBUTE);
        output[i * 2] = (EGLint)key;
        output[i * 2 + 1] = (EGLint)value;
    }
    return fail(EGL_BAD_ATTRIBUTE);
}

static struct display* lookup(EGLDisplay handle, int needs_init) {
    for (struct display* d = displays; d; d = d->next) {
        if (d != handle)
            continue;
        if (needs_init && !d->initialized) {
            fail(EGL_NOT_INITIALIZED);
            return NULL;
        }
        return d;
    }
    fail(EGL_BAD_DISPLAY);
    return NULL;
}

static struct surface* lookup_surface(struct display* d, EGLSurface handle) {
    uint32_t id = pg_ptr(handle);
    for (struct surface* s = d->surfaces; s; s = s->next)
        if (s->id == id && !s->deleted)
            return s;
    fail(EGL_BAD_SURFACE);
    return NULL;
}

static struct context** lookup_context(struct display* d, EGLContext handle) {
    uint32_t id = pg_ptr(handle);
    for (struct context** c = &d->contexts; *c; c = &(*c)->next)
        if ((*c)->id == id)
            return c;
    fail(EGL_BAD_CONTEXT);
    return NULL;
}

static void collect_surface(struct display* d, struct surface* s) {
    if (!s || !s->deleted || s->references)
        return;
    struct surface** link = &d->surfaces;
    while (*link != s)
        link = &(*link)->next;
    *link = s->next;
    pg_wayland_destroy(s->window);
    if (s->gbm_window)
        gbm.end(s->gbm_window);
#if defined(PODISH_ANDROID_WINDOW)
    pg_android_window_close(s->android_window);
#endif
    free(s);
}

static void replace_current(struct display* d, uint32_t ctx, struct surface* draw, struct surface* read) {
    if (draw)
        draw->references++;
    if (read)
        read->references++;
    if (current_draw)
        current_draw->references--;
    if (current_read)
        current_read->references--;
    if (current_read != current_draw)
        collect_surface(current, current_read);
    collect_surface(current, current_draw);
    current = ctx ? d : NULL;
    current_context = ctx;
    current_draw = draw;
    current_read = read;
    if (ctx)
        pthread_once(&thread_binding_once, register_binding_key);
    if (thread_binding_ready)
        pthread_setspecific(thread_binding_key, current);
}

static EGLDisplay get_display(EGLenum platform, void* native) {
    WITH_LOCK;
    for (struct display* d = displays; d; d = d->next)
        if (d->platform == platform && d->native == native)
            return d;
    struct display* d = calloc(1, sizeof(*d));
    if (!d) {
        fail(EGL_BAD_ALLOC);
        return EGL_NO_DISPLAY;
    }
    d->platform = platform;
    d->native = native;
    d->managed_gbm = platform == PG_PLATFORM_GBM && (gbm_device(native) & 2);
    d->next = displays;
    displays = d;
    return d;
}

EGLDisplay eglGetDisplay(EGLNativeDisplayType native) {
#if defined(PODISH_ANDROID_WINDOW)
    if (native != EGL_DEFAULT_DISPLAY)
        return (fail(EGL_BAD_PARAMETER), EGL_NO_DISPLAY);
    return get_display(PG_PLATFORM_ANDROID, NULL);
#else
    if (native && getenv("PODISH_KMSDRM") && gbm_device(native))
        return get_display(PG_PLATFORM_GBM, native);
    return get_display(native ? PG_PLATFORM_WAYLAND : 0, native);
#endif
}

EGLDisplay eglGetPlatformDisplay(EGLenum platform, void* native, const EGLAttrib* attribs) {
    if (attribs && attribs[0] != EGL_NONE) {
        fail(EGL_BAD_ATTRIBUTE);
        return EGL_NO_DISPLAY;
    }
    switch (platform) {
#if defined(PODISH_ANDROID_WINDOW)
    case PG_PLATFORM_ANDROID:
        if (!native)
            return get_display(platform, NULL);
        break;
#endif
    case PG_PLATFORM_GBM:
        if (gbm_device(native))
            return get_display(platform, native);
        break;
    case PG_PLATFORM_WAYLAND:
        if (native)
            return get_display(platform, native);
        break;
    case PG_PLATFORM_SURFACELESS:
        if (!native)
            return get_display(platform, NULL);
        break;
    case PG_PLATFORM_DEVICE:
        if (native == PG_DEVICE)
            return get_display(PG_PLATFORM_SURFACELESS, NULL);
        break;
    }
    fail(EGL_BAD_PARAMETER);
    return EGL_NO_DISPLAY;
}

PODISH_EXPORT EGLDisplay eglGetPlatformDisplayEXT(EGLenum platform, void* native, const EGLint* attribs) {
    if (attribs && attribs[0] != EGL_NONE)
        return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_DISPLAY);
    return eglGetPlatformDisplay(platform, native, NULL);
}

PODISH_EXPORT EGLBoolean eglQueryDevicesEXT(EGLint max, void** devices, EGLint* count) {
    if (!count || (devices && max < 1))
        return fail(EGL_BAD_PARAMETER);
    if (devices)
        devices[0] = PG_DEVICE;
    *count = 1;
    return EGL_TRUE;
}

PODISH_EXPORT const char* eglQueryDeviceStringEXT(void* device, EGLint name) {
    if (device != PG_DEVICE)
        return (fail(PG_BAD_DEVICE), NULL);
    if (name == EGL_EXTENSIONS)
        return getenv("PODISH_KMSDRM") ? "EGL_EXT_device_drm_render_node" : "";
    if (name == PG_DRM_RENDER_NODE_FILE && getenv("PODISH_KMSDRM"))
        return "/dev/dri/renderD128";
    return (fail(EGL_BAD_PARAMETER), NULL);
}

PODISH_EXPORT EGLBoolean eglQueryDeviceAttribEXT(void* device, EGLint attribute, EGLAttrib* value) {
    (void)attribute;
    (void)value;
    return fail(device == PG_DEVICE ? EGL_BAD_ATTRIBUTE : PG_BAD_DEVICE);
}

PODISH_EXPORT EGLBoolean eglQueryDisplayAttribEXT(EGLDisplay display, EGLint attribute, EGLAttrib* value) {
    WITH_LOCK;
    if (!lookup(display, 1))
        return EGL_FALSE;
    if (attribute != PG_DEVICE_ATTRIBUTE)
        return fail(EGL_BAD_ATTRIBUTE);
    if (!value)
        return fail(EGL_BAD_PARAMETER);
    *value = (EGLAttrib)PG_DEVICE;
    return EGL_TRUE;
}

EGLint eglGetError(void) {
    EGLint previous = error;
    error = EGL_SUCCESS;
    return previous;
}

EGLBoolean eglInitialize(EGLDisplay display, EGLint* major, EGLint* minor) {
    WITH_LOCK;
    struct display* d = lookup(display, 0);
    if (!d)
        return EGL_FALSE;
    if (!d->initialized) {
        // The appended outputs are optional on the original ANGLE/WebGPU ABI.
        d->surface_types = EGL_PBUFFER_BIT | EGL_WINDOW_BIT;
        d->conformant = -1;
        d->presentation = 0;
        d->native_visual = PG_ANDROID_RGBA_8888;
        // Optional appended capability. Legacy hosts (including Browser)
        // never write it, so their original single-config ABI is unchanged.
        d->opaque_surfaces = 0;
        int init_result =
            pg_gl(PG_INIT, PG_ABI, pg_ptr(&d->renderable), pg_ptr(&d->surface_types), pg_ptr(&d->conformant),
                  pg_ptr(&d->presentation), pg_ptr(&d->native_visual), PG_ASYNC_FENCE_ABI, pg_ptr(&d->opaque_surfaces));
        if (init_result != PG_ABI)
            return fail(init_result == -EGL_CONTEXT_LOST ? EGL_CONTEXT_LOST : EGL_NOT_INITIALIZED);
        if (d->conformant < 0)
            d->conformant = d->renderable;
        d->initialized = 1;
#if defined(PODISH_ANDROID_WINDOW)
        ++d->initialization_epoch;
#endif
    }
    if (major)
        *major = 1;
    if (minor)
        *minor = 4;
    return EGL_TRUE;
}

EGLBoolean eglTerminate(EGLDisplay display) {
    WITH_LOCK;
    struct display* d = lookup(display, 0);
    if (!d)
        return EGL_FALSE;
#if defined(PODISH_ANDROID_WINDOW)
    while (d->fences) {
        struct fence_sync* fence = d->fences;
        d->fences = fence->next;
        if (fence->fd >= 0)
            close(fence->fd);
        free(fence);
    }
#endif
    while (d->images) {
        struct image* image = d->images;
        d->images = image->next;
        pg_gl(PG_DESTROY_IMAGE, image->id);
        free(image);
    }
    while (d->contexts) {
        struct context* c = d->contexts;
        d->contexts = c->next;
        pg_gl(PG_DESTROY_CONTEXT, c->id);
        free(c);
    }
    for (struct surface *s = d->surfaces, *next; s; s = next) {
        next = s->next;
        if (!s->deleted)
            pg_gl(PG_DESTROY_SURFACE, s->id);
        s->deleted = 1;
        collect_surface(d, s);
    }
    d->initialized = 0;
    return EGL_TRUE;
}

const char* eglQueryString(EGLDisplay display, EGLint name) {
#define PG_CLIENT_EXTENSIONS                                                                                           \
    "EGL_EXT_client_extensions EGL_EXT_platform_base EGL_EXT_platform_wayland "                                        \
    "EGL_KHR_platform_wayland EGL_MESA_platform_surfaceless EGL_EXT_device_base "                                      \
    "EGL_EXT_device_enumeration EGL_EXT_device_query EGL_EXT_platform_device"
    if (display == EGL_NO_DISPLAY && name == EGL_EXTENSIONS) {
#if defined(PODISH_ANDROID_WINDOW)
        return "EGL_EXT_client_extensions EGL_EXT_platform_base EGL_KHR_platform_android "
               "EGL_MESA_platform_surfaceless";
#else
        return getenv("PODISH_KMSDRM") ? PG_CLIENT_EXTENSIONS " EGL_KHR_platform_gbm EGL_MESA_platform_gbm"
                                       : PG_CLIENT_EXTENSIONS;
#endif
    }
#undef PG_CLIENT_EXTENSIONS
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return NULL;
    switch (name) {
    case EGL_VENDOR:
        return "Podish";
    case EGL_VERSION:
        return "1.4 Podish";
    case EGL_CLIENT_APIS:
        return "OpenGL_ES";
    case EGL_EXTENSIONS:
#if defined(PODISH_ANDROID_WINDOW)
        if (android_managed_supported(d)) {
            if (d->presentation & PG_PRESENT_ANDROID_FENCE)
                return "EGL_KHR_create_context EGL_KHR_surfaceless_context EGL_KHR_no_config_context "
                       "EGL_KHR_image_base EGL_ANDROID_image_native_buffer EGL_KHR_fence_sync "
                       "EGL_ANDROID_native_fence_sync";
            return "EGL_KHR_create_context EGL_KHR_surfaceless_context EGL_KHR_no_config_context "
                   "EGL_KHR_image_base EGL_ANDROID_image_native_buffer EGL_KHR_fence_sync";
        }
        if (d->platform == PG_PLATFORM_ANDROID && (d->presentation & PG_PRESENT_ANDROID_READER)) {
            if (d->presentation & PG_PRESENT_ANDROID_FENCE)
                return "EGL_KHR_create_context EGL_KHR_surfaceless_context EGL_KHR_image_base "
                       "EGL_ANDROID_image_native_buffer EGL_KHR_fence_sync EGL_ANDROID_native_fence_sync";
            return "EGL_KHR_create_context EGL_KHR_surfaceless_context EGL_KHR_image_base "
                   "EGL_ANDROID_image_native_buffer";
        }
#endif
        if (d->managed_gbm)
            return "EGL_KHR_create_context EGL_KHR_surfaceless_context EGL_KHR_no_config_context EGL_KHR_image_base "
                   "EGL_EXT_image_dma_buf_import EGL_EXT_image_dma_buf_import_modifiers";
        return "EGL_KHR_create_context EGL_KHR_surfaceless_context";
    default:
        fail(EGL_BAD_PARAMETER);
        return NULL;
    }
}

static int valid_config(const struct display* d, EGLConfig config) {
    return config == PG_CONFIG ||
           (config == PG_OPAQUE_CONFIG &&
            (d->opaque_surfaces == EGL_PBUFFER_BIT || d->opaque_surfaces == (EGL_PBUFFER_BIT | EGL_WINDOW_BIT)));
}

static int opaque_android_window_supported(const struct display* d) {
    return (d->opaque_surfaces & EGL_WINDOW_BIT) && android_window_supported(d) &&
           (d->presentation & PG_PRESENT_ANDROID_LINEAR);
}

static EGLint config_attribute(const struct display* display, EGLConfig config, EGLint attr) {
    const int opaque = config == PG_OPAQUE_CONFIG;
    switch (attr) {
    case EGL_CONFIG_ID:
        return opaque ? 2 : 1;
    case EGL_RED_SIZE:
    case EGL_GREEN_SIZE:
    case EGL_BLUE_SIZE:
    case EGL_STENCIL_SIZE:
        return 8;
    case EGL_ALPHA_SIZE:
        return opaque ? 0 : 8;
    case EGL_DEPTH_SIZE:
        return 24;
    case EGL_BUFFER_SIZE:
        return opaque ? 24 : 32;
    case EGL_SURFACE_TYPE:
        if (opaque)
            return EGL_PBUFFER_BIT | (opaque_android_window_supported(display) ? EGL_WINDOW_BIT : 0);
        return display->surface_types &
               (display->platform == PG_PLATFORM_SURFACELESS ||
                        ((display->presentation & PG_PRESENT_LINEAR) && display->platform != PG_PLATFORM_WAYLAND &&
                         !android_window_supported(display))
                    ? EGL_PBUFFER_BIT
                    : ~0);
    case EGL_RENDERABLE_TYPE:
        return display->renderable;
    case EGL_CONFORMANT:
        return display->conformant;
    case EGL_NATIVE_VISUAL_ID:
        if (opaque)
            return opaque_android_window_supported(display) ? PG_ANDROID_RGBX_8888 : 0;
        if (display->platform == PG_PLATFORM_ANDROID)
            return display->native_visual;
        return display->platform == PG_PLATFORM_GBM ? PG_GBM_ARGB8888 : 0;
    case PG_ANDROID_RECORDABLE:
    case PG_ANDROID_FRAMEBUFFER_TARGET:
        // Neither Android video recording nor native renderbuffer writes
        // are implemented by the producer-only profile. Recognize the
        // query, but never claim a capability that is not proven.
        return display->presentation & PG_PRESENT_ANDROID_LINEAR ? EGL_FALSE : -1;
    case EGL_NATIVE_RENDERABLE:
        return EGL_FALSE;
    case EGL_CONFIG_CAVEAT:
    case EGL_TRANSPARENT_TYPE:
    case EGL_NATIVE_VISUAL_TYPE:
        return EGL_NONE;
    case EGL_COLOR_BUFFER_TYPE:
        return EGL_RGB_BUFFER;
    case EGL_LEVEL:
    case EGL_SAMPLE_BUFFERS:
    case EGL_SAMPLES:
    case EGL_LUMINANCE_SIZE:
    case EGL_ALPHA_MASK_SIZE:
    case EGL_TRANSPARENT_RED_VALUE:
    case EGL_TRANSPARENT_GREEN_VALUE:
    case EGL_TRANSPARENT_BLUE_VALUE:
        return 0;
    case EGL_BIND_TO_TEXTURE_RGB:
    case EGL_BIND_TO_TEXTURE_RGBA:
        return EGL_FALSE;
    case EGL_MIN_SWAP_INTERVAL:
        return 0;
    case EGL_MAX_SWAP_INTERVAL:
        return 1;
    case EGL_MAX_PBUFFER_WIDTH:
    case EGL_MAX_PBUFFER_HEIGHT:
        return PG_MAX_SIZE;
    case EGL_MAX_PBUFFER_PIXELS:
        return PG_MAX_SIZE * PG_MAX_SIZE;
    default:
        return -1;
    }
}

static EGLBoolean write_configs(EGLConfig* configs, EGLint size, EGLint* count, int rgba, int opaque) {
    if (!count || size < 0)
        return fail(EGL_BAD_PARAMETER);
    if (!configs) {
        *count = rgba + opaque;
        return EGL_TRUE;
    }
    *count = 0;
    // Keep the existing RGBA config first, including for A>=0 minimum
    // requests. Clients needing exact A=0 can inspect all matches.
    if (rgba && *count < size)
        configs[(*count)++] = PG_CONFIG;
    if (opaque && *count < size)
        configs[(*count)++] = PG_OPAQUE_CONFIG;
    return EGL_TRUE;
}

EGLBoolean eglGetConfigs(EGLDisplay display, EGLConfig* configs, EGLint size, EGLint* count) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    return d && write_configs(configs, size, count, 1, valid_config(d, PG_OPAQUE_CONFIG));
}

static int config_matches(const struct display* d, EGLConfig config, const EGLint* attribs, int* matches) {
    // EGL defaults EGL_SURFACE_TYPE to EGL_WINDOW_BIT. Preserve the old
    // RGBA-only adapter behavior, but do not return a pbuffer-only opaque
    // config for an implicit Android window request.
    int has_surface_type = 0, has_config_id = 0;
    *matches = 1;
    for (const EGLint* a = attribs; a && *a != EGL_NONE; a += 2) {
        const EGLint key = a[0], requested = a[1], actual = config_attribute(d, config, key);
        if (key == EGL_SURFACE_TYPE)
            has_surface_type = 1;
        if (key == EGL_CONFIG_ID && requested != EGL_DONT_CARE)
            has_config_id = 1;
        if (key == EGL_MATCH_NATIVE_PIXMAP) {
            if (requested != EGL_NONE)
                *matches = 0;
            continue;
        }
        if (actual < 0)
            return fail(EGL_BAD_ATTRIBUTE);
        if (requested == EGL_DONT_CARE)
            continue;
        switch (key) {
        case EGL_BUFFER_SIZE:
        case EGL_RED_SIZE:
        case EGL_GREEN_SIZE:
        case EGL_BLUE_SIZE:
        case EGL_ALPHA_SIZE:
        case EGL_STENCIL_SIZE:
        case EGL_DEPTH_SIZE:
        case EGL_SAMPLES:
        case EGL_SAMPLE_BUFFERS:
        case EGL_LUMINANCE_SIZE:
        case EGL_ALPHA_MASK_SIZE:
            *matches &= actual >= requested;
            break;
        case EGL_SURFACE_TYPE:
        case EGL_RENDERABLE_TYPE:
        case EGL_CONFORMANT:
            *matches &= (actual & requested) == requested;
            break;
        default:
            *matches &= actual == requested;
            break;
        }
    }
    if (config == PG_OPAQUE_CONFIG && android_window_supported(d) && !opaque_android_window_supported(d) &&
        !has_surface_type && !has_config_id)
        *matches = 0;
    return EGL_TRUE;
}

EGLBoolean eglChooseConfig(EGLDisplay display, const EGLint* attribs, EGLConfig* configs, EGLint size, EGLint* count) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_FALSE;
    int rgba, opaque = 0;
    if (!config_matches(d, PG_CONFIG, attribs, &rgba) ||
        (valid_config(d, PG_OPAQUE_CONFIG) && !config_matches(d, PG_OPAQUE_CONFIG, attribs, &opaque)))
        return EGL_FALSE;
    return write_configs(configs, size, count, rgba, opaque);
}

EGLBoolean eglGetConfigAttrib(EGLDisplay display, EGLConfig config, EGLint attribute, EGLint* value) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_FALSE;
    if (!valid_config(d, config))
        return fail(EGL_BAD_CONFIG);
    if (!value)
        return fail(EGL_BAD_PARAMETER);
    EGLint actual = config_attribute(d, config, attribute);
    if (actual < 0)
        return fail(EGL_BAD_ATTRIBUTE);
    *value = actual;
    return EGL_TRUE;
}

EGLBoolean eglBindAPI(EGLenum api) {
    return api == EGL_OPENGL_ES_API ? EGL_TRUE : fail(EGL_BAD_PARAMETER);
}
EGLenum eglQueryAPI(void) {
    return EGL_OPENGL_ES_API;
}

EGLContext eglCreateContext(EGLDisplay display, EGLConfig config, EGLContext share, const EGLint* attribs) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_NO_CONTEXT;
    int managed = config == NULL && (d->managed_gbm || android_managed_supported(d));
    if (!valid_config(d, config) && !managed)
        return (fail(EGL_BAD_CONFIG), EGL_NO_CONTEXT);
    if (share && !lookup_context(d, share))
        return EGL_NO_CONTEXT;

    EGLint version = 1, minor = 0, flags = 0;
    for (const EGLint* a = attribs; a && *a != EGL_NONE; a += 2) {
        switch (a[0]) {
        case EGL_CONTEXT_CLIENT_VERSION:
            version = a[1];
            break;
        case EGL_CONTEXT_MINOR_VERSION_KHR:
            minor = a[1];
            break;
        case EGL_CONTEXT_FLAGS_KHR:
            flags = a[1];
            break;
        default:
            return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_CONTEXT);
        }
    }
    if (flags & ~EGL_CONTEXT_OPENGL_DEBUG_BIT_KHR)
        return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_CONTEXT);
    if (minor != 0 || (version != 2 && version != 3) || (version == 3 && !(d->renderable & EGL_OPENGL_ES3_BIT_KHR)))
        return (fail(EGL_BAD_MATCH), EGL_NO_CONTEXT);

    struct context* c = calloc(1, sizeof(*c));
    if (!c)
        return (fail(EGL_BAD_ALLOC), EGL_NO_CONTEXT);
    const int opaque = config == PG_OPAQUE_CONFIG;
    int id = pg_gl(PG_CREATE_CONTEXT, pg_ptr(share), managed, version, flags, opaque);
    if (!called(id)) {
        free(c);
        return EGL_NO_CONTEXT;
    }
    c->id = (uint32_t)id;
    c->version = version;
    c->opaque = opaque;
    c->next = d->contexts;
    d->contexts = c;
    return (EGLContext)(uintptr_t)c->id;
}

EGLBoolean eglDestroyContext(EGLDisplay display, EGLContext context) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_FALSE;
    struct context** link = lookup_context(d, context);
    if (!link || !called(pg_gl(PG_DESTROY_CONTEXT, pg_ptr(context))))
        return EGL_FALSE;
    struct context* c = *link;
    *link = c->next;
    free(c);
    return EGL_TRUE;
}

EGLBoolean eglQueryContext(EGLDisplay display, EGLContext context, EGLint attribute, EGLint* value) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    struct context** link = d ? lookup_context(d, context) : NULL;
    if (!link)
        return EGL_FALSE;
    if (!value)
        return fail(EGL_BAD_PARAMETER);
    switch (attribute) {
    case EGL_CONTEXT_CLIENT_VERSION:
        *value = (*link)->version;
        break;
    case EGL_CONTEXT_CLIENT_TYPE:
        *value = EGL_OPENGL_ES_API;
        break;
    case EGL_CONFIG_ID:
        *value = (*link)->opaque ? 2 : 1;
        break;
    case EGL_RENDER_BUFFER:
        *value = pg_ptr(context) == current_context && current_draw ? EGL_BACK_BUFFER : EGL_NONE;
        break;
    default:
        return fail(EGL_BAD_ATTRIBUTE);
    }
    return EGL_TRUE;
}

static int fb_size(int* width, int* height) {
    int size[2];
    int result = pg_gl(PG_FB_SIZE, pg_ptr(size));
    if (result < 0)
        return result;
    *width = size[0];
    *height = size[1];
    return 0;
}

static EGLSurface make_surface(struct display* d, enum surface_kind kind, int width, int height,
                               struct pg_wayland* window, int opaque) {
    struct surface* s = calloc(1, sizeof(*s));
    if (!s) {
        pg_wayland_destroy(window);
        return (fail(EGL_BAD_ALLOC), EGL_NO_SURFACE);
    }
    int id = pg_gl(PG_CREATE_SURFACE, (uint32_t)width, (uint32_t)height, (uint32_t)kind, opaque);
    if (!called(id)) {
        pg_wayland_destroy(window);
        free(s);
        return EGL_NO_SURFACE;
    }
    *s = (struct surface){.id = (uint32_t)id,
                          .kind = kind,
                          .width = width,
                          .height = height,
                          .window = window,
                          .opaque = opaque,
                          .next = d->surfaces};
    d->surfaces = s;
    return (EGLSurface)(uintptr_t)s->id;
}

static EGLSurface make_gbm_surface(struct display* display, void* native) {
    struct pg_gbm_geometry size;
    if (!gbm.begin(display->native, native, &size))
        return (fail(EGL_BAD_NATIVE_WINDOW), EGL_NO_SURFACE);
    struct surface* surface = calloc(1, sizeof(*surface));
    if (!surface) {
        gbm.end(native);
        return (fail(EGL_BAD_ALLOC), EGL_NO_SURFACE);
    }
    uint32_t handles[PG_GBM_SLOTS];
    int id = pg_gl(PG_CREATE_GBM_SURFACE, size.width, size.height, (uint32_t)size.fd, pg_ptr(handles));
    if (!called(id)) {
        gbm.end(native);
        free(surface);
        return EGL_NO_SURFACE;
    }
    gbm.buffers(native, handles);
    *surface = (struct surface){.id = (uint32_t)id,
                                .kind = GBM,
                                .width = (int)size.width,
                                .height = (int)size.height,
                                .gbm_window = native,
                                .next = display->surfaces};
    display->surfaces = surface;
    return (EGLSurface)(uintptr_t)id;
}

#if defined(PODISH_ANDROID_WINDOW)
static EGLSurface make_android_surface(struct display* display, void* native, int opaque) {
    int width, height;
    struct pg_android_window* window = pg_android_window_open(
        native, &width, &height,
        opaque ? PG_ANDROID_RGBX_8888
               : (display->presentation & PG_PRESENT_ANDROID_LINEAR ? display->native_visual : 0),
        (display->presentation & PG_PRESENT_ANDROID_FENCE) != 0);
    if (!window)
        return (fail(EGL_BAD_NATIVE_WINDOW), EGL_NO_SURFACE);
    struct surface* surface = calloc(1, sizeof(*surface));
    if (!surface) {
        pg_android_window_close(window);
        return (fail(EGL_BAD_ALLOC), EGL_NO_SURFACE);
    }
    int id = pg_gl(PG_CREATE_ANDROID_WINDOW, width, height, opaque);
    if (id <= 0) {
        pg_android_window_close(window);
        free(surface);
        return (fail(EGL_BAD_ALLOC), EGL_NO_SURFACE);
    }
    *surface = (struct surface){.id = (uint32_t)id,
                                .kind = ANDROID_WINDOW,
                                .opaque = opaque,
                                .width = width,
                                .height = height,
                                .android_window = window,
                                .next = display->surfaces};
    display->surfaces = surface;
    return (EGLSurface)(uintptr_t)id;
}
#endif

EGLSurface eglCreateWindowSurface(EGLDisplay display, EGLConfig config, EGLNativeWindowType native,
                                  const EGLint* attribs) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_NO_SURFACE;
    if (!valid_config(d, config))
        return (fail(EGL_BAD_CONFIG), EGL_NO_SURFACE);
    if (!(config_attribute(d, config, EGL_SURFACE_TYPE) & EGL_WINDOW_BIT))
        return (fail(EGL_BAD_MATCH), EGL_NO_SURFACE);
    for (const EGLint* a = attribs; a && *a != EGL_NONE; a += 2)
        if (a[0] != EGL_RENDER_BUFFER || a[1] != EGL_BACK_BUFFER)
            return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_SURFACE);

#if defined(PODISH_ANDROID_WINDOW)
    if (d->platform == PG_PLATFORM_ANDROID)
        return make_android_surface(d, native, config == PG_OPAQUE_CONFIG);
#endif
    if (d->platform == PG_PLATFORM_GBM)
        return make_gbm_surface(d, (void*)(uintptr_t)native);
    int width, height;
    if (d->platform == PG_PLATFORM_WAYLAND) {
        struct pg_wayland* window = pg_wayland_create(d->native, (struct wl_egl_window*)(uintptr_t)native,
                                                      (d->presentation & PG_PRESENT_LINEAR) != 0);
        if (!window)
            return (fail(EGL_BAD_NATIVE_WINDOW), EGL_NO_SURFACE);
        if (pg_wayland_size(window, &width, &height) < 0) {
            pg_wayland_destroy(window);
            return (fail(EGL_BAD_NATIVE_WINDOW), EGL_NO_SURFACE);
        }
        return make_surface(d, WAYLAND, width, height, window, 0);
    }
    if (d->platform == PG_PLATFORM_SURFACELESS)
        return (fail(EGL_BAD_MATCH), EGL_NO_SURFACE);
    if (!called(fb_size(&width, &height)))
        return EGL_NO_SURFACE;
    return make_surface(d, FBDEV, width, height, NULL, 0);
}

EGLSurface eglCreatePlatformWindowSurface(EGLDisplay d, EGLConfig c, void* native, const EGLAttrib* a) {
    EGLint attrs[33];
    if (!narrow_attributes(a, attrs, sizeof(attrs) / sizeof(attrs[0]) / 2))
        return EGL_NO_SURFACE;
    return eglCreateWindowSurface(d, c, (EGLNativeWindowType)(uintptr_t)native, attrs);
}

PODISH_EXPORT EGLSurface eglCreatePlatformWindowSurfaceEXT(EGLDisplay d, EGLConfig c, void* native, const EGLint* a) {
    return eglCreateWindowSurface(d, c, (EGLNativeWindowType)(uintptr_t)native, a);
}

EGLSurface eglCreatePbufferSurface(EGLDisplay display, EGLConfig config, const EGLint* attribs) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_NO_SURFACE;
    if (!valid_config(d, config))
        return (fail(EGL_BAD_CONFIG), EGL_NO_SURFACE);
    int width = 1, height = 1;
    for (const EGLint* a = attribs; a && *a != EGL_NONE; a += 2) {
        switch (a[0]) {
        case EGL_WIDTH:
            width = a[1];
            break;
        case EGL_HEIGHT:
            height = a[1];
            break;
        case EGL_LARGEST_PBUFFER:
            break;
        case EGL_TEXTURE_FORMAT:
        case EGL_TEXTURE_TARGET:
            if (a[1] == EGL_NO_TEXTURE)
                break;
            return (fail(EGL_BAD_MATCH), EGL_NO_SURFACE);
        default:
            return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_SURFACE);
        }
    }
    enum surface_kind kind = PBUFFER;
    const char* present = getenv("PODISH_EGL_FBDEV_PBUFFER");
    if (d->platform != PG_PLATFORM_WAYLAND && present && strcmp(present, "1") == 0)
        kind = FBDEV_PBUFFER;
    const int opaque = config == PG_OPAQUE_CONFIG;
    if (opaque && kind != PBUFFER)
        return (fail(EGL_BAD_MATCH), EGL_NO_SURFACE);
    return make_surface(d, kind, width, height, NULL, opaque);
}

EGLBoolean eglDestroySurface(EGLDisplay display, EGLSurface handle) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_FALSE;
    struct surface* s = lookup_surface(d, handle);
    if (!s || !called(pg_gl(PG_DESTROY_SURFACE, s->id)))
        return EGL_FALSE;
    s->deleted = 1;
    collect_surface(d, s);
    return EGL_TRUE;
}

static int refresh_size(struct surface* s) {
    int width, height;
    if (s->kind == PBUFFER || s->kind == FBDEV_PBUFFER || s->kind == GBM || s->kind == ANDROID_WINDOW)
        return EGL_TRUE;
    if (s->kind == WAYLAND) {
        if (pg_wayland_size(s->window, &width, &height) < 0)
            return fail(EGL_BAD_NATIVE_WINDOW);
    } else if (!called(fb_size(&width, &height)))
        return EGL_FALSE;
    if (width == s->width && height == s->height)
        return EGL_TRUE;
    if (!called(pg_gl(PG_RESIZE_SURFACE, s->id, (uint32_t)width, (uint32_t)height)))
        return EGL_FALSE;
    s->width = width;
    s->height = height;
    return EGL_TRUE;
}

EGLBoolean eglQuerySurface(EGLDisplay display, EGLSurface handle, EGLint attribute, EGLint* value) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_FALSE;
    struct surface* s = lookup_surface(d, handle);
    if (!s)
        return EGL_FALSE;
    if (!value)
        return fail(EGL_BAD_PARAMETER);
    switch (attribute) {
    case EGL_WIDTH:
    case EGL_HEIGHT:
        if (!refresh_size(s))
            return EGL_FALSE;
        *value = attribute == EGL_WIDTH ? s->width : s->height;
        break;
    case EGL_CONFIG_ID:
        *value = s->opaque ? 2 : 1;
        break;
    case EGL_LARGEST_PBUFFER:
    case EGL_MIPMAP_TEXTURE:
    case EGL_MIPMAP_LEVEL:
        *value = EGL_FALSE;
        break;
    case EGL_TEXTURE_FORMAT:
    case EGL_TEXTURE_TARGET:
        *value = EGL_NO_TEXTURE;
        break;
    case EGL_RENDER_BUFFER:
        *value = EGL_BACK_BUFFER;
        break;
    case EGL_SWAP_BEHAVIOR:
        *value = EGL_BUFFER_DESTROYED;
        break;
    case EGL_HORIZONTAL_RESOLUTION:
    case EGL_VERTICAL_RESOLUTION:
    case EGL_PIXEL_ASPECT_RATIO:
        *value = EGL_UNKNOWN;
        break;
    default:
        return fail(EGL_BAD_ATTRIBUTE);
    }
    return EGL_TRUE;
}

EGLBoolean eglMakeCurrent(EGLDisplay display, EGLSurface draw_handle, EGLSurface read_handle, EGLContext context) {
    WITH_LOCK;
    struct display* d = lookup(display, context != EGL_NO_CONTEXT);
    if (!d)
        return EGL_FALSE;
    if (!context && (draw_handle || read_handle))
        return fail(EGL_BAD_MATCH);
    if (!!draw_handle != !!read_handle)
        return fail(EGL_BAD_MATCH);
    if (context && !(d == current && pg_ptr(context) == current_context) && !lookup_context(d, context))
        return EGL_FALSE;
    struct surface *draw = NULL, *read = NULL;
    if (draw_handle) {
        draw = lookup_surface(d, draw_handle);
        if (!draw)
            return EGL_FALSE;
    }
    if (read_handle) {
        read = draw_handle == read_handle ? draw : lookup_surface(d, read_handle);
        if (!read)
            return EGL_FALSE;
    }
#if defined(PODISH_ANDROID_WINDOW)
    if ((d->presentation & PG_PRESENT_ANDROID_LINEAR) &&
        ((draw && draw->android_swapping) || (read && read->android_swapping)))
        return fail(EGL_BAD_ACCESS);
    if (draw && draw->android_window &&
        !called(pg_android_window_acquire(draw->android_window, draw->id, &draw->width, &draw->height)))
        return EGL_FALSE;
    if (read && read != draw && read->android_window &&
        !called(pg_android_window_acquire(read->android_window, read->id, &read->width, &read->height)))
        return EGL_FALSE;
#endif
    if (!called(pg_gl(PG_MAKE_CURRENT, pg_ptr(context), pg_ptr(draw_handle), pg_ptr(read_handle))))
        return EGL_FALSE;
    replace_current(d, pg_ptr(context), draw, read);
    return EGL_TRUE;
}

EGLContext eglGetCurrentContext(void) {
    return (EGLContext)(uintptr_t)current_context;
}
EGLDisplay eglGetCurrentDisplay(void) {
    return current;
}

EGLSurface eglGetCurrentSurface(EGLint which) {
    struct surface* s;
    if (which == EGL_DRAW)
        s = current_draw;
    else if (which == EGL_READ)
        s = current_read;
    else
        return (fail(EGL_BAD_PARAMETER), EGL_NO_SURFACE);
    return s ? (EGLSurface)(uintptr_t)s->id : EGL_NO_SURFACE;
}

#if defined(PODISH_ANDROID_WINDOW)
// Called with lock held; on return lock is held again. A swap pins the
// surface until both potentially blocking native-window calls have returned.
// Other threads may operate on independent surfaces, or destroy/terminate
// this surface, but must not touch its mutable acquired slot.
static EGLBoolean native_swap_valid(struct display* d, struct surface* s, uint64_t epoch, uint32_t context) {
    if (!d->initialized || d->initialization_epoch != epoch)
        return fail(EGL_NOT_INITIALIZED);
    if (s->deleted || current != d || current_draw != s || current_context != context)
        return fail(EGL_BAD_SURFACE);
    return EGL_TRUE;
}

static EGLBoolean swap_android_linear(struct display* d, struct surface* s) {
    if (s->android_swapping)
        return fail(EGL_BAD_ACCESS);
    const uint64_t epoch = d->initialization_epoch;
    const uint32_t context = current_context;
    const uint32_t id = s->id;
    struct pg_android_window* window = s->android_window;
    int width = s->width, height = s->height;
    s->references++;
    s->android_swapping = 1;

    // Native PGR1 draws to an independent optimal surface. Acquire at this
    // presentation (not after the last queue), and never hold the shared EGL
    // object lock while BufferQueue waits for a slot or GPU/native queue work.
    // Keep size writes local while eglQuerySurface can run on another thread.
    pthread_mutex_unlock(&lock);
    int acquired = pg_android_window_acquire(window, id, &width, &height);
    pthread_mutex_lock(&lock);
    EGLBoolean ok = native_swap_valid(d, s, epoch, context) && called(acquired);
    if (ok) {
        s->width = width;
        s->height = height;
        pthread_mutex_unlock(&lock);
        int queued = pg_android_window_enqueue(window, id);
        pthread_mutex_lock(&lock);
        ok = native_swap_valid(d, s, epoch, context) && called(queued);
    }

    // A concurrently deleted window's acquired slot is canceled only by
    // its normal final close, after all current and temporary refs retire.
    // A successful enqueue already transferred the slot/fence to Android,
    // so there must be no second cancel or close of that fence here.
    s->android_swapping = 0;
    s->references--;
    collect_surface(d, s);
    return ok;
}
#endif

EGLBoolean eglSwapBuffers(EGLDisplay display, EGLSurface handle) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_FALSE;
    struct surface* s = lookup_surface(d, handle);
    if (!s)
        return EGL_FALSE;
    if (s != current_draw || d != current)
        return fail(EGL_BAD_SURFACE);
#if defined(PODISH_ANDROID_WINDOW)
    if (s->android_window) {
        if (d->presentation & PG_PRESENT_ANDROID_LINEAR)
            return swap_android_linear(d, s);
        // Browser managed rendering binds the next actual buffer as its
        // default framebuffer; keep its existing eager acquire contract.
        return called(pg_android_window_enqueue(s->android_window, s->id)) &&
               called(pg_android_window_acquire(s->android_window, s->id, &s->width, &s->height));
    }
#endif
    if (!refresh_size(s))
        return EGL_FALSE;
    if (s->kind == GBM) {
        int handle = pg_gl(PG_SWAP, s->id);
        if (!called(handle))
            return EGL_FALSE;
        gbm.publish(s->gbm_window, (uint32_t)handle);
        return EGL_TRUE;
    }
    int result = s->kind == WAYLAND ? pg_wayland_present(s->window, s->id, s->width, s->height)
                                    : pg_gl(s->kind == PBUFFER ? PG_SWAP : PG_FRAME, s->id);
    return called(result);
}

EGLBoolean eglSwapInterval(EGLDisplay display, EGLint interval) {
    WITH_LOCK;
    (void)interval;
    if (!lookup(display, 1))
        return EGL_FALSE;
#if defined(PODISH_ANDROID_WINDOW)
    if (current == display && current_draw && current_draw->android_window) {
        if (current_draw->android_swapping)
            return fail(EGL_BAD_ACCESS);
        return called(pg_android_window_swap_interval(current_draw->android_window, interval));
    }
#endif
    return current == display && current_draw ? EGL_TRUE : fail(EGL_BAD_SURFACE);
}

EGLBoolean eglReleaseThread(void) {
    WITH_LOCK;
    if (current && !called(pg_gl(PG_RELEASE_THREAD)))
        return EGL_FALSE;
    replace_current(NULL, 0, NULL, NULL);
    error = EGL_SUCCESS;
    return EGL_TRUE;
}

EGLBoolean eglWaitClient(void) {
    if (current)
        glFinish();
    return EGL_TRUE;
}
EGLBoolean eglWaitGL(void) {
    return eglWaitClient();
}
EGLBoolean eglWaitNative(EGLint engine) {
    return engine == EGL_CORE_NATIVE_ENGINE ? EGL_TRUE : fail(EGL_BAD_PARAMETER);
}

EGLBoolean eglSurfaceAttrib(EGLDisplay display, EGLSurface surface, EGLint attribute, EGLint value) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d || !lookup_surface(d, surface))
        return EGL_FALSE;
    if (attribute != EGL_SWAP_BEHAVIOR)
        return fail(EGL_BAD_ATTRIBUTE);
    return value == EGL_BUFFER_DESTROYED ? EGL_TRUE : fail(EGL_BAD_MATCH);
}

EGLSurface eglCreatePixmapSurface(EGLDisplay d, EGLConfig c, EGLNativePixmapType pixmap, const EGLint* a) {
    (void)d;
    (void)c;
    (void)pixmap;
    (void)a;
    return (fail(EGL_BAD_NATIVE_PIXMAP), EGL_NO_SURFACE);
}
EGLBoolean eglCopyBuffers(EGLDisplay d, EGLSurface s, EGLNativePixmapType target) {
    (void)d;
    (void)s;
    (void)target;
    return fail(EGL_BAD_NATIVE_PIXMAP);
}
EGLBoolean eglBindTexImage(EGLDisplay d, EGLSurface s, EGLint buffer) {
    (void)d;
    (void)s;
    (void)buffer;
    return fail(EGL_BAD_MATCH);
}
EGLBoolean eglReleaseTexImage(EGLDisplay d, EGLSurface s, EGLint buffer) {
    (void)d;
    (void)s;
    (void)buffer;
    return fail(EGL_BAD_MATCH);
}
EGLSurface eglCreatePbufferFromClientBuffer(EGLDisplay d, EGLenum type, EGLClientBuffer b, EGLConfig c,
                                            const EGLint* a) {
    (void)d;
    (void)type;
    (void)b;
    (void)c;
    (void)a;
    return (fail(EGL_BAD_PARAMETER), EGL_NO_SURFACE);
}

static EGLImage track_image(struct display* display, int id) {
    if (!called(id))
        return EGL_NO_IMAGE;
    struct image* image = malloc(sizeof(*image));
    if (!image) {
        pg_gl(PG_DESTROY_IMAGE, id);
        return (fail(EGL_BAD_ALLOC), EGL_NO_IMAGE);
    }
    *image = (struct image){(uint32_t)id, display->images};
    display->images = image;
    return (EGLImage)(uintptr_t)id;
}

PODISH_EXPORT EGLImage eglCreateImageKHR(EGLDisplay display, EGLContext ctx, EGLenum target, EGLClientBuffer buffer,
                                         const EGLint* attrs) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_NO_IMAGE;
#if defined(PODISH_ANDROID_WINDOW)
    if (d->platform == PG_PLATFORM_ANDROID && target == PG_NATIVE_BUFFER_ANDROID) {
        if (!android_managed_supported(d) && !(d->presentation & PG_PRESENT_ANDROID_READER))
            return (fail(EGL_BAD_MATCH), EGL_NO_IMAGE);
        if (ctx || !buffer)
            return (fail(EGL_BAD_PARAMETER), EGL_NO_IMAGE);
        for (const EGLint* a = attrs; a && a[0] != EGL_NONE; a += 2)
            if (a[0] != PG_IMAGE_PRESERVED || (a[1] != EGL_TRUE && a[1] != EGL_FALSE))
                return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_IMAGE);
        if (d->presentation & PG_PRESENT_ANDROID_READER)
            return track_image(d, pg_android_import_linear_image(buffer));
        const int fd = pg_android_image_fd(buffer);
        return fd < 0 ? (fail(EGL_BAD_PARAMETER), EGL_NO_IMAGE) : track_image(d, pg_gl(PG_IMPORT_ANDROID_BUFFER, fd));
    }
#endif
    if (ctx || buffer || !d->managed_gbm || target != PG_LINUX_DMA_BUF)
        return (fail(EGL_BAD_PARAMETER), EGL_NO_IMAGE);

    int width = 0, height = 0, pitch = 0, format = 0, offset = -1, fd = -1;
    unsigned i = 0;
    if (!attrs)
        return (fail(EGL_BAD_PARAMETER), EGL_NO_IMAGE);
    for (; i < 16 && attrs[i * 2] != EGL_NONE; i++) {
        const EGLint value = attrs[i * 2 + 1];
        switch (attrs[i * 2]) {
        case EGL_WIDTH:
            width = value;
            break;
        case EGL_HEIGHT:
            height = value;
            break;
        case PG_DMA_FOURCC:
            format = value;
            break;
        case PG_DMA_PITCH:
            pitch = value;
            break;
        case PG_DMA_OFFSET:
            offset = value;
            break;
        case PG_DMA_FD:
            fd = value;
            break;
        case PG_IMAGE_PRESERVED:
            if (value == EGL_TRUE || value == EGL_FALSE)
                break;
            return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_IMAGE);
        default:
            return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_IMAGE);
        }
    }
    if (i == 16 || fd < 0 || offset != 0 || pitch <= 0 || width <= 0 || height <= 0 ||
        (format != PG_GBM_XRGB8888 && format != PG_GBM_ARGB8888))
        return (fail(EGL_BAD_PARAMETER), EGL_NO_IMAGE);

    return track_image(d, pg_gl(PG_IMPORT_IMAGE, fd, width, height, pitch, format));
}

PODISH_EXPORT EGLBoolean eglDestroyImageKHR(EGLDisplay display, EGLImage image) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_FALSE;
    struct image** link = &d->images;
    while (*link && (*link)->id != pg_ptr(image))
        link = &(*link)->next;
    if (!*link)
        return fail(EGL_BAD_PARAMETER);
    if (!called(pg_gl(PG_DESTROY_IMAGE, pg_ptr(image))))
        return EGL_FALSE;
    struct image* found = *link;
    *link = found->next;
    free(found);
    return EGL_TRUE;
}

PODISH_EXPORT EGLBoolean eglQueryDmaBufFormatsEXT(EGLDisplay display, EGLint max, EGLint* formats, EGLint* count) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_FALSE;
    if (!d->managed_gbm || !count || max < 0 || (max && !formats))
        return fail(EGL_BAD_PARAMETER);
    if (max > 0)
        formats[0] = PG_GBM_XRGB8888;
    if (max > 1)
        formats[1] = PG_GBM_ARGB8888;
    *count = max == 1 ? 1 : 2;
    return EGL_TRUE;
}

PODISH_EXPORT EGLBoolean eglQueryDmaBufModifiersEXT(EGLDisplay display, EGLint format, EGLint max, uint64_t* modifiers,
                                                    EGLBoolean* external, EGLint* count) {
    WITH_LOCK;
    struct display* d = lookup(display, 1);
    if (!d)
        return EGL_FALSE;
    if (!d->managed_gbm || !count || max < 0 || (max && !modifiers) ||
        (format != PG_GBM_XRGB8888 && format != PG_GBM_ARGB8888))
        return fail(EGL_BAD_PARAMETER);
    // The GPU layout is opaque to the guest and uses implicit DRM modifiers.
    if (max > 0) {
        modifiers[0] = 0x00ffffffffffffffull;
        if (external)
            external[0] = EGL_FALSE;
    }
    *count = 1;
    return EGL_TRUE;
}

EGLImage eglCreateImage(EGLDisplay display, EGLContext ctx, EGLenum target, EGLClientBuffer buffer,
                        const EGLAttrib* attrs) {
    EGLint converted[33];
    if (!narrow_attributes(attrs, converted, sizeof(converted) / sizeof(converted[0]) / 2))
        return EGL_NO_IMAGE;
    return eglCreateImageKHR(display, ctx, target, buffer, converted);
}

EGLBoolean eglDestroyImage(EGLDisplay display, EGLImage image) {
    return eglDestroyImageKHR(display, image);
}

#if defined(PODISH_ANDROID_WINDOW)
enum { PG_GL_FINISH = 108, PG_GL_FLUSH = 109 };

static struct display* lookup_fence_display(EGLDisplay display) {
    struct display* d = lookup(display, 1);
    if (d && d->platform != PG_PLATFORM_ANDROID) {
        fail(EGL_BAD_DISPLAY);
        return NULL;
    }
    return d;
}

static struct fence_sync** lookup_fence(EGLDisplay display, EGLSync sync) {
    struct display* d = lookup_fence_display(display);
    if (!d)
        return NULL;
    for (struct fence_sync** link = &d->fences; *link; link = &(*link)->next)
        if ((*link)->id == (uintptr_t)sync)
            return link;
    fail(EGL_BAD_PARAMETER);
    return NULL;
}

static EGLSync create_fence(EGLDisplay display, EGLenum type, const EGLint* attrs) {
    WITH_LOCK;
    struct display* d = lookup_fence_display(display);
    if (!d)
        return EGL_NO_SYNC;
    int native = (d->presentation & PG_PRESENT_ANDROID_FENCE) != 0;
    int fd = -1, condition = EGL_SYNC_PRIOR_COMMANDS_COMPLETE;
    if (type == EGL_SYNC_FENCE) {
        if (attrs && attrs[0] != EGL_NONE)
            return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_SYNC);
    } else if (native && type == PG_SYNC_NATIVE_FENCE) {
        if (attrs && attrs[0] != EGL_NONE) {
            if (attrs[0] != PG_SYNC_NATIVE_FENCE_FD || attrs[2] != EGL_NONE || attrs[1] < -1)
                return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_SYNC);
            fd = attrs[1];
            if (fd >= 0)
                condition = PG_SYNC_NATIVE_FENCE_SIGNALED;
        }
    } else
        return (fail(EGL_BAD_ATTRIBUTE), EGL_NO_SYNC);
    if (d != current || !current_context || (!native && !android_managed_supported(d))) {
        if (fd >= 0)
            close(fd);
        return (fail(EGL_BAD_MATCH), EGL_NO_SYNC);
    }
    if (!next_fence_id) {
        if (fd >= 0)
            close(fd);
        return (fail(EGL_BAD_ALLOC), EGL_NO_SYNC);
    }
    struct fence_sync* fence = malloc(sizeof(*fence));
    if (!fence) {
        if (fd >= 0)
            close(fd);
        return (fail(EGL_BAD_ALLOC), EGL_NO_SYNC);
    }
    if (native) {
        if (fd >= 0) {
            // Only a guest virtual sync-file can be imported. Ownership of
            // the descriptor transfers to this EGL sync; poll/dup never
            // grants authority to signal the producer's fence.
            if (pg_gl(PG_VALIDATE_GPU_FENCE, fd) != 1) {
                close(fd);
                free(fence);
                return (fail(EGL_BAD_PARAMETER), EGL_NO_SYNC);
            }
        } else {
            // Synchronous, real GPU completion (including dirty PGR1 FBO
            // publication) before returning an already-signaled sync-file.
            uint64_t epoch = d->initialization_epoch;
            pthread_mutex_unlock(&lock);
            fd = pg_gl(PG_CREATE_GPU_FENCE);
            pthread_mutex_lock(&lock);
            if (!d->initialized || d->initialization_epoch != epoch) {
                if (fd >= 0)
                    close(fd);
                free(fence);
                return (fail(EGL_NOT_INITIALIZED), EGL_NO_SYNC);
            }
            if (fd < 0) {
                called(fd);
                free(fence);
                return EGL_NO_SYNC;
            }
        }
    } else if (!called(pg_gl(PG_GL_FINISH))) {
        free(fence);
        return EGL_NO_SYNC;
    }
    if (!next_fence_id) {
        if (fd >= 0)
            close(fd);
        free(fence);
        return (fail(EGL_BAD_ALLOC), EGL_NO_SYNC);
    }
    *fence =
        (struct fence_sync){.id = next_fence_id++, .fd = fd, .type = type, .condition = condition, .next = d->fences};
    d->fences = fence;
    return (EGLSync)fence->id;
}

EGLSync eglCreateSync(EGLDisplay display, EGLenum type, const EGLAttrib* attrs) {
    EGLint converted[5];
    if (!narrow_attributes(attrs, converted, sizeof(converted) / sizeof(converted[0]) / 2))
        return EGL_NO_SYNC;
    return create_fence(display, type, converted);
}

PODISH_EXPORT EGLSync eglCreateSyncKHR(EGLDisplay display, EGLenum type, const EGLint* attrs) {
    return create_fence(display, type, attrs);
}

static EGLBoolean destroy_fence(EGLDisplay display, EGLSync sync) {
    WITH_LOCK;
    struct fence_sync** link = lookup_fence(display, sync);
    if (!link)
        return EGL_FALSE;
    struct fence_sync* fence = *link;
    *link = fence->next;
    if (fence->fd >= 0)
        close(fence->fd);
    free(fence);
    return EGL_TRUE;
}

EGLBoolean eglDestroySync(EGLDisplay display, EGLSync sync) {
    return destroy_fence(display, sync);
}

PODISH_EXPORT EGLBoolean eglDestroySyncKHR(EGLDisplay display, EGLSync sync) {
    return destroy_fence(display, sync);
}

static uint64_t fence_now(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000000000u + (uint64_t)ts.tv_nsec;
}

// Duplicate while holding the guest EGL object lock, then wait without
// the lock. A destroyed sync cannot invalidate an in-progress wait.
static int poll_fence(int fd, uint64_t timeout) {
    uint64_t start = fence_now();
    for (;;) {
        int ms = -1;
        if (timeout != UINT64_MAX) {
            uint64_t elapsed = fence_now() - start;
            uint64_t left = elapsed >= timeout ? 0 : timeout - elapsed;
            uint64_t millis = left / 1000000u + (left % 1000000u != 0);
            ms = millis > INT_MAX ? INT_MAX : (int)millis;
        }
        struct pollfd p = {.fd = fd, .events = POLLIN};
        int ready = poll(&p, 1, ms);
        if (ready > 0)
            return (p.revents & (POLLERR | POLLNVAL)) ? -1 : (p.revents & POLLIN) ? 1 : -1;
        if (ready < 0 && errno != EINTR)
            return -1;
        if (timeout != UINT64_MAX && fence_now() - start >= timeout)
            return 0;
    }
}

static EGLint client_wait_fence(EGLDisplay display, EGLSync sync, EGLint flags, EGLTime timeout) {
    int fd;
    {
        WITH_LOCK;
        struct fence_sync** link = lookup_fence(display, sync);
        if (!link)
            return EGL_FALSE;
        if (flags & ~EGL_SYNC_FLUSH_COMMANDS_BIT)
            return fail(EGL_BAD_PARAMETER);
        if ((*link)->fd < 0)
            return EGL_CONDITION_SATISFIED; // original Browser completion
        fd = fcntl((*link)->fd, F_DUPFD_CLOEXEC, 0);
        if (fd < 0)
            return fail(EGL_BAD_ALLOC);
    }
    int ready = poll_fence(fd, 0);
    if (!ready && (flags & EGL_SYNC_FLUSH_COMMANDS_BIT) && display == current && current_context &&
        !called(pg_gl(PG_GL_FLUSH))) {
        close(fd);
        return EGL_FALSE;
    }
    if (!ready && timeout != 0)
        ready = poll_fence(fd, timeout);
    close(fd);
    if (ready < 0)
        return fail(EGL_BAD_ACCESS);
    return ready ? EGL_CONDITION_SATISFIED : EGL_TIMEOUT_EXPIRED;
}

EGLint eglClientWaitSync(EGLDisplay display, EGLSync sync, EGLint flags, EGLTime timeout) {
    return client_wait_fence(display, sync, flags, timeout);
}

PODISH_EXPORT EGLint eglClientWaitSyncKHR(EGLDisplay display, EGLSync sync, EGLint flags, EGLTime timeout) {
    return client_wait_fence(display, sync, flags, timeout);
}

EGLBoolean eglWaitSync(EGLDisplay display, EGLSync sync, EGLint flags) {
    if (flags)
        return fail(EGL_BAD_PARAMETER);
    if (display != current || !current_context)
        return fail(EGL_BAD_MATCH);
    return client_wait_fence(display, sync, 0, UINT64_MAX) == EGL_CONDITION_SATISFIED;
}

PODISH_EXPORT EGLint eglDupNativeFenceFDANDROID(EGLDisplay display, EGLSync sync) {
    WITH_LOCK;
    struct fence_sync** link = lookup_fence(display, sync);
    if (!link)
        return -1;
    if ((*link)->type != PG_SYNC_NATIVE_FENCE || (*link)->fd < 0)
        return (fail(EGL_BAD_PARAMETER), -1);
    int fd = fcntl((*link)->fd, F_DUPFD_CLOEXEC, 0);
    if (fd < 0)
        fail(EGL_BAD_ALLOC);
    return fd;
}

static EGLBoolean get_fence_attribute(EGLDisplay display, EGLSync sync, EGLint attr, EGLAttrib* value) {
    WITH_LOCK;
    struct fence_sync** link = lookup_fence(display, sync);
    if (!link)
        return EGL_FALSE;
    struct fence_sync* fence = *link;
    if (!value)
        return fail(EGL_BAD_PARAMETER);
    switch (attr) {
    case EGL_SYNC_TYPE:
        *value = fence->type;
        break;
    case EGL_SYNC_STATUS:
        if (fence->fd < 0)
            *value = EGL_SIGNALED;
        else {
            int ready = poll_fence(fence->fd, 0);
            if (ready < 0)
                return fail(EGL_BAD_ACCESS);
            *value = ready ? EGL_SIGNALED : EGL_UNSIGNALED;
        }
        break;
    case EGL_SYNC_CONDITION:
        *value = fence->condition;
        break;
    default:
        return fail(EGL_BAD_ATTRIBUTE);
    }
    return EGL_TRUE;
}

EGLBoolean eglGetSyncAttrib(EGLDisplay display, EGLSync sync, EGLint attr, EGLAttrib* value) {
    return get_fence_attribute(display, sync, attr, value);
}

PODISH_EXPORT EGLBoolean eglGetSyncAttribKHR(EGLDisplay display, EGLSync sync, EGLint attr, EGLint* value) {
    if (!value)
        return fail(EGL_BAD_PARAMETER);
    EGLAttrib result;
    if (!get_fence_attribute(display, sync, attr, &result))
        return EGL_FALSE;
    *value = (EGLint)result;
    return EGL_TRUE;
}
#endif

__eglMustCastToProperFunctionPointerType eglGetProcAddress(const char* name) {
    if (!name)
        return NULL;
#define PROC(f)                                                                                                        \
    if (strcmp(name, #f) == 0)                                                                                         \
    return (__eglMustCastToProperFunctionPointerType)f
    PROC(eglGetPlatformDisplayEXT);
    PROC(eglCreatePlatformWindowSurfaceEXT);
    PROC(eglQueryDevicesEXT);
    PROC(eglQueryDeviceStringEXT);
    PROC(eglQueryDeviceAttribEXT);
    PROC(eglQueryDisplayAttribEXT);
    PROC(eglCreateImageKHR);
    PROC(eglDestroyImageKHR);
    PROC(eglCreateImage);
    PROC(eglDestroyImage);
#if defined(PODISH_ANDROID_WINDOW)
    PROC(eglCreateSync);
    PROC(eglDestroySync);
    PROC(eglClientWaitSync);
    PROC(eglGetSyncAttrib);
    PROC(eglWaitSync);
    PROC(eglCreateSyncKHR);
    PROC(eglDupNativeFenceFDANDROID);
    PROC(eglDestroySyncKHR);
    PROC(eglClientWaitSyncKHR);
    PROC(eglGetSyncAttribKHR);
#endif
    PROC(eglQueryDmaBufFormatsEXT);
    PROC(eglQueryDmaBufModifiersEXT);
    PROC(glEGLImageTargetRenderbufferStorageOES);
    PROC(glEGLImageTargetTexture2DOES);
#undef PROC
    if (strncmp(name, "gl", 2) == 0)
        return (__eglMustCastToProperFunctionPointerType)pg_get_gl_proc(name);
    return NULL;
}
