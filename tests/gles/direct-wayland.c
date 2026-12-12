/* Real i386 Wayland EGL client. Only the test describes the small xdg-shell
 * v1 subset it uses; production EGL callbacks use libwayland. */
#include <EGL/egl.h>
#define EGL_PLATFORM_WAYLAND_EXT 0x31D8
#include "../../graphics/guest/transport.h"
#include <GLES2/gl2.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#include <wayland-client.h>
#include <wayland-egl.h>

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL %d: %s (EGL 0x%x GL 0x%x)\n", __LINE__, #x, eglGetError(), glGetError());            \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)

static const struct wl_interface xdg_surface, xdg_toplevel;
static const struct wl_interface* surface_types[] = {&xdg_surface, &wl_surface_interface};
static const struct wl_interface* toplevel_types[] = {&xdg_toplevel};
static const struct wl_message wm_req[] = {{"destroy", "", NULL},
                                           {"create_positioner", "n", NULL},
                                           {"get_xdg_surface", "no", surface_types},
                                           {"pong", "u", NULL}};
static const struct wl_message wm_evt[] = {{"ping", "u", NULL}};
static const struct wl_interface xdg_wm = {"xdg_wm_base", 1, 4, wm_req, 1, wm_evt};
static const struct wl_message surface_req[] = {{"destroy", "", NULL},
                                                {"get_toplevel", "n", toplevel_types},
                                                {"get_popup", "n?oo", NULL},
                                                {"set_window_geometry", "iiii", NULL},
                                                {"ack_configure", "u", NULL}};
static const struct wl_message surface_evt[] = {{"configure", "u", NULL}};
static const struct wl_interface xdg_surface = {"xdg_surface", 1, 5, surface_req, 1, surface_evt};
static const struct wl_message top_req[] = {
    {"destroy", "", NULL}, {"set_parent", "?o", NULL}, {"set_title", "s", NULL}, {"set_app_id", "s", NULL}};
static const struct wl_message top_evt[] = {{"configure", "iia", NULL}, {"close", "", NULL}};
static const struct wl_interface xdg_toplevel = {"xdg_toplevel", 1, 4, top_req, 2, top_evt};

static struct wl_compositor* compositor;
static struct wl_proxy* wm;
static int configured, closed;
static void global(void* data, struct wl_registry* r, uint32_t name, const char* interface, uint32_t version) {
    (void)data;
    if (!strcmp(interface, "wl_compositor"))
        compositor = wl_registry_bind(r, name, &wl_compositor_interface, version < 4 ? version : 4);
    else if (!strcmp(interface, "xdg_wm_base"))
        wm = wl_registry_bind(r, name, &xdg_wm, 1);
}
static void removed(void* data, struct wl_registry* r, uint32_t name) {
    (void)data;
    (void)r;
    (void)name;
}
static const struct wl_registry_listener registry_listener = {global, removed};
static void ping(void* data, struct wl_proxy* p, uint32_t serial) {
    (void)data;
    wl_proxy_marshal_flags(p, 3, NULL, 1, 0, serial);
}
static void configure(void* data, struct wl_proxy* p, uint32_t serial) {
    (void)data;
    wl_proxy_marshal_flags(p, 4, NULL, 1, 0, serial);
    configured = 1;
}
static void top_configure(void* data, struct wl_proxy* p, int32_t w, int32_t h, struct wl_array* states) {
    (void)data;
    (void)p;
    (void)w;
    (void)h;
    (void)states;
}
static void top_close(void* data, struct wl_proxy* p) {
    (void)data;
    (void)p;
    closed = 1;
}
static void (*wm_listener[])(void) = {(void (*)(void))ping};
static void (*surf_listener[])(void) = {(void (*)(void))configure};
static void (*top_listener[])(void) = {(void (*)(void))top_configure, (void (*)(void))top_close};

struct retire_args {
    struct wl_display* display;
    struct wl_surface* surface;
    int result;
};

