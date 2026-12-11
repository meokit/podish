// Bionic fixture for writable native EGLImage/FBO publication. Real PGR1
// gralloc allocator and production HWC Wayland client, not a CPU relay.
#include "wayland.h"
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <GLES2/gl2.h>
#include <dlfcn.h>
#include <fcntl.h>
#include <hardware/gralloc.h>
#include <poll.h>
#include <pthread.h>
#include <signal.h>
#include <stdatomic.h>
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
            fprintf(stderr, "FAIL %d: %s EGL=%x GL=%x\n", __LINE__, #x, eglGetError(), glGetError());                  \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)
enum { WIDTH = 97, HEIGHT = 63, PITCH = 512, ABGR = 0x34324241 };
struct slot {
    buffer_handle_t handle;
    struct ANativeWindowBuffer buffer;
    GLuint texture, framebuffer;
    int retire;
};
static struct slot slots[2];
static EGLDisplay d;
static EGLSurface pbuffer;
static EGLContext context;
static atomic_int started, completed;
static volatile sig_atomic_t signal_received;
static void on_signal(int sig) {
    (void)sig;
    signal_received = 1;
}
typedef void* Sync;
static Sync (*create_sync)(EGLDisplay, EGLenum, const EGLint*);
static EGLBoolean (*destroy_sync)(EGLDisplay, Sync);
static EGLint (*wait_sync)(EGLDisplay, Sync, EGLint, uint64_t);
static EGLBoolean (*query_sync)(EGLDisplay, Sync, EGLint, EGLint*);
static EGLint (*dup_fence)(EGLDisplay, Sync);
enum {
    FENCE_KHR = 0x30f9,
    FENCE_ANDROID = 0x3144,
    FENCE_FD = 0x3145,
    FENCE_CONDITION = 0x30f8,
    FENCE_STATUS = 0x30f1,
    FENCE_SIGNALED = 0x30f2,
    FENCE_NATIVE_SIGNALED = 0x3146,
    FENCE_SATISFIED = 0x30f6,
    FENCE_TIMEOUT = 0x30f5
};
static void create_completed_fence(int native) {
    Sync sync = create_sync(d, native ? FENCE_ANDROID : FENCE_KHR, NULL);
    CHECK(sync);
    EGLint immediate = wait_sync(d, sync, 0, 0);
    CHECK(immediate == FENCE_TIMEOUT || immediate == FENCE_SATISFIED);
    if (immediate == FENCE_TIMEOUT)
        puts("PASS: GPU submission returned an unsignaled fence");
    CHECK(wait_sync(d, sync, 0, 1000000000ull) == FENCE_SATISFIED);
    EGLint status = 0;
    CHECK(query_sync(d, sync, FENCE_STATUS, &status) && status == FENCE_SIGNALED);
    if (native) {
        int fd = dup_fence(d, sync);
        CHECK(fd >= 0);
        struct pollfd p = {.fd = fd, .events = POLLIN};
        CHECK(poll(&p, 1, 0) == 1 && (p.revents & POLLIN));
        CHECK(destroy_sync(d, sync));
        CHECK(poll(&p, 1, 0) == 1 && (p.revents & POLLIN)); // dup has independent ownership
        close(fd);
    } else
        CHECK(destroy_sync(d, sync));
}
static void imported_fence_test(void) {
    int gpu = open("/dev/podish-gpu", O_RDWR | O_CLOEXEC), fd = -1;
    CHECK(gpu >= 0 && ioctl(gpu, _IOR(0xb7, 1, int32_t), &fd) == 0 && fd >= 0);
    int signal = fcntl(fd, F_DUPFD_CLOEXEC, 0);
    CHECK(signal >= 0);
    EGLint attrs[] = {FENCE_FD, fd, EGL_NONE};
    Sync sync = create_sync(d, FENCE_ANDROID, attrs);
    EGLint condition = 0;
    CHECK(sync && query_sync(d, sync, FENCE_CONDITION, &condition) && condition == FENCE_NATIVE_SIGNALED);
    CHECK(wait_sync(d, sync, 0, 0) == FENCE_TIMEOUT);
    CHECK(ioctl(gpu, _IOW(0xb7, 2, int32_t), &signal) == 0);
    CHECK(wait_sync(d, sync, 0, 100000000) == FENCE_SATISFIED);
    CHECK(destroy_sync(d, sync));
    CHECK(fcntl(fd, F_GETFD) < 0);
    close(signal);
    close(gpu);
    puts("PASS: actual typed native fence timeout, signaling and fd ownership");
}

static void draw(struct slot* s, float r, float g, float b) {
    glBindFramebuffer(GL_FRAMEBUFFER, s->framebuffer);
    glViewport(0, 0, WIDTH, HEIGHT);
    glClearColor(r, g, b, 1);
    glClear(GL_COLOR_BUFFER_BIT);
    CHECK(glGetError() == GL_NO_ERROR);
    // Publication must be tied to the actual dirty source, not whichever
    // framebuffer happens to be current when the app flushes.
    glBindFramebuffer(GL_FRAMEBUFFER, 0);
}
static void* writer(void* unused) {
    (void)unused;
    CHECK(eglMakeCurrent(d, pbuffer, pbuffer, context));
    draw(&slots[0], 0, 0, 1);
    atomic_store(&started, 1);
    glFinish(); // suspend only this guest thread until the FBO publication retires
    CHECK(glGetError() == GL_NO_ERROR);
    atomic_store(&completed, 1);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    return NULL;
}
static void present(struct slot* s) {
    int retire = podish_wayland_present_dmabuf(s->handle->data[0], WIDTH, HEIGHT, PITCH, 0, ABGR, -1);
    CHECK(retire >= 0 && podish_wayland_test_roundtrip());
    if (s->retire >= 0)
        close(s->retire);
    s->retire = retire;
    usleep(100000);
}
static void verify(gralloc_module_t* module, struct slot* s, unsigned char r, unsigned char g, unsigned char b) {
    // Diagnostic read-only mapper after actual native copy completion.
    // Presentation itself passes the fd/fence; it never uses these bytes.
    void* data = NULL;
    CHECK(!module->lock(module, s->handle, GRALLOC_USAGE_SW_READ_OFTEN, 0, 0, WIDTH, HEIGHT, &data) && data);
    const unsigned char* pixel = (const unsigned char*)data + 31 * PITCH + 48 * 4;
    CHECK(pixel[0] == r && pixel[1] == g && pixel[2] == b && pixel[3] == 255);
    CHECK(!module->unlock(module, s->handle));
}
int main(void) {
    setvbuf(stdout, NULL, _IONBF, 0);
    void* gralloc = dlopen("/vendor/lib64/hw/gralloc.podish.so", RTLD_NOW);
    CHECK(gralloc);
    gralloc_module_t* module = dlsym(gralloc, "HMI");
    alloc_device_t* allocator = NULL;
    CHECK(module && !module->common.methods->open(&module->common, GRALLOC_HARDWARE_GPU0, (hw_device_t**)&allocator));
    for (int i = 0; i < 2; ++i) {
        int stride = 0;
        struct slot* s = &slots[i];
        CHECK(!allocator->alloc(allocator, WIDTH, HEIGHT, 1,
                                GRALLOC_USAGE_HW_RENDER | GRALLOC_USAGE_HW_TEXTURE | GRALLOC_USAGE_SW_READ_OFTEN,
                                &s->handle, &stride));
        CHECK(s->handle && stride == PITCH / 4 && s->handle->data[1] == 0x50475231);
        CHECK(!module->registerBuffer(module, s->handle));
        s->buffer =
            (struct ANativeWindowBuffer){.common = {.magic = ANDROID_NATIVE_BUFFER_MAGIC, .version = sizeof(s->buffer)},
                                         .width = WIDTH,
                                         .height = HEIGHT,
                                         .stride = stride,
                                         .format = 1,
                                         .handle = s->handle};
        s->retire = -1;
    }
    d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(d && eglInitialize(d, NULL, NULL));
    EGLConfig cfg;
    EGLint n;
    const int es3 = getenv("PODISH_TEST_ES3") != NULL;
    const EGLint ca[] = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE,
                         es3 ? EGL_OPENGL_ES3_BIT : EGL_OPENGL_ES2_BIT, EGL_NONE};
    CHECK(eglChooseConfig(d, ca, &cfg, 1, &n) && n == 1);
    const EGLint pa[] = {EGL_WIDTH, WIDTH, EGL_HEIGHT, HEIGHT, EGL_NONE};
    pbuffer = eglCreatePbufferSurface(d, cfg, pa);
    CHECK(pbuffer);
    const EGLint ctx[] = {EGL_CONTEXT_CLIENT_VERSION, es3 ? 3 : 2, EGL_NONE};
    context = eglCreateContext(d, cfg, EGL_NO_CONTEXT, ctx);
    CHECK(context && eglMakeCurrent(d, pbuffer, pbuffer, context));
    if (es3) {
        CHECK(strstr((const char*)glGetString(GL_VERSION), "OpenGL ES 3.0"));
        puts("PASS: GLES3 writable PGR1 context");
    }
    // Skia wraps the default RGBA8 Android window as a render target.
    // GLES2 needs the OES_rgb8_rgba8 capability, not just a working RGBA
    // texture. Check both actual renderbuffer formats before probing PGR1.
    GLuint cap_fbo = 0, cap_rb = 0;
    glGenFramebuffers(1, &cap_fbo);
    glGenRenderbuffers(1, &cap_rb);
    glBindFramebuffer(GL_FRAMEBUFFER, cap_fbo);
    glBindRenderbuffer(GL_RENDERBUFFER, cap_rb);
    const GLenum formats[] = {0x8058, 0x8051}; // RGBA8_OES, RGB8_OES
    for (unsigned int i = 0; i < sizeof(formats) / sizeof(formats[0]); ++i) {
        glRenderbufferStorage(GL_RENDERBUFFER, formats[i], 4, 4);
        glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, cap_rb);
        CHECK(glGetError() == GL_NO_ERROR && glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
        glClearColor(1, 0, 0, 1);
        glClear(GL_COLOR_BUFFER_BIT);
        unsigned char rendered[4] = {0};
        glReadPixels(0, 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, rendered);
        CHECK(glGetError() == GL_NO_ERROR && rendered[0] == 255 && rendered[1] == 0 && rendered[2] == 0 &&
              rendered[3] == 255);
    }
    CHECK(strstr((const char*)glGetString(GL_EXTENSIONS), "GL_OES_rgb8_rgba8"));
    glBindFramebuffer(GL_FRAMEBUFFER, 0);
    glDeleteRenderbuffers(1, &cap_rb);
    glDeleteFramebuffers(1, &cap_fbo);
    puts("PASS: native OES_rgb8_rgba8 capability and both actual renderbuffer formats");
    PFNEGLCREATEIMAGEKHRPROC create = (PFNEGLCREATEIMAGEKHRPROC)eglGetProcAddress("eglCreateImageKHR");
    PFNEGLDESTROYIMAGEKHRPROC destroy = (PFNEGLDESTROYIMAGEKHRPROC)eglGetProcAddress("eglDestroyImageKHR");
    void (*bindimage)(GLenum, void*) = (void (*)(GLenum, void*))eglGetProcAddress("glEGLImageTargetTexture2DOES");
    CHECK(create && destroy && bindimage);
    create_sync = (Sync (*)(EGLDisplay, EGLenum, const EGLint*))eglGetProcAddress("eglCreateSyncKHR");
    destroy_sync = (EGLBoolean (*)(EGLDisplay, Sync))eglGetProcAddress("eglDestroySyncKHR");
    wait_sync = (EGLint (*)(EGLDisplay, Sync, EGLint, uint64_t))eglGetProcAddress("eglClientWaitSyncKHR");
    query_sync = (EGLBoolean (*)(EGLDisplay, Sync, EGLint, EGLint*))eglGetProcAddress("eglGetSyncAttribKHR");
    dup_fence = (EGLint (*)(EGLDisplay, Sync))eglGetProcAddress("eglDupNativeFenceFDANDROID");
    CHECK(create_sync && destroy_sync && wait_sync && query_sync && dup_fence);
    CHECK(strstr(eglQueryString(d, EGL_EXTENSIONS), "EGL_ANDROID_native_fence_sync"));
    imported_fence_test();
    create_completed_fence(1); // ordinary queue completion, no dirty image
    for (int i = 0; i < 2; ++i) {
        struct slot* s = &slots[i];
        EGLImageKHR image = create(d, EGL_NO_CONTEXT, EGL_NATIVE_BUFFER_ANDROID, (EGLClientBuffer)&s->buffer, NULL);
        CHECK(image != EGL_NO_IMAGE_KHR);
        GLuint original = 0;
        glGenTextures(1, &original);
        glBindTexture(GL_TEXTURE_2D, original);
        bindimage(GL_TEXTURE_2D, image);
        CHECK(glGetError() == GL_NO_ERROR);
        glGenTextures(1, &s->texture);
        glBindTexture(GL_TEXTURE_2D, s->texture);
        bindimage(GL_TEXTURE_2D, image);
        CHECK(glGetError() == GL_NO_ERROR);
        glDeleteTextures(1, &original);
        glGenFramebuffers(1, &s->framebuffer);
        glBindFramebuffer(GL_FRAMEBUFFER, s->framebuffer);
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, s->texture, 0);
        CHECK(glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE && glGetError() == GL_NO_ERROR);
        if (i == 0) {
            // SurfaceFlinger orphans the FBO sibling after each present.
            // Redefining the same attached texture must detach its backing
            // association, then rebinding the cached EGLImage restores it.
            glTexImage2D(GL_TEXTURE_2D, 0, GL_RGB, 1, 1, 0, GL_RGB, GL_UNSIGNED_BYTE, NULL);
            CHECK(glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE && glGetError() == GL_NO_ERROR);
            glClear(GL_COLOR_BUFFER_BIT);
            glFinish();
            CHECK(glGetError() == GL_NO_ERROR);
            bindimage(GL_TEXTURE_2D, image);
            CHECK(glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE && glGetError() == GL_NO_ERROR);
        }
        CHECK(destroy(d, image));
    }
    // Android HardwareBitmapUploader uses a full RGBA8 TexSubImage2D
    // on an imported EGLImage, then fences the publication. Partial writes
    // remain outside the full-overwrite contract.
    unsigned char pixels[WIDTH * HEIGHT * 4];
    for (int i = 0; i < WIDTH * HEIGHT; ++i) {
        pixels[i * 4] = i < WIDTH ? 19 : 91;
        pixels[i * 4 + 1] = 47;
        pixels[i * 4 + 2] = i < WIDTH ? 229 : 173;
        pixels[i * 4 + 3] = 255;
    }
    glBindTexture(GL_TEXTURE_2D, slots[0].texture);
    glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, WIDTH - 1, HEIGHT, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    CHECK(glGetError() == GL_INVALID_OPERATION);
    glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, WIDTH, HEIGHT, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    CHECK(glGetError() == GL_NO_ERROR);
    create_completed_fence(0);
    glBindFramebuffer(GL_FRAMEBUFFER, slots[0].framebuffer);
    unsigned char uploaded[4] = {0};
    glReadPixels(0, 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, uploaded);
    CHECK(glGetError() == GL_NO_ERROR && !memcmp(uploaded, pixels, 4));
    verify(module, &slots[0], 91, 47, 173);
    void* uploaded_backing = NULL;
    CHECK(!module->lock(module, slots[0].handle, GRALLOC_USAGE_SW_READ_OFTEN, 0, 0, WIDTH, HEIGHT, &uploaded_backing));
    // EGLImage is an alias of the native buffer: texture row zero is buffer
    // row zero. Do not apply the separate EGL-window scanout conversion.
    CHECK(!memcmp(uploaded_backing, pixels, 4));
    CHECK(!memcmp((unsigned char*)uploaded_backing + (HEIGHT - 1) * PITCH, pixels + (HEIGHT - 1) * WIDTH * 4, 4));
    CHECK(!module->unlock(module, slots[0].handle));
    puts("PASS: full EGLImage texture upload, GPU fence, actual texture and asymmetric backing pixels");
    draw(&slots[0], 1, 0, 0);
    glFlush(); // async FBO publication, followed by a fence covering that publication
    create_completed_fence(1);
    CHECK(glGetError() == GL_NO_ERROR);
    verify(module, &slots[0], 255, 0, 0);
    draw(&slots[1], 0, 1, 0);
    create_completed_fence(0);
    CHECK(glGetError() == GL_NO_ERROR);
    verify(module, &slots[1], 0, 255, 0);
    for (int i = 0; i < 300 && !podish_wayland_ready(); ++i)
        usleep(10000);
    CHECK(podish_wayland_ready() && podish_wayland_has_dmabuf());
    present(&slots[0]);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    struct sigaction action = {.sa_handler = on_signal};
    sigemptyset(&action.sa_mask);
    CHECK(!sigaction(SIGUSR1, &action, NULL));
    pthread_t thread;
    CHECK(!pthread_create(&thread, NULL, writer, NULL));
    for (int i = 0; i < 300 && !atomic_load(&started); ++i)
        usleep(10000);
    CHECK(atomic_load(&started));
    usleep(100000);
    CHECK(!atomic_load(&completed));
    // An ordinary signal must not manufacture GPU completion or interrupt
    // glFinish's void return. The separate guest thread remains runnable.
    CHECK(!pthread_kill(thread, SIGUSR1));
    usleep(100000);
    CHECK(!atomic_load(&completed));
    // A distinct guest context can issue and finish its own GPU commands
    // while the original context waits on the compositor's read lease.
    EGLSurface peer_surface = eglCreatePbufferSurface(d, cfg, pa);
    EGLContext peer = eglCreateContext(d, cfg, EGL_NO_CONTEXT, ctx);
    CHECK(peer_surface && peer && eglMakeCurrent(d, peer_surface, peer_surface, peer));
    glClearColor(0, 1, 0, 1);
    glClear(GL_COLOR_BUFFER_BIT);
    glFinish();
    unsigned char peer_pixel[4] = {0};
    glReadPixels(0, 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, peer_pixel);
    CHECK(glGetError() == GL_NO_ERROR && peer_pixel[1] == 255);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroyContext(d, peer) && eglDestroySurface(d, peer_surface));
    CHECK(!atomic_load(&completed));
    // The actual persistent compositor read of slot 0 blocks the writer.
    // Commit an already published slot 1 from this separate guest thread.
    present(&slots[1]);
    CHECK(!pthread_join(thread, NULL) && atomic_load(&completed));
    CHECK(signal_received);
    puts("PASS: glFinish suspended only its guest thread; SIGUSR1 did not finish the GPU wait");
    verify(module, &slots[0], 0, 0, 255);
    present(&slots[0]);
    CHECK(eglMakeCurrent(d, pbuffer, pbuffer, context));
    for (int i = 0; i < 2; ++i) {
        glDeleteFramebuffers(1, &slots[i].framebuffer);
        glDeleteTextures(1, &slots[i].texture);
    }
    CHECK(glGetError() == GL_NO_ERROR);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroyContext(d, context) && eglDestroySurface(d, pbuffer) && eglTerminate(d));
    podish_wayland_close();
    for (int i = 0; i < 2; ++i) {
        if (slots[i].retire >= 0)
            close(slots[i].retire);
        CHECK(!module->unregisterBuffer(module, slots[i].handle));
        CHECK(!allocator->free(allocator, slots[i].handle));
    }
    CHECK(!allocator->common.close(&allocator->common));
    dlclose(gralloc);
    puts("PASS: writable EGLImage FBO output, real pixels, blocked reader retirement and three GPU compositions");
    return 0;
}
