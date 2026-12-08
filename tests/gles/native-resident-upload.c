// Actual AArch64 native GLES upload: regular resident anonymous mappings,
// including a span larger than the MMU backing pool allocation.
#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/mman.h>
#include <time.h>

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL %d: %s\n", __LINE__, #x);                                                            \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)

static uint64_t monotonic_us(void) {
    struct timespec t;
    if (clock_gettime(CLOCK_MONOTONIC, &t))
        return 0;
    return (uint64_t)t.tv_sec * 1000000 + (uint64_t)t.tv_nsec / 1000;
}

static uint32_t pixel_color(unsigned i) {
    static const uint32_t colors[] = {0xff1428e0, 0xff28c814, 0xffd0401e, 0xff80a0f0};
    return colors[i];
}

static int upload(int side) {
    const size_t length = (size_t)side * side * 4;
    uint32_t* pixels = mmap(NULL, length, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(pixels != MAP_FAILED);
    for (int y = 0; y < side; ++y)
        for (int x = 0; x < side; ++x)
            pixels[(size_t)y * side + x] = pixel_color((y >= side / 2) * 2 + (x >= side / 2));

    GLuint texture = 0, fbo = 0;
    glGenTextures(1, &texture);
    glBindTexture(GL_TEXTURE_2D, texture);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glPixelStorei(GL_UNPACK_ALIGNMENT, 4);
    uint64_t start = monotonic_us();
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, side, side, 0, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    uint64_t image_us = monotonic_us() - start;
    CHECK(glGetError() == GL_NO_ERROR);
    glGenFramebuffers(1, &fbo);
    glBindFramebuffer(GL_FRAMEBUFFER, fbo);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);
    CHECK(glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    for (int i = 0; i < 4; ++i) {
        uint32_t actual = 0;
        glReadPixels(i % 2 ? side - 1 : 0, i / 2 ? side - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        CHECK(actual == pixel_color((unsigned)i) && glGetError() == GL_NO_ERROR);
    }
    glBindFramebuffer(GL_FRAMEBUFFER, 0);
    for (size_t i = 0; i < length / 4; ++i)
        pixels[i] ^= 0x00ffffff;
    start = monotonic_us();
    glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, side, side, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    uint64_t sub_us = monotonic_us() - start;
    CHECK(glGetError() == GL_NO_ERROR);
    glBindFramebuffer(GL_FRAMEBUFFER, fbo);
    for (int i = 0; i < 4; ++i) {
        uint32_t actual = 0;
        glReadPixels(i % 2 ? side - 1 : 0, i / 2 ? side - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        CHECK(actual == (pixel_color((unsigned)i) ^ 0x00ffffff) && glGetError() == GL_NO_ERROR);
    }
    glBindFramebuffer(GL_FRAMEBUFFER, 0);
    glDeleteFramebuffers(1, &fbo);
    glDeleteTextures(1, &texture);
    CHECK(munmap(pixels, length) == 0);
    printf("NATIVE_RESIDENT %dx%d bytes=%zu image_us=%llu sub_us=%llu matched=8\n", side, side, length,
           (unsigned long long)image_us, (unsigned long long)sub_us);
    return 0;
}

int main(void) {
    EGLDisplay d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(d != EGL_NO_DISPLAY && eglInitialize(d, NULL, NULL));
    const EGLint config[] = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_NONE};
    EGLConfig cfg;
    EGLint count;
    CHECK(eglChooseConfig(d, config, &cfg, 1, &count) && count == 1);
    const EGLint pbuffer[] = {EGL_WIDTH, 16, EGL_HEIGHT, 16, EGL_NONE};
    const EGLint ctx_attrs[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
    EGLSurface surface = eglCreatePbufferSurface(d, cfg, pbuffer);
    EGLContext ctx = eglCreateContext(d, cfg, EGL_NO_CONTEXT, ctx_attrs);
    CHECK(surface != EGL_NO_SURFACE && ctx != EGL_NO_CONTEXT && eglMakeCurrent(d, surface, surface, ctx));
    printf("renderer: %s\n", glGetString(GL_RENDERER));
    // Warm the managed dispatch/driver before recording larger uploads;
    // the first 128-square sample remains visible as a cold control.
    CHECK(upload(128) == 0 && upload(512) == 0 && upload(2048) == 0);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroyContext(d, ctx) && eglDestroySurface(d, surface) && eglTerminate(d));
    puts("PASS: actual Native resident RGBA8 texture uploads");
    return 0;
}