static void* detach_later(void* opaque) {
    struct retire_args* args = opaque;
    usleep(200000);
    wl_surface_attach(args->surface, NULL, 0, 0);
    wl_surface_commit(args->surface);
    args->result = wl_display_roundtrip(args->display);
    return NULL;
}

static uint64_t open_fds(void) {
    uint64_t mask = 0;
    for (int fd = 0; fd < 64; ++fd)
        if (fcntl(fd, F_GETFD) >= 0)
            mask |= UINT64_C(1) << fd;
    return mask;
}

static int find_new_slot(uint64_t before) {
    int found = -1;
    for (int fd = 0; fd < 64; ++fd) {
        struct stat st;
        if (!(before & (UINT64_C(1) << fd)) && fstat(fd, &st) == 0 && st.st_size >= 64 * 64 * 4) {
            if (found >= 0)
                return -1;
            found = fd;
        }
    }
    return found;
}

static int await_checkpoint_restore(void) {
    const char* path = "/sys/podish/checkpoint";
    int control = open(path, O_RDWR | O_CLOEXEC);
    if (control < 0)
        return 0;
    int restored = 0;
    if (write(control, "1\n", 2) == 2) {
        for (int attempt = 0; attempt < 300; ++attempt) {
            char status[16];
            if (lseek(control, 0, SEEK_SET) != 0)
                break;
            ssize_t size = read(control, status, sizeof(status));
            if (size == 5 && !memcmp(status, "idle\n", 5)) {
                restored = 1;
                break;
            }
            if (size != 8 || memcmp(status, "pending\n", 8))
                break;
            const struct timespec delay = {.tv_nsec = 10000000};
            if (clock_nanosleep(CLOCK_MONOTONIC, 0, &delay, NULL) != 0)
                break;
        }
    }
    close(control);
    return restored;
}

