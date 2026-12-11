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
#include <time.h>
#include <unistd.h>

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL line %d: %s (EGL %x errno %d)\n", __LINE__, #x, eglGetError(), errno);               \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)
enum { WIDTH = 97, HEIGHT = 63, PITCH = 512, SLOTS = 3, FRAMES = 8 };
enum { RGBA = 1, RGBX = 2, BGRA = 5, ARGB = 0x34325241, ABGR = 0x34324241, XBGR = 0x34324258 };
static int visual;
static uint32_t fourcc;
struct slot {
    struct ANativeWindowBuffer buffer;
    native_handle_t* handle;
    int retire;
};
static struct slot slots[SLOTS];
static int next, queued, canceled, refs, format, usage, fail_once, invalid_fd = -1, original_fd;
static struct ANativeWindowBuffer* acquired;
static struct slot* last_queued;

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
        return value == visual ? 0 : -EINVAL;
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
    int ready = poll(&p, 1, 0);
    CHECK(ready == 0 || (ready == 1 && (p.revents & POLLIN) && !(p.revents & POLLERR)));
    if (ready == 0)
        puts("PASS: native-window producer handed an unsignaled acquire fence to Wayland");
    struct slot* s = find(b);
    CHECK(s->retire == -1);
    s->retire = podish_wayland_present_dmabuf(s->handle->data[0], WIDTH, HEIGHT, PITCH, 0, fourcc, fence);
    close(fence);
    CHECK(s->retire >= 0 && podish_wayland_test_roundtrip());
    ++queued;
    last_queued = s;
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
#define TEX_EXTERNAL 0x8d65
#define TEX_BINDING_EXTERNAL 0x8d67
#define SAMPLER_EXTERNAL 0x8d66
static GLuint make_shader(GLenum kind, const char* source) {
    GLuint shader = glCreateShader(kind);
    glShaderSource(shader, 1, &source, NULL);
    glCompileShader(shader);
    GLint ok = 0;
    glGetShaderiv(shader, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        char log[1024];
        glGetShaderInfoLog(shader, sizeof(log), NULL, log);
        fprintf(stderr, "%s\n", log);
    }
    CHECK(ok);
    return shader;
}
static GLuint sample_vbo;
static GLuint consumer_program(void) {
    const char* vert = "attribute vec2 p; varying vec2 uv; void main(){gl_Position=vec4(p,0.,1.);uv=(p+1.)*.5;}";
    const char* frag = "#extension GL_OES_EGL_image_external : require\n"
                       "precision mediump float; varying vec2 uv; uniform samplerExternalOES img;"
                       "void main(){gl_FragColor=texture2D(img,uv);}";
    GLuint v = make_shader(GL_VERTEX_SHADER, vert), f = make_shader(GL_FRAGMENT_SHADER, frag);
    GLuint p = glCreateProgram();
    glAttachShader(p, v);
    glAttachShader(p, f);
    glBindAttribLocation(p, 0, "p");
    glLinkProgram(p);
    GLint linked = 0;
    glGetProgramiv(p, GL_LINK_STATUS, &linked);
    CHECK(linked);
    GLenum type = 0;
    GLint n = 0;
    char name[32];
    glGetActiveUniform(p, 0, sizeof(name), NULL, &n, &type, name);
    CHECK(type == SAMPLER_EXTERNAL && n == 1 && !strcmp(name, "img"));
    glDeleteShader(v);
    glDeleteShader(f);
    const float verts[] = {-1, -1, 3, -1, -1, 3};
    glGenBuffers(1, &sample_vbo);
    glBindBuffer(GL_ARRAY_BUFFER, sample_vbo);
    glBufferData(GL_ARRAY_BUFFER, sizeof(verts), verts, GL_STATIC_DRAW);
    CHECK(glGetError() == GL_NO_ERROR);
    return p;
}
static void sample(GLuint prog, GLuint tex, int red, int bind) {
    glUseProgram(prog);
    if (bind)
        glBindTexture(TEX_EXTERNAL, tex);
    GLint binding = 0;
    glGetIntegerv(TEX_BINDING_EXTERNAL, &binding);
    CHECK((GLuint)binding == tex);
    glViewport(0, 0, WIDTH, HEIGHT);
    glClearColor(0, 0, 0, 0);
    glClear(GL_COLOR_BUFFER_BIT);
    glBindBuffer(GL_ARRAY_BUFFER, sample_vbo);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, 0);
    glEnableVertexAttribArray(0);
    // Repeated draws reuse the publication and native texture. No explicit
    // flush or readback between them: the bridge may coalesce retirement.
    // The final idle draw sequence also crosses the maximum batch size.
    struct timespec begin, end;
    CHECK(!clock_gettime(CLOCK_MONOTONIC, &begin));
    for (int i = 0; i < (bind ? 32 : 130); ++i)
        glDrawArrays(GL_TRIANGLES, 0, 3);
    if (!bind)
        usleep(5000); // an idle context must submit by the scheduler deadline
    CHECK(glGetError() == GL_NO_ERROR);
    unsigned char pixel[4] = {0};
    glReadPixels(WIDTH / 2, HEIGHT / 2, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    CHECK(!clock_gettime(CLOCK_MONOTONIC, &end));
    if (bind) {
        long long ns = (end.tv_sec - begin.tv_sec) * 1000000000ll + end.tv_nsec - begin.tv_nsec;
        printf("READER_TIMING_NS=%lld\n", ns);
    }
    CHECK(glGetError() == GL_NO_ERROR && pixel[0] == (red ? 255 : 0) && pixel[1] == 64 && pixel[2] == 128 &&
          pixel[3] == 255);
}
int main(void) {
    EGLDisplay d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(d && eglInitialize(d, NULL, NULL));
    const char* ext = eglQueryString(d, EGL_EXTENSIONS);
    int read = getenv("PODISH_TEST_READER") != NULL;
    CHECK(ext && !strstr(ext, "EGL_KHR_no_config_context"));
    CHECK(strstr(ext, "EGL_ANDROID_image_native_buffer")); // Native capability, not a test switch.
    EGLConfig config, rgba_config;
    EGLint n;
    const int opaque = getenv("PODISH_TEST_OPAQUE") != NULL;
    const EGLint attrs[] = {
        EGL_SURFACE_TYPE, EGL_WINDOW_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_ALPHA_SIZE, 8, EGL_NONE};
    CHECK(eglChooseConfig(d, attrs, &rgba_config, 1, &n) && n == 1);
    config = rgba_config;
    if (opaque) {
        EGLConfig matches[8];
        const EGLint exact[] = {EGL_SURFACE_TYPE,
                                EGL_WINDOW_BIT | EGL_PBUFFER_BIT,
                                EGL_RENDERABLE_TYPE,
                                0x40,
                                EGL_RED_SIZE,
                                8,
                                EGL_GREEN_SIZE,
                                8,
                                EGL_BLUE_SIZE,
                                8,
                                EGL_DEPTH_SIZE,
                                16,
                                EGL_ALPHA_SIZE,
                                0,
                                EGL_NONE};
        CHECK(eglChooseConfig(d, exact, matches, 8, &n));
        config = NULL;
        for (int i = 0; i < n; ++i) {
            EGLint alpha;
            CHECK(eglGetConfigAttrib(d, matches[i], EGL_ALPHA_SIZE, &alpha));
            if (alpha == 0)
                config = matches[i];
        }
        CHECK(config && config != rgba_config);
    }
    CHECK(eglGetConfigAttrib(d, config, EGL_NATIVE_VISUAL_ID, &visual) &&
          (opaque ? visual == RGBX : (visual == RGBA || visual == BGRA)));
    if (!opaque && getenv("PODISH_EXPECT_RGBA"))
        CHECK(visual == RGBA);
    fourcc = visual == RGBX ? XBGR : (visual == RGBA ? ABGR : ARGB);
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
        CHECK(!allocator->alloc(allocator, WIDTH, HEIGHT, visual, GRALLOC_USAGE_HW_RENDER | GRALLOC_USAGE_HW_TEXTURE,
                                &h, &stride));
        CHECK(h && h->version == sizeof(*h) && h->numFds == 1 && h->numInts == 8 && h->data[1] == 0x50475231 &&
              h->data[2] == WIDTH && h->data[3] == HEIGHT && h->data[4] == visual && stride == PITCH / 4 &&
              h->data[5] == stride && h->data[6] == PITCH && h->data[7] == 0 && h->data[8] == (int)size);
        struct slot* s = &slots[i];
        s->retire = -1;
        s->handle = (native_handle_t*)h; // malformed-metadata negative tests only
        s->buffer = (struct ANativeWindowBuffer){
            .common = {.magic = ANDROID_NATIVE_BUFFER_MAGIC, .version = sizeof(s->buffer)},
            .width = WIDTH,
            .height = HEIGHT,
            .stride = stride,
            .format = visual,
            .handle = h,
        };
    }
    for (int i = 0; i < 300 && !podish_wayland_ready(); ++i)
        usleep(10000);
    CHECK(podish_wayland_ready() && podish_wayland_has_dmabuf());
    const EGLint ctxattrs[] = {EGL_CONTEXT_CLIENT_VERSION, getenv("PODISH_TEST_ES3") ? 3 : 2, EGL_NONE};
    EGLContext ctx = eglCreateContext(d, config, EGL_NO_CONTEXT, ctxattrs);
    CHECK(ctx);
    EGLSurface s = eglCreateWindowSurface(d, config, &window, NULL);
    CHECK(s && refs == 1 && format == visual && usage);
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
    const char* extensions = (const char*)glGetString(GL_EXTENSIONS);
    CHECK(extensions && strstr(extensions, "GL_OES_rgb8_rgba8"));
    if (getenv("PODISH_TEST_ES3")) {
        const unsigned char* (*get_string_i)(GLenum, GLuint) =
            (const unsigned char* (*)(GLenum, GLuint))eglGetProcAddress("glGetStringi");
        GLint count = 0;
        glGetIntegerv(0x821d, &count); // GL_NUM_EXTENSIONS
        CHECK(get_string_i && count > 0 && glGetError() == GL_NO_ERROR);
        size_t offset = 0;
        for (GLint i = 0; i < count; ++i) {
            const char* name = (const char*)get_string_i(GL_EXTENSIONS, i);
            CHECK(name && (i == 0 || extensions[offset++] == ' '));
            size_t length = strlen(name);
            CHECK(!strncmp(extensions + offset, name, length));
            offset += length;
        }
        CHECK(extensions[offset] == '\0' && glGetError() == GL_NO_ERROR);
        puts("PASS: GLES3 indexed and joined native extension queries agree");
    }
    EGLContext consumer = EGL_NO_CONTEXT, shared_consumer = EGL_NO_CONTEXT;
    EGLSurface pbuffer = EGL_NO_SURFACE;
    GLuint prog = 0, textures[SLOTS][2] = {{0}};
    PFNEGLCREATEIMAGEKHRPROC create_image = (PFNEGLCREATEIMAGEKHRPROC)eglGetProcAddress("eglCreateImageKHR");
    PFNEGLDESTROYIMAGEKHRPROC destroy_image = (PFNEGLDESTROYIMAGEKHRPROC)eglGetProcAddress("eglDestroyImageKHR");
    void (*target_image)(GLenum, void*) = (void (*)(GLenum, void*))eglGetProcAddress("glEGLImageTargetTexture2DOES");
    if (read) {
        CHECK(create_image && destroy_image && target_image);
        // Sample actual external RGBX into an alpha-bearing framebuffer.
        // Reading from an opaque target alone could hide bad source alpha.
        consumer = eglCreateContext(d, rgba_config, EGL_NO_CONTEXT, ctxattrs);
        CHECK(consumer);
        shared_consumer = eglCreateContext(d, rgba_config, consumer, ctxattrs);
        CHECK(shared_consumer);
        const EGLint pa[] = {EGL_WIDTH, WIDTH, EGL_HEIGHT, HEIGHT, EGL_NONE};
        pbuffer = eglCreatePbufferSurface(d, rgba_config, pa);
        CHECK(pbuffer);
        CHECK(eglMakeCurrent(d, pbuffer, pbuffer, consumer));
        CHECK(strstr((const char*)glGetString(GL_EXTENSIONS), "GL_OES_EGL_image_external"));
        prog = consumer_program();
        CHECK(eglMakeCurrent(d, s, s, ctx));
    }
    for (int i = 0; i < FRAMES; ++i) {
        glViewport(0, 0, WIDTH, HEIGHT);
        glClearColor(i & 1 ? 1.0f : 0.0f, 0.25f, 0.5f, opaque ? .125f : 1.0f);
        glClear(GL_COLOR_BUFFER_BIT);
        if (opaque) {
            GLint alpha;
            GLubyte pixel[4];
            glGetIntegerv(GL_ALPHA_BITS, &alpha);
            glReadPixels(WIDTH / 2, HEIGHT / 2, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
            CHECK(alpha == 0 && pixel[0] == (i & 1 ? 255 : 0) && pixel[1] == 64 && pixel[2] == 128 && pixel[3] == 255);
        }
        CHECK(glGetError() == GL_NO_ERROR && eglSwapBuffers(d, s));
        if (read) {
            CHECK(eglMakeCurrent(d, pbuffer, pbuffer, consumer));
            int slot = (int)(last_queued - slots);
            if (!textures[slot][0]) {
                glGenTextures(2, textures[slot]);
                for (int j = 0; j < 2; ++j) {
                    // Independent public EGLImage tokens for the same
                    // allocation must still share one native refresh.
                    EGLImageKHR image = create_image(d, EGL_NO_CONTEXT, EGL_NATIVE_BUFFER_ANDROID,
                                                     (EGLClientBuffer)&last_queued->buffer, NULL);
                    CHECK(image != EGL_NO_IMAGE_KHR);
                    glBindTexture(TEX_EXTERNAL, textures[slot][j]);
                    target_image(TEX_EXTERNAL, image);
                    CHECK(glGetError() == GL_NO_ERROR);
                    CHECK(destroy_image(d, image));
                }
            }
            sample(prog, textures[slot][0], i & 1, 1);
            CHECK(eglMakeCurrent(d, pbuffer, pbuffer, shared_consumer));
            sample(prog, textures[slot][1], i & 1, 1);
            CHECK(eglMakeCurrent(d, s, s, ctx));
        }
    }
    CHECK(queued == FRAMES);
    if (opaque)
        puts("PASS: exact A=0 ES3 RGBX window alpha readback and eight PGR1 publications");
    if (read) {
        CHECK(eglMakeCurrent(d, pbuffer, pbuffer, consumer));
        for (int i = 0; i < SLOTS; ++i)
            glDeleteTextures(2, textures[i]);
        CHECK(glGetError() == GL_NO_ERROR);
        // A shared context can retain its binding after the owning name
        // is deleted from another context. Native pages remain live.
        CHECK(eglMakeCurrent(d, pbuffer, pbuffer, shared_consumer));
        sample(prog, textures[last_queued - slots][1], (FRAMES - 1) & 1, 0);
        glBindTexture(TEX_EXTERNAL, 0);
        glDeleteProgram(prog);
        glDeleteBuffers(1, &sample_vbo);
        CHECK(glGetError() == GL_NO_ERROR);
        CHECK(eglMakeCurrent(d, s, s, ctx));
        CHECK(eglDestroySurface(d, pbuffer) && eglDestroyContext(d, shared_consumer) && eglDestroyContext(d, consumer));
        puts("PASS: external EGLImage siblings, eight real publications and exact GPU samples");
    }
    CHECK(eglMakeCurrent(d, s, s, ctx)); // acquire an unqueued slot to exercise cancel on teardown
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
