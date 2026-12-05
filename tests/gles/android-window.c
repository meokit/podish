// Real Bionic generated EGL/GLES producer + the production HWC Wayland
// consumer and actual backend-neutral gralloc HAL. The test supplies
// ANativeWindow callbacks, not Android's actual BufferQueue.
#include "wayland.h"
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <GLES2/gl2.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <hardware/gralloc.h>
#include <poll.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <system/window.h>
#include <unistd.h>

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL line %d: %s (EGL %x errno %d)\n", __LINE__, #x, eglGetError(), errno);               \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)
enum { WIDTH = 97, HEIGHT = 63, PITCH = 512, SLOTS = 3, FRAMES = 8 };
enum { BGRA = 5, ARGB = 0x34325241 };
struct slot {
    struct ANativeWindowBuffer buffer;
    native_handle_t* handle;
    int retire;
};
static struct slot slots[SLOTS];
static int next, queued, canceled, refs, format, usage, fail_once, invalid_fd = -1, original_fd;
static struct ANativeWindowBuffer* acquired;

static void inc(android_native_base_t* b) {
    (void)b;
    ++refs;
}
static void dec(android_native_base_t* b) {
    (void)b;
    --refs;
}
static int interval(struct ANativeWindow* w, int i) {
    (void)w;
    return i == 1 ? 0 : -EINVAL;
}
static int query(const struct ANativeWindow* w, int what, int* value) {
    (void)w;
    switch (what) {
    case NATIVE_WINDOW_WIDTH:
        *value = WIDTH;
        return 0;
    case NATIVE_WINDOW_HEIGHT:
        *value = HEIGHT;
        return 0;
    case NATIVE_WINDOW_FORMAT:
        *value = format;
        return 0;
    default:
        return -EINVAL;
    }
}
static int perform(struct ANativeWindow* w, int op, ...) {
    (void)w;
    va_list ap;
    va_start(ap, op);
    int value = va_arg(ap, int);
    va_end(ap);
    if (op == NATIVE_WINDOW_SET_USAGE) {
        usage = value;
        return 0;
    }
    if (op == NATIVE_WINDOW_SET_BUFFERS_FORMAT) {
        format = value;
        return value == BGRA ? 0 : -EINVAL;
    }
    return -EINVAL;
}
static struct slot* find(struct ANativeWindowBuffer* b) {
    for (int i = 0; i < SLOTS; ++i)
        if (&slots[i].buffer == b)
            return &slots[i];
    CHECK(0);
    return NULL;
}
static int dequeue(struct ANativeWindow* w, struct ANativeWindowBuffer** b, int* fence) {
    (void)w;
    CHECK(!acquired);
    struct slot* s = &slots[next % SLOTS];
    ++next;
    if (fail_once == 1)
        s->handle->data[6] -= 4;
    if (fail_once == 2) {
        s->handle->data[6] -= 4;
        s->handle->data[5]--;
        s->buffer.stride--;
    }
    if (fail_once == 3) {
        original_fd = s->handle->data[0];
        s->handle->data[0] = invalid_fd;
    }
    *b = acquired = &s->buffer;
    *fence = s->retire;
    s->retire = -1;
    return 0;
}
static int cancel(struct ANativeWindow* w, struct ANativeWindowBuffer* b, int fence) {
    (void)w;
    CHECK(b == acquired);
    struct slot* s = find(b);
    CHECK(s->retire == -1);
    s->retire = fence;
    if (fail_once) {
        if (fail_once == 3)
            s->handle->data[0] = original_fd;
        s->handle->data[6] = PITCH;
        s->handle->data[5] = s->buffer.stride = PITCH / 4;
        fail_once = 0;
    }
    ++canceled;
    acquired = NULL;
    return 0;
}
static int queue(struct ANativeWindow* w, struct ANativeWindowBuffer* b, int fence) {
    (void)w;
    CHECK(b == acquired && fence >= 0);
    struct pollfd p = {.fd = fence, .events = POLLIN};
    CHECK(poll(&p, 1, 0) == 1 && (p.revents & POLLIN));
    struct slot* s = find(b);
    CHECK(s->retire == -1);
    s->retire = podish_wayland_present_dmabuf(s->handle->data[0], WIDTH, HEIGHT, PITCH, 0, ARGB, fence);
    close(fence);
    CHECK(s->retire >= 0 && podish_wayland_test_roundtrip());
    ++queued;
    acquired = NULL;
    // Allow actual compositor presentation rather than coalescing commits.
    usleep(100000);
    return 0;
}
static struct ANativeWindow window = {
    .common = {.magic = ANDROID_NATIVE_WINDOW_MAGIC, .version = sizeof(window), .incRef = inc, .decRef = dec},
    .setSwapInterval = interval,
    .query = query,
    .perform = perform,
    .dequeueBuffer = dequeue,
    .cancelBuffer = cancel,
    .queueBuffer = queue,
};
int main(void) {
    int gpu = open("/dev/podish-gpu", O_RDWR | O_CLOEXEC);
    uint32_t page = 0;
    CHECK(gpu >= 0 && ioctl(gpu, 0x8004b802u, &page) == 0 && page && !(page & (page - 1)));
    uint32_t size = (PITCH * HEIGHT + page - 1) & ~(page - 1);
    CHECK(close(gpu) == 0);
    CHECK(open("/dev/podish-vulkan-direct", O_RDWR) < 0 && !dlopen("libvulkan.so", RTLD_NOW));
    void* gralloc = dlopen("/vendor/lib64/hw/gralloc.podish.so", RTLD_NOW);
    CHECK(gralloc);
    gralloc_module_t* module = dlsym(gralloc, "HMI");
    alloc_device_t* allocator = NULL;
    CHECK(module &&
          module->common.methods->open(&module->common, GRALLOC_HARDWARE_GPU0, (hw_device_t**)&allocator) == 0 &&
          allocator);
    for (int i = 0; i < SLOTS; ++i) {
        buffer_handle_t h = NULL;
        int stride = 0;
        CHECK(!allocator->alloc(allocator, WIDTH, HEIGHT, BGRA, GRALLOC_USAGE_HW_RENDER | GRALLOC_USAGE_HW_TEXTURE, &h,
                                &stride));
        CHECK(h && h->version == sizeof(*h) && h->numFds == 1 && h->numInts == 8 && h->data[1] == 0x50475231 &&
              h->data[2] == WIDTH && h->data[3] == HEIGHT && h->data[4] == BGRA && stride == PITCH / 4 &&
              h->data[5] == stride && h->data[6] == PITCH && h->data[7] == 0 && h->data[8] == (int)size);
        struct slot* s = &slots[i];
        s->retire = -1;
        s->handle = (native_handle_t*)h; // malformed-metadata negative tests only
        s->buffer = (struct ANativeWindowBuffer){
            .common = {.magic = ANDROID_NATIVE_BUFFER_MAGIC, .version = sizeof(s->buffer)},
            .width = WIDTH,
            .height = HEIGHT,
            .stride = stride,
            .format = BGRA,
            .handle = h,
        };
    }
    for (int i = 0; i < 300 && !podish_wayland_ready(); ++i)
        usleep(10000);
    CHECK(podish_wayland_ready() && podish_wayland_has_dmabuf());
    EGLDisplay d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(d && eglInitialize(d, NULL, NULL));
    const char* ext = eglQueryString(d, EGL_EXTENSIONS);
    CHECK(ext && !strstr(ext, "EGL_ANDROID_image_native_buffer") && !strstr(ext, "EGL_KHR_no_config_context"));
    EGLConfig config;
    EGLint n, visual;
    const EGLint attrs[] = {EGL_SURFACE_TYPE, EGL_WINDOW_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_NONE};
    CHECK(eglChooseConfig(d, attrs, &config, 1, &n) && n == 1);
    CHECK(eglGetConfigAttrib(d, config, EGL_NATIVE_VISUAL_ID, &visual) && visual == BGRA);
    const EGLint ctxattrs[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
    EGLContext ctx = eglCreateContext(d, config, EGL_NO_CONTEXT, ctxattrs);
    CHECK(ctx);
    EGLSurface s = eglCreateWindowSurface(d, config, &window, NULL);
    CHECK(s && refs == 1 && format == BGRA && usage);
    invalid_fd = open("/dev/null", O_RDWR | O_CLOEXEC);
    CHECK(invalid_fd >= 0);
    for (int i = 1; i <= 3; ++i) {
        fail_once = i;
        CHECK(!eglMakeCurrent(d, s, s, ctx) && eglGetError() != EGL_SUCCESS && canceled == i);
    }
    close(invalid_fd);
    CHECK(eglMakeCurrent(d, s, s, ctx));
    CHECK(eglSwapInterval(d, 1));
    const char* renderer = (const char*)glGetString(GL_RENDERER);
    const char* expected = getenv("PODISH_EXPECT_RENDERER");
    CHECK(renderer && expected && strstr(renderer, expected));
    for (int i = 0; i < FRAMES; ++i) {
        glViewport(0, 0, WIDTH, HEIGHT);
        glClearColor(i & 1 ? 1.0f : 0.0f, 0.25f, 0.5f, 1.0f);
        glClear(GL_COLOR_BUFFER_BIT);
        CHECK(glGetError() == GL_NO_ERROR && eglSwapBuffers(d, s));
    }
    CHECK(queued == FRAMES);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroySurface(d, s) && eglDestroyContext(d, ctx) && eglTerminate(d));
    CHECK(!acquired && refs == 0 && canceled == 4);
    podish_wayland_close();
    for (int i = 0; i < SLOTS; ++i) {
        if (slots[i].retire >= 0)
            close(slots[i].retire);
        CHECK(!allocator->free(allocator, slots[i].handle));
    }
    CHECK(!allocator->common.close(&allocator->common));
    dlclose(gralloc);
    printf("PASS: real no-Vulkan gralloc + Bionic EGL ANativeWindow PGR1 producer, %d GPU frames, three reused slots, "
           "invalid layout/fd "
           "and cancel\n",
           queued);
    return 0;
}