int main(void) {
    const int checkpoint = getenv("PODISH_TEST_WAYLAND_CHECKPOINT") != NULL;
    /* GL-only container: the common allocator is present, not old transport
     * devices or an independently selected guest Vulkan driver. */
    if (!checkpoint)
        CHECK(access("/dev/podish-gpu", F_OK) == 0);
    CHECK(access("/dev/dri/renderD129", F_OK) != 0);
    CHECK(access("/dev/podish-vulkan", F_OK) != 0);
    CHECK(access("/dev/podish-vulkan-direct", F_OK) != 0);
    struct wl_display* display = wl_display_connect(NULL);
    CHECK(display);
    struct wl_registry* registry = wl_display_get_registry(display);
    wl_registry_add_listener(registry, &registry_listener, NULL);
    CHECK(wl_display_roundtrip(display) >= 0 && compositor && wm);
    wl_proxy_add_listener(wm, wm_listener, NULL);
    struct wl_surface* surface = wl_compositor_create_surface(compositor);
    CHECK(surface);
    struct wl_proxy* xs = wl_proxy_marshal_flags(wm, 2, &xdg_surface, 1, 0, NULL, surface);
    CHECK(xs);
    wl_proxy_add_listener(xs, surf_listener, NULL);
    struct wl_proxy* top = wl_proxy_marshal_flags(xs, 1, &xdg_toplevel, 1, 0, NULL);
    CHECK(top);
    wl_proxy_add_listener(top, top_listener, NULL);
    wl_proxy_marshal_flags(top, 2, NULL, 1, 0, "Direct Host GLES");
    wl_surface_commit(surface);
    while (!configured)
        CHECK(wl_display_dispatch(display) >= 0);

    EGLDisplay d = eglGetPlatformDisplay(EGL_PLATFORM_WAYLAND_EXT, display, NULL);
    CHECK(d != EGL_NO_DISPLAY && eglInitialize(d, NULL, NULL));
    const char* requested = getenv("PODISH_TEST_GLES_VERSION");
    EGLint version = requested && !strcmp(requested, "3") ? 3 : 2;
    EGLint attrs[] = {EGL_SURFACE_TYPE, EGL_WINDOW_BIT, EGL_RENDERABLE_TYPE,
                      version == 3 ? 0x40 /* EGL_OPENGL_ES3_BIT */ : EGL_OPENGL_ES2_BIT, EGL_NONE};
    EGLConfig config;
    EGLint n;
    CHECK(eglChooseConfig(d, attrs, &config, 1, &n) && n == 1);
    EGLint context_attrs[] = {EGL_CONTEXT_CLIENT_VERSION, version, EGL_NONE};
    EGLContext context = eglCreateContext(d, config, EGL_NO_CONTEXT, context_attrs);
    CHECK(context != EGL_NO_CONTEXT);
    struct wl_egl_window* window = wl_egl_window_create(surface, 64, 64);
    CHECK(window);
    EGLSurface s = eglCreateWindowSurface(d, config, (EGLNativeWindowType)window, NULL);
    CHECK(s != EGL_NO_SURFACE && eglMakeCurrent(d, s, s, context));
    const char* renderer = (const char*)glGetString(GL_RENDERER);
    const char* expected = getenv("PODISH_EXPECT_RENDERER");
    CHECK(renderer && (!expected || strstr(renderer, expected)));
    printf("Wayland renderer: %s\n", renderer);
    if (version == 3) {
        CHECK(strstr((const char*)glGetString(GL_VERSION), "OpenGL ES 3."));
        void (*gen)(GLsizei, GLuint*) = (void (*)(GLsizei, GLuint*))eglGetProcAddress("glGenVertexArrays");
        void (*del)(GLsizei, const GLuint*) =
            (void (*)(GLsizei, const GLuint*))eglGetProcAddress("glDeleteVertexArrays");
        CHECK(gen && del);
        GLuint vao = 0;
        gen(1, &vao);
        CHECK(vao != 0);
        del(1, &vao);
        CHECK(glGetError() == GL_NO_ERROR);
    }
    if (!checkpoint) {
        const int invalid_fd = open("/dev/null", O_RDWR);
        CHECK(invalid_fd >= 0);
        // Typed backing validation and pitch validation must fail without
        // creating an import or returning a signaled acquire descriptor.
        CHECK(pg_gl(PG_PRESENT_WAYLAND_GPU, pg_ptr(s), (uint32_t)invalid_fd, 256) == -EGL_BAD_PARAMETER);
        CHECK(pg_gl(PG_PRESENT_WAYLAND_GPU, pg_ptr(s), (uint32_t)-1, 1) == -EGL_BAD_PARAMETER);
        CHECK(pg_gl(PG_FRAME, pg_ptr(s), 0, 0) == -EGL_BAD_MATCH);
        close(invalid_fd);
    }
    const char* epoch_test = getenv("PODISH_TEST_GPU_EPOCH");
    uint64_t original_fds = epoch_test ? open_fds() : 0;
    const int frame_count = epoch_test ? 1 : checkpoint ? 3 : 8;
    for (int i = 0; i < frame_count; ++i) {
        int width = i < 4 ? 64 : 96;
        int height = 64;
        if (i == 4) {
            EGLint actual_width;
            wl_egl_window_resize(window, width, height, 0, 0);
            CHECK(eglQuerySurface(d, s, EGL_WIDTH, &actual_width) && actual_width == width);
        }
        glViewport(0, 0, width, height);
        glClearColor(0, 1, 0, 1);
        glClear(GL_COLOR_BUFFER_BIT);
        glEnable(GL_SCISSOR_TEST);
        glScissor(0, 0, width, height / 2);
        glClearColor(i & 1 ? 1 : 0, 0, i & 1 ? 0 : 1, 1);
        glClear(GL_COLOR_BUFFER_BIT);
        glDisable(GL_SCISSOR_TEST);
        CHECK(glGetError() == GL_NO_ERROR);
        CHECK(eglSwapBuffers(d, s) && wl_display_roundtrip(display) >= 0 && !closed && glGetError() == GL_NO_ERROR);
        printf("Submitted frame %d (%dx%d)\n", i + 1, width, height);
        usleep(30000);
    }
    if (checkpoint) {
        CHECK(await_checkpoint_restore());
        CHECK(!eglSwapBuffers(d, s) && eglGetError() == EGL_CONTEXT_LOST);
        CHECK(wl_display_roundtrip(display) >= 0 && !closed);
        CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
        CHECK(eglDestroySurface(d, s) && eglDestroyContext(d, context));
        context = eglCreateContext(d, config, EGL_NO_CONTEXT, context_attrs);
        s = eglCreateWindowSurface(d, config, (EGLNativeWindowType)window, NULL);
        CHECK(context != EGL_NO_CONTEXT && s != EGL_NO_SURFACE && eglMakeCurrent(d, s, s, context));
        for (int i = 0; i < 3; i++) {
            glClearColor(1, 0, 1, 1);
            glClear(GL_COLOR_BUFFER_BIT);
            CHECK(glGetError() == GL_NO_ERROR);
            CHECK(eglSwapBuffers(d, s) && wl_display_roundtrip(display) >= 0 && !closed);
            usleep(50000);
        }
        puts("PASS: Wayland EGL_CONTEXT_LOST and new window surface on the original connection");
    }
    if (epoch_test) {
        // Deliberately omit the usual wl_buffer.release gate in this test.
        // Host arbitration must block this raw request while the compositor
        // still holds an accepted reader for the original frame.
        int slot = find_new_slot(original_fds);
        CHECK(slot >= 0);
        struct retire_args retire = {display, surface, -1};
        pthread_t thread;
        int fence;
        if (!strcmp(epoch_test, "wait")) {
            CHECK(pthread_create(&thread, NULL, detach_later, &retire) == 0);
            fence = pg_gl(PG_PRESENT_WAYLAND_GPU, pg_ptr(s), (uint32_t)slot, 256);
            CHECK(pthread_join(thread, NULL) == 0 && retire.result >= 0);
        } else {
            CHECK(!strcmp(epoch_test, "cancel"));
            CHECK(pg_gl(PG_PRESENT_WAYLAND_GPU, pg_ptr(s), (uint32_t)slot, 256) == -EGL_BAD_ACCESS);
            // The canceled reservation must not poison the cached import.
            // Retire the previous reader from a different guest thread.
            CHECK(pthread_create(&thread, NULL, detach_later, &retire) == 0);
            fence = pg_gl(PG_PRESENT_WAYLAND_GPU, pg_ptr(s), (uint32_t)slot, 256);
            CHECK(pthread_join(thread, NULL) == 0 && retire.result >= 0);
        }
        CHECK(fence >= 0);
        close(fence);
        printf("PASS: shared GPU epoch %s and reacquisition\n", epoch_test);
    }
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroySurface(d, s) && eglDestroyContext(d, context) && eglTerminate(d));
    wl_egl_window_destroy(window);
    wl_proxy_marshal_flags(top, 0, NULL, 1, WL_MARSHAL_FLAG_DESTROY);
    wl_proxy_marshal_flags(xs, 0, NULL, 1, WL_MARSHAL_FLAG_DESTROY);
    wl_surface_destroy(surface);
    wl_proxy_marshal_flags(wm, 0, NULL, 1, WL_MARSHAL_FLAG_DESTROY);
    wl_registry_destroy(registry);
    wl_compositor_destroy(compositor);
    CHECK(wl_display_roundtrip(display) >= 0);
    wl_display_disconnect(display);
    if (!epoch_test && !checkpoint)
        puts("PASS: real Wayland GLES window, eight frames and resize");
    return 0;
}
