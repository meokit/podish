// Run inside the actual Android 13 service graph. Public stock EGL/GLES
// loader + AImageReader/BufferQueue, actual HIDL gralloc/mapper and Wayland
// explicit-sync client. No synthetic ANativeWindow callbacks.
#include "wayland.h"
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <GLES2/gl2.h>
#include <GLES2/gl2ext.h>
#include <android/hardware_buffer.h>
#include <android/native_window.h>
#include <dlfcn.h>
#include <media/NdkImage.h>
#include <media/NdkImageReader.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL line %d: %s EGL=%x GL=%x\n", __LINE__, #x, eglGetError(), glGetError());             \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
enum { WIDTH = 97, HEIGHT = 63, FRAMES = 6, ABGR = 0x34324241 };
struct pgr1 {
    int version, numFds, numInts, data[9];
};

static GLuint shader(GLenum kind, const char* source) {
    GLuint s = glCreateShader(kind);
    glShaderSource(s, 1, &source, NULL);
    glCompileShader(s);
    GLint ok = 0;
    glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        char log[2048];
        glGetShaderInfoLog(s, sizeof(log), NULL, log);
        fprintf(stderr, "shader error: %s\n", log);
        return 0;
    }
    return s;
}

int main(void) {
    setvbuf(stdout, NULL, _IONBF, 0);
    AImageReader* reader = NULL;
    ANativeWindow* window = NULL;
    CHECK(AImageReader_newWithUsage(WIDTH, HEIGHT, AIMAGE_FORMAT_RGBA_8888, AHARDWAREBUFFER_USAGE_GPU_SAMPLED_IMAGE, 3,
                                    &reader) == AMEDIA_OK &&
          reader);
    CHECK(AImageReader_getWindow(reader, &window) == AMEDIA_OK && window);
    puts("PASS: actual AImageReader native window");
    EGLDisplay d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(d && eglInitialize(d, NULL, NULL));
    EGLConfig cfg = NULL;
    EGLint count = 0, visual = 0;
    const EGLint cfgattrs[] = {EGL_SURFACE_TYPE,
                               EGL_WINDOW_BIT | EGL_PBUFFER_BIT,
                               EGL_RENDERABLE_TYPE,
                               EGL_OPENGL_ES2_BIT,
                               EGL_RED_SIZE,
                               8,
                               EGL_GREEN_SIZE,
                               8,
                               EGL_BLUE_SIZE,
                               8,
                               EGL_ALPHA_SIZE,
                               8,
                               EGL_NONE};
    CHECK(eglChooseConfig(d, cfgattrs, &cfg, 1, &count) && count && cfg);
    CHECK(eglGetConfigAttrib(d, cfg, EGL_NATIVE_VISUAL_ID, &visual) && visual == 1);
    const EGLint contextattrs[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
    EGLContext producer = eglCreateContext(d, cfg, EGL_NO_CONTEXT, contextattrs);
    CHECK(producer);
    EGLSurface surface = eglCreateWindowSurface(d, cfg, window, NULL);
    CHECK(surface);
    CHECK(eglMakeCurrent(d, surface, surface, producer));
    printf("PASS: stock EGL actual window, renderer=%s\n", glGetString(GL_RENDERER));
    const EGLint pbufferattrs[] = {EGL_WIDTH, WIDTH, EGL_HEIGHT, HEIGHT, EGL_NONE};
    EGLContext consumer = eglCreateContext(d, cfg, EGL_NO_CONTEXT, contextattrs);
    CHECK(consumer);
    EGLSurface target = eglCreatePbufferSurface(d, cfg, pbufferattrs);
    CHECK(target);
    CHECK(eglMakeCurrent(d, target, target, consumer));
    CHECK(strstr((const char*)glGetString(GL_EXTENSIONS), "GL_OES_EGL_image_external"));
    PFNEGLGETNATIVECLIENTBUFFERANDROIDPROC getclient =
        (PFNEGLGETNATIVECLIENTBUFFERANDROIDPROC)eglGetProcAddress("eglGetNativeClientBufferANDROID");
    PFNEGLCREATEIMAGEKHRPROC create = (PFNEGLCREATEIMAGEKHRPROC)eglGetProcAddress("eglCreateImageKHR");
    PFNEGLDESTROYIMAGEKHRPROC destroy = (PFNEGLDESTROYIMAGEKHRPROC)eglGetProcAddress("eglDestroyImageKHR");
    PFNGLEGLIMAGETARGETTEXTURE2DOESPROC bindimage =
        (PFNGLEGLIMAGETARGETTEXTURE2DOESPROC)eglGetProcAddress("glEGLImageTargetTexture2DOES");
    CHECK(getclient && create && destroy && bindimage);
    GLuint v = shader(GL_VERTEX_SHADER,
                      "attribute vec2 p; varying vec2 uv; void main(){gl_Position=vec4(p,0.,1.);uv=(p+1.)*.5;}");
    GLuint f = shader(GL_FRAGMENT_SHADER, "#extension GL_OES_EGL_image_external : require\n"
                                          "precision mediump float; varying vec2 uv; uniform samplerExternalOES img; "
                                          "void main(){gl_FragColor=texture2D(img,uv);}");
    CHECK(v && f);
    GLuint prog = glCreateProgram();
    glAttachShader(prog, v);
    glAttachShader(prog, f);
    glBindAttribLocation(prog, 0, "p");
    glLinkProgram(prog);
    GLint linked = 0;
    glGetProgramiv(prog, GL_LINK_STATUS, &linked);
    CHECK(linked);
    glDeleteShader(v);
    glDeleteShader(f);
    glUseProgram(prog);
    glViewport(0, 0, WIDTH, HEIGHT);
    struct {
        uint64_t id;
        GLuint texture;
    } cached[8] = {{0}};
    int cache_count = 0;
    GLuint vbo = 0;
    const float vertices[] = {-1, -1, 3, -1, -1, 3};
    glGenBuffers(1, &vbo);
    glBindBuffer(GL_ARRAY_BUFFER, vbo);
    glBufferData(GL_ARRAY_BUFFER, sizeof(vertices), vertices, GL_STATIC_DRAW);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, 0);
    glEnableVertexAttribArray(0);
    CHECK(glGetError() == GL_NO_ERROR);
    void* nativewindow = dlopen("libnativewindow.so", RTLD_NOW | RTLD_LOCAL);
    CHECK(nativewindow);
    const struct pgr1* (*getHandle)(const AHardwareBuffer*) = dlsym(nativewindow, "AHardwareBuffer_getNativeHandle");
    CHECK(getHandle);
    for (int i = 0; i < 300 && !podish_wayland_ready(); ++i)
        usleep(10000);
    CHECK(podish_wayland_ready() && podish_wayland_has_dmabuf());
    AImage* displayed = NULL;
    int displayed_retire = -1;
    for (int frame = 0; frame < FRAMES; ++frame) {
        CHECK(eglMakeCurrent(d, surface, surface, producer));
        glViewport(0, 0, WIDTH, HEIGHT);
        glClearColor(frame & 1 ? 1.f : 0.f, .25f, .5f, 1.f);
        glClear(GL_COLOR_BUFFER_BIT);
        CHECK(glGetError() == GL_NO_ERROR && eglSwapBuffers(d, surface));
        AImage* image = NULL;
        int acquire = -1;
        media_status_t got = AMEDIA_IMGREADER_NO_BUFFER_AVAILABLE;
        for (int i = 0; i < 300 && got == AMEDIA_IMGREADER_NO_BUFFER_AVAILABLE; ++i) {
            got = AImageReader_acquireNextImageAsync(reader, &image, &acquire);
            if (got == AMEDIA_IMGREADER_NO_BUFFER_AVAILABLE)
                usleep(10000);
        }
        CHECK(got == AMEDIA_OK && image);
        AHardwareBuffer* buffer = NULL;
        CHECK(AImage_getHardwareBuffer(image, &buffer) == AMEDIA_OK && buffer);
        const struct pgr1* h = getHandle(buffer);
        CHECK(h && h->version == 12 && h->numFds == 1 && h->numInts == 8 && h->data[1] == 0x50475231 &&
              h->data[2] == WIDTH && h->data[3] == HEIGHT && h->data[4] == 1 && h->data[6] == 512 && h->data[7] == 0);
        if (acquire >= 0) {
            struct pollfd p = {.fd = acquire, .events = POLLIN};
            CHECK(poll(&p, 1, 3000) == 1 && (p.revents & POLLIN));
        }
        CHECK(eglMakeCurrent(d, target, target, consumer));
        uint64_t id = 0;
        CHECK(!AHardwareBuffer_getId(buffer, &id) && id);
        int cache = 0;
        for (; cache < cache_count && cached[cache].id != id; ++cache) {
        }
        if (cache == cache_count) {
            CHECK(cache_count < 8);
            cached[cache].id = id;
            glGenTextures(1, &cached[cache].texture);
            glBindTexture(GL_TEXTURE_EXTERNAL_OES, cached[cache].texture);
            EGLClientBuffer client = getclient(buffer);
            CHECK(client);
            EGLImageKHR eglimage = create(d, EGL_NO_CONTEXT, EGL_NATIVE_BUFFER_ANDROID, client, NULL);
            CHECK(eglimage != EGL_NO_IMAGE_KHR);
            bindimage(GL_TEXTURE_EXTERNAL_OES, eglimage);
            CHECK(glGetError() == GL_NO_ERROR && destroy(d, eglimage));
            ++cache_count;
        } else
            glBindTexture(GL_TEXTURE_EXTERNAL_OES, cached[cache].texture);
        glClearColor(0, 0, 0, 0);
        glClear(GL_COLOR_BUFFER_BIT);
        glDrawArrays(GL_TRIANGLES, 0, 3);
        CHECK(glGetError() == GL_NO_ERROR);
        // Diagnostic only: a GPU sample of the actual PGR1 publication.
        unsigned char pixel[4] = {0};
        glReadPixels(WIDTH / 2, HEIGHT / 2, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
        CHECK(glGetError() == GL_NO_ERROR && pixel[0] == (frame & 1 ? 255 : 0) && pixel[1] == 64 && pixel[2] == 128 &&
              pixel[3] == 255);
        int retire = podish_wayland_present_dmabuf(h->data[0], WIDTH, HEIGHT, h->data[6], 0, ABGR, acquire);
        if (acquire >= 0)
            close(acquire);
        CHECK(retire >= 0 && podish_wayland_test_roundtrip());
        // Like an actual display consumer, keep the current image dequeued
        // until its successor has been committed. BufferQueue must not pick
        // the current scanout slot as the only free buffer while that very
        // frame is still on screen. Return the actual retire fence with the
        // previous image; host reader epochs independently enforce GPU retirement.
        if (displayed)
            AImage_deleteAsync(displayed, displayed_retire);
        displayed = image;
        displayed_retire = retire;
        printf("PASS: real BufferQueue GPU publication %d + EGLImage sample + Wayland fence\n", frame + 1);
        usleep(100000);
    }
    CHECK(eglMakeCurrent(d, target, target, consumer));
    for (int i = 0; i < cache_count; ++i)
        glDeleteTextures(1, &cached[i].texture);
    CHECK(cache_count >= 2 && cache_count < FRAMES);
    printf("PASS: reused %d actual AHardwareBuffer IDs and EGLImage sibling textures\n", cache_count);
    glDeleteBuffers(1, &vbo);
    glDeleteProgram(prog);
    CHECK(glGetError() == GL_NO_ERROR);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroyContext(d, consumer) && eglDestroySurface(d, target) && eglDestroyContext(d, producer) &&
          eglDestroySurface(d, surface) && eglTerminate(d));
    podish_wayland_close();
    if (displayed)
        AImage_deleteAsync(displayed, displayed_retire);
    AImageReader_delete(reader);
    dlclose(nativewindow);
    puts("PASS: actual stock Android EGL BufferQueue, GPU image reader and HWC Wayland presentation");
    return 0;
}
