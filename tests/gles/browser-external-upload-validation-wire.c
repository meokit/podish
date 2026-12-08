// Real GLES validation and pixel preservation for eligible external CPU uploads.
// Both the old and new module execute the same public guest GLES commands.
#include "generated-gles-static-loader.h"
#include <GLES3/gl3.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            printf("FAIL: line %d: %s\n", __LINE__, #x);                                                               \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define LOAD(type, symbol)                                                                                             \
    type gl_##symbol = (type)proc("gl" #symbol);                                                                       \
    CHECK(gl_##symbol)
typedef int (*pg_call_type)(uint32_t, const uint64_t*);
typedef void* (*pg_proc_type)(const char*);
#define PG(op, ...) call((op), (uint64_t[11]){__VA_ARGS__})

static int wait_fence(int fence) {
    struct pollfd p = {.fd = fence, .events = POLLIN};
    int ok = fence >= 0 && poll(&p, 1, 3000) == 1 && (p.revents & POLLIN) && !(p.revents & POLLERR);
    if (fence >= 0)
        close(fence);
    return ok;
}

static int run_context(pg_call_type call, pg_proc_type proc, int es) {
    int ctx = PG(2, 0, 0, es, 0), fd = open("/dev/podish-angle-webgpu", O_RDWR);
    uint32_t allocate[6] = {1, 1, 0, 96, 64, 1};
    CHECK(ctx > 0 && fd >= 0 && ioctl(fd, 0xc0185049ul, allocate) == 0);
    int surface = PG(18, 96, 64);
    CHECK(surface > 0 && PG(19, surface, fd) == 0 && PG(6, ctx, surface, surface) == 0);
    LOAD(PFNGLGETERRORPROC, GetError);
    LOAD(PFNGLCLEARCOLORPROC, ClearColor);
    LOAD(PFNGLCLEARPROC, Clear);
    LOAD(PFNGLGENTEXTURESPROC, GenTextures);
    LOAD(PFNGLBINDTEXTUREPROC, BindTexture);
    LOAD(PFNGLTEXPARAMETERIPROC, TexParameteri);
    LOAD(PFNGLPIXELSTOREIPROC, PixelStorei);
    LOAD(PFNGLTEXIMAGE2DPROC, TexImage2D);
    LOAD(PFNGLTEXSUBIMAGE2DPROC, TexSubImage2D);
    LOAD(PFNGLGENFRAMEBUFFERSPROC, GenFramebuffers);
    LOAD(PFNGLBINDFRAMEBUFFERPROC, BindFramebuffer);
    LOAD(PFNGLFRAMEBUFFERTEXTURE2DPROC, FramebufferTexture2D);
    LOAD(PFNGLCHECKFRAMEBUFFERSTATUSPROC, CheckFramebufferStatus);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
    LOAD(PFNGLDELETEFRAMEBUFFERSPROC, DeleteFramebuffers);
    LOAD(PFNGLDELETETEXTURESPROC, DeleteTextures);

    // The two contexts cover aligned and padded staging with the same strict
    // public validation. Every error uses an ordinary valid CPU source range.
    const int width = es == 2 ? 64 : 65, height = 64;
    const size_t length = (size_t)width * height * 4;
    uint32_t* pixels = mmap(NULL, length, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(pixels != MAP_FAILED);
    const uint32_t a = 0xff192ab3, b = 0xffc37325;
    for (size_t i = 0; i < length / 4; ++i)
        pixels[i] = a;

    GLuint texture = 0, fbo = 0;
    gl_GenTextures(1, &texture);
    gl_BindTexture(GL_TEXTURE_2D, texture);
    gl_TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    gl_TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    gl_PixelStorei(GL_UNPACK_ALIGNMENT, 1);
    GLenum internal = es == 2 ? GL_RGBA : GL_RGBA8;
    gl_TexImage2D(GL_TEXTURE_2D, 0, internal, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    CHECK(gl_GetError() == GL_NO_ERROR);
    for (size_t i = 0; i < length / 4; ++i)
        pixels[i] = b;

    // The same normal GL validators must reject these without redefining or
    // writing the resident texture, including an invalid subimage range.
    gl_TexImage2D(GL_TEXTURE_2D, 0, internal, width, height, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    CHECK(gl_GetError() == GL_INVALID_VALUE);
    gl_TexImage2D(GL_TEXTURE_2D, -1, internal, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    CHECK(gl_GetError() == GL_INVALID_VALUE);
    gl_TexSubImage2D(GL_TEXTURE_2D, 0, 1, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    CHECK(gl_GetError() == GL_INVALID_VALUE);
    gl_TexSubImage2D(GL_TEXTURE_2D, 1, 0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    CHECK(gl_GetError() == GL_INVALID_OPERATION);

    gl_GenFramebuffers(1, &fbo);
    gl_BindFramebuffer(GL_FRAMEBUFFER, fbo);
    gl_FramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);
    CHECK(gl_CheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    uint32_t actual = 0;
    gl_ReadPixels(width - 1, height - 1, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
    CHECK(actual == a && gl_GetError() == GL_NO_ERROR);
    gl_BindFramebuffer(GL_FRAMEBUFFER, 0);
    gl_TexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    CHECK(gl_GetError() == GL_NO_ERROR);
    gl_BindFramebuffer(GL_FRAMEBUFFER, fbo);
    for (int i = 0; i < 4; ++i) {
        actual = 0;
        gl_ReadPixels(i % 2 ? width - 1 : 0, i / 2 ? height - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        CHECK(actual == b && gl_GetError() == GL_NO_ERROR);
    }
    gl_BindFramebuffer(GL_FRAMEBUFFER, 0);
    gl_DeleteFramebuffers(1, &fbo);
    gl_DeleteTextures(1, &texture);
    CHECK(munmap(pixels, length) == 0);
    gl_ClearColor(0.2f, 0.4f, 0.8f, 1);
    gl_Clear(GL_COLOR_BUFFER_BIT);
    CHECK(gl_GetError() == GL_NO_ERROR && wait_fence(PG(21, surface)));
    uint32_t present[6] = {1, 5, 0, 0, 0, 0};
    CHECK(ioctl(fd, 0xc0185049ul, present) == 0 && wait_fence((int)present[2]));
    CHECK(PG(6, 0, 0, 0) == 0 && PG(5, surface) == 0 && PG(3, ctx) == 0);
    close(fd);
    printf("PASS ES%d external upload validation and unchanged/updated pixels\n", es);
    fflush(stdout);
    return 0;
}

int main(void) {
    void* lib = dlopen("/run/podish-gles-generated/libGLES_podish_thunks.so", 2);
    if (!lib) {
        printf("FAIL: %s\n", dlerror());
        return 1;
    }
    pg_call_type call = (pg_call_type)dlsym(lib, "pg_call");
    pg_proc_type proc = (pg_proc_type)dlsym(lib, "pg_get_gl_proc");
    CHECK(call && proc);
    uint32_t renderable = 0, presentation = 0;
    CHECK(PG(1, 2, (uintptr_t)&renderable, 0, 0, (uintptr_t)&presentation, 0, 1) == 2 && (presentation & 8));
    CHECK(run_context(call, proc, 2) == 0);
    CHECK(run_context(call, proc, 3) == 0);
    dlclose(lib);
    puts("PASS: actual Browser external texture validation wire");
    return 0;
}
