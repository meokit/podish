// Real GLES3 AArch64 guest: normal-use transfer correctness and API timing.
#include <EGL/egl.h>
#include <GLES3/gl3.h>
#include <stdint.h>
#ifdef PODISH_FREESTANDING
#include <stddef.h>
int printf(const char*, ...);
int puts(const char*);
int atoi(const char*);
void* malloc(size_t);
void free(void*);
void* memset(void*, int, size_t);
int memcmp(const void*, const void*, size_t);
void* mmap(void*, size_t, int, int, int, long);
int munmap(void*, size_t);
struct timespec {
    long tv_sec;
    long tv_nsec;
};
int clock_gettime(int, struct timespec*);
#define CLOCK_MONOTONIC 1
#define PROT_READ 1
#define PROT_WRITE 2
#define MAP_PRIVATE 2
#define MAP_ANONYMOUS 0x20
#define MAP_FAILED ((void*)-1)
#else
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <time.h>
#endif

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            printf("FAIL line=%d %s gl=%x\n", __LINE__, #x, glGetError());                                             \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
static uint64_t ns(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (uint64_t)t.tv_sec * 1000000000ull + t.tv_nsec;
}
static void sample(const char* op, const char* phase, size_t bytes, int i, uint64_t elapsed) {
    printf("SAMPLE op=%s phase=%s bytes=%zu iteration=%d api_ns=%llu\n", op, phase, bytes, i,
           (unsigned long long)elapsed);
}
static int buffers(int n) {
    const size_t size = 1024 * 1024;
    unsigned char* p = malloc(size);
    CHECK(p);
    for (size_t i = 0; i < size; i++)
        p[i] = (unsigned char)(i * 31 + 7);
    GLuint b;
    glGenBuffers(1, &b);
    glBindBuffer(GL_COPY_WRITE_BUFFER, b);
    for (int i = 0; i < n; i++) {
        uint64_t t = ns();
        glBufferData(GL_COPY_WRITE_BUFFER, size, p, GL_DYNAMIC_DRAW);
        sample("BufferData", i ? "warm" : "cold", size, i, ns() - t);
        CHECK(glGetError() == GL_NO_ERROR);
        t = ns();
        glBufferSubData(GL_COPY_WRITE_BUFFER, 0, size, p);
        sample("BufferSubData", i ? "warm" : "cold", size, i, ns() - t);
        CHECK(glGetError() == GL_NO_ERROR);
    }
    uint64_t t = ns();
    unsigned char* m = glMapBufferRange(GL_COPY_WRITE_BUFFER, 0, size, GL_MAP_READ_BIT);
    sample("MapRead", "warm", size, 0, ns() - t);
    CHECK(m && !memcmp(m, p, size));
    CHECK(glUnmapBuffer(GL_COPY_WRITE_BUFFER));
    t = ns();
    m = glMapBufferRange(GL_COPY_WRITE_BUFFER, 0, size, GL_MAP_WRITE_BIT | GL_MAP_FLUSH_EXPLICIT_BIT);
    sample("MapWrite", "warm", size, 0, ns() - t);
    CHECK(m);
    memset(m, 0x5a, size);
    t = ns();
    glFlushMappedBufferRange(GL_COPY_WRITE_BUFFER, 0, size);
    sample("MapFlush", "warm", size, 0, ns() - t);
    CHECK(glUnmapBuffer(GL_COPY_WRITE_BUFFER));
    m = glMapBufferRange(GL_COPY_WRITE_BUFFER, 0, size, GL_MAP_READ_BIT);
    CHECK(m);
    for (size_t i = 0; i < size; i++)
        CHECK(m[i] == 0x5a);
    CHECK(glUnmapBuffer(GL_COPY_WRITE_BUFFER));
    CHECK(glGetError() == GL_NO_ERROR);
    glDeleteBuffers(1, &b);
    free(p);
    return 0;
}
static int texture(int width, int height, int n, int cold) {
    size_t len = (size_t)width * height * 4;
    unsigned char* p = mmap(NULL, len, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(p != MAP_FAILED);
    unsigned char expected = cold == 1 ? 0 : 0x3b;
    if (cold == 0)
        memset(p, expected, len);
    if (cold == 2) {
        for (size_t end = len; end > 0;) {
            size_t start = end >= 4096 ? end - 4096 : 0;
            memset(p + start, expected, end - start);
            end = start;
        }
    }
    GLuint tex, fbo;
    glGenTextures(1, &tex);
    glBindTexture(GL_TEXTURE_2D, tex);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    printf("TEXTURE width=%d height=%d backing=%s\n", width, height,
           cold == 1   ? "untouched-anonymous"
           : cold == 2 ? "reverse-touch-anonymous"
                       : "resident-anonymous");
    for (int i = 0; i < n; i++) {
        uint64_t t = ns();
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, p);
        sample("TexImage2D", i ? "warm" : "cold", len, i, ns() - t);
        CHECK(glGetError() == GL_NO_ERROR);
        t = ns();
        glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, p);
        sample("TexSubImage2D", i ? "warm" : "cold", len, i, ns() - t);
        CHECK(glGetError() == GL_NO_ERROR);
        t = ns();
        glFinish();
        sample("FinishAfterUploads", i ? "warm" : "cold", len * 2, i, ns() - t);
        CHECK(glGetError() == GL_NO_ERROR);
    }
    glGenFramebuffers(1, &fbo);
    glBindFramebuffer(GL_FRAMEBUFFER, fbo);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex, 0);
    CHECK(glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    unsigned char pix[4];
    const int xy[4][2] = {{0, 0}, {width - 1, 0}, {0, height - 1}, {width - 1, height - 1}};
    for (int i = 0; i < 4; i++) {
        glReadPixels(xy[i][0], xy[i][1], 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pix);
        CHECK(pix[0] == expected && pix[1] == expected && pix[2] == expected && pix[3] == expected);
    }
    // Read rows with padding and verify both pixels and untouched padding.
    unsigned char out[3 * 20];
    memset(out, 0xcc, sizeof(out));
    glPixelStorei(GL_PACK_ROW_LENGTH, 5);
    uint64_t t = ns();
    glReadPixels(0, 0, 3, 3, GL_RGBA, GL_UNSIGNED_BYTE, out);
    sample("ReadPixelsPadded", "warm", 36, 0, ns() - t);
    CHECK(glGetError() == GL_NO_ERROR);
    for (int y = 0; y < 3; y++) {
        for (int x = 0; x < 12; x++)
            CHECK(out[y * 20 + x] == expected);
        for (int x = 12; x < 20; x++)
            CHECK(out[y * 20 + x] == 0xcc);
    }
    glPixelStorei(GL_PACK_ROW_LENGTH, 0);
    unsigned char tight[36];
    t = ns();
    glReadPixels(0, 0, 3, 3, GL_RGBA, GL_UNSIGNED_BYTE, tight);
    sample("ReadPixelsTight", "warm", 36, 0, ns() - t);
    for (size_t i = 0; i < sizeof(tight); i++)
        CHECK(tight[i] == expected);
    // Cross the transport page threshold; verify every output byte and untouched padding.
    size_t stride = 520u * 4, padded_len = stride * 514;
    unsigned char* large = malloc(padded_len);
    CHECK(large);
    memset(large, 0xcc, padded_len);
    glPixelStorei(GL_PACK_ROW_LENGTH, 520);
    glPixelStorei(GL_PACK_SKIP_ROWS, 1);
    glPixelStorei(GL_PACK_SKIP_PIXELS, 3);
    t = ns();
    glReadPixels(0, 0, 512, 512, GL_RGBA, GL_UNSIGNED_BYTE, large);
    sample("ReadPixelsLargePadded", "warm", 512u * 512 * 4, 0, ns() - t);
    CHECK(glGetError() == GL_NO_ERROR);
    for (size_t y = 0; y < 514; y++)
        for (size_t x = 0; x < stride; x++)
            CHECK(large[y * stride + x] == ((y >= 1 && y < 513 && x >= 12 && x < 12 + 512 * 4) ? expected : 0xcc));
    glPixelStorei(GL_PACK_ROW_LENGTH, 0);
    glPixelStorei(GL_PACK_SKIP_ROWS, 0);
    glPixelStorei(GL_PACK_SKIP_PIXELS, 0);
    memset(large, 0xcc, 512u * 512 * 4);
    t = ns();
    glReadPixels(0, 0, 512, 512, GL_RGBA, GL_UNSIGNED_BYTE, large);
    sample("ReadPixelsLargeTight", "warm", 512u * 512 * 4, 0, ns() - t);
    CHECK(glGetError() == GL_NO_ERROR);
    for (size_t i = 0; i < 512u * 512 * 4; i++)
        CHECK(large[i] == expected);
    free(large);
    GLuint pbo;
    glGenBuffers(1, &pbo);
    glBindBuffer(GL_PIXEL_PACK_BUFFER, pbo);
    glBufferData(GL_PIXEL_PACK_BUFFER, 36, NULL, GL_STREAM_READ);
    glReadPixels(0, 0, 3, 3, GL_RGBA, GL_UNSIGNED_BYTE, 0);
    unsigned char* m = glMapBufferRange(GL_PIXEL_PACK_BUFFER, 0, 36, GL_MAP_READ_BIT);
    CHECK(m);
    for (int i = 0; i < 36; i++)
        CHECK(m[i] == expected);
    CHECK(glUnmapBuffer(GL_PIXEL_PACK_BUFFER));
    glBindBuffer(GL_PIXEL_PACK_BUFFER, 0);
    glDeleteBuffers(1, &pbo);
    CHECK(glGetError() == GL_NO_ERROR);
    memset(tight, 0x79, sizeof(tight));
    glGenBuffers(1, &pbo);
    glBindBuffer(GL_PIXEL_UNPACK_BUFFER, pbo);
    glBufferData(GL_PIXEL_UNPACK_BUFFER, 36, tight, GL_STREAM_DRAW);
    glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, 3, 3, GL_RGBA, GL_UNSIGNED_BYTE, 0);
    glBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    glDeleteBuffers(1, &pbo);
    memset(tight, 0, sizeof(tight));
    glReadPixels(0, 0, 3, 3, GL_RGBA, GL_UNSIGNED_BYTE, tight);
    for (size_t i = 0; i < sizeof(tight); i++)
        CHECK(tight[i] == 0x79);
    CHECK(glGetError() == GL_NO_ERROR);
    glBindFramebuffer(GL_FRAMEBUFFER, 0);
    glDeleteFramebuffers(1, &fbo);
    glDeleteTextures(1, &tex);
    CHECK(munmap(p, len) == 0);
    return 0;
}
int main(int argc, char** argv) {
    int n = argc > 1 ? atoi(argv[1]) : 5;
    CHECK(n >= 1 && n <= 100);
    EGLDisplay d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(d != EGL_NO_DISPLAY && eglInitialize(d, NULL, NULL));
    EGLint attrs[] = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_NONE};
    EGLConfig c;
    EGLint count;
    CHECK(eglChooseConfig(d, attrs, &c, 1, &count) && count == 1);
    EGLint pa[] = {EGL_WIDTH, 16, EGL_HEIGHT, 16, EGL_NONE}, ca[] = {EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE};
    EGLSurface s = eglCreatePbufferSurface(d, c, pa);
    EGLContext ctx = eglCreateContext(d, c, EGL_NO_CONTEXT, ca);
    CHECK(s != EGL_NO_SURFACE && ctx != EGL_NO_CONTEXT && eglMakeCurrent(d, s, s, ctx));
    printf("RENDERER %s\n", glGetString(GL_RENDERER));
    CHECK(buffers(n) == 0);
    CHECK(texture(512, 512, n, 0) == 0);
    CHECK(texture(1024, 1023, n, 0) == 0);
    CHECK(texture(1024, 1024, n, 0) == 0);
    CHECK(texture(1024, 1025, n, 0) == 0);
    CHECK(texture(2048, 2048, n, 0) == 0);
    CHECK(texture(1024, 1025, n, 1) == 0);
    CHECK(texture(1024, 1025, n, 2) == 0);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroyContext(d, ctx) && eglDestroySurface(d, s) && eglTerminate(d));
    puts("PASS native-transfer-contract");
    return 0;
}
