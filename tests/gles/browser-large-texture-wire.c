// Actual AArch64 GLES transport: legal large RGBA8 texture upload,
// using the same null allocation + full subimage pattern as HWUI.
#include "generated-gles-static-loader.h"
#include <GLES3/gl3.h>
#include <errno.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <time.h>
#ifdef PODISH_UPLOAD_CONCURRENT
#include <pthread.h>
#include <sched.h>
#include <stdatomic.h>
static atomic_int upload_active, upload_done, worker_ready, progress;
static void* progress_task(void* unused) {
    (void)unused;
    atomic_store(&worker_ready, 1);
    while (!atomic_load(&upload_done)) {
        if (atomic_load(&upload_active))
            atomic_fetch_add(&progress, 1);
        sched_yield();
    }
    return NULL;
}
#endif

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

// This runner observes the real terminal in bounded snapshots. Retain
// each phase's four pixel lines before the terminal scrolls.
static void retain_phase_output(void) {
    fflush(stdout);
    usleep(600000);
}

static uint64_t monotonic_ms(void) {
    struct timespec t;
    if (clock_gettime(CLOCK_MONOTONIC, &t) != 0)
        return 0;
    return (uint64_t)t.tv_sec * 1000 + (uint64_t)t.tv_nsec / 1000000;
}

static int wait_fence(int fence) {
    struct pollfd p = {.fd = fence, .events = POLLIN};
    int ok = fence >= 0 && poll(&p, 1, 3000) == 1 && (p.revents & POLLIN) && !(p.revents & POLLERR);
    if (fence >= 0)
        close(fence);
    return ok;
}

// Separate invocations: preserve the original ES2 wallpaper-sized RED
// and test the exact 64 MiB boundary independently with ES3 unpack state.
#ifdef PODISH_LARGE_TEXTURE_4K
enum { width = 4096, height = 4096, es = 3 };
#elif defined(PODISH_UPLOAD_SIZE)
enum { width = PODISH_UPLOAD_SIZE, height = PODISH_UPLOAD_SIZE, es = 2 };
#else
enum { width = 2160, height = 2400, es = 2 };
#endif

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
    LOAD(PFNGLGENFRAMEBUFFERSPROC, GenFramebuffers);
    LOAD(PFNGLBINDFRAMEBUFFERPROC, BindFramebuffer);
    LOAD(PFNGLFRAMEBUFFERTEXTURE2DPROC, FramebufferTexture2D);
    LOAD(PFNGLCHECKFRAMEBUFFERSTATUSPROC, CheckFramebufferStatus);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
    LOAD(PFNGLDELETEFRAMEBUFFERSPROC, DeleteFramebuffers);
    LOAD(PFNGLDELETETEXTURESPROC, DeleteTextures);

    const size_t length = (size_t)width * height * 4;
    // A valid extra row also covers the ES3 over-cap tests. No invalid
    // address is used to test the transfer limit.
    const size_t allocation = length + (es == 3 ? (size_t)height * 4 + (size_t)width * 4 : 0);
    uint32_t* pixels = mmap(NULL, allocation, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(pixels != MAP_FAILED);
    // On AArch64 the stored words are little-endian RGBA. Distinct
    // horizontal and vertical regions detect partial or offset uploads.
    const uint32_t colors[4] = {0xff1428e0, 0xff28c814, 0xffd0401e, 0xff80a0f0};
    for (int y = 0; y < height; ++y)
        for (int x = 0; x < width; ++x)
            pixels[y * width + x] = colors[(y >= height / 2) * 2 + (x >= width / 2)];

    GLuint texture = 0, fbo = 0;
    gl_GenTextures(1, &texture);
    gl_BindTexture(GL_TEXTURE_2D, texture);
    gl_TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    gl_TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    gl_TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    gl_TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    gl_PixelStorei(GL_UNPACK_ALIGNMENT, 1);
    gl_TexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, NULL);
    CHECK(gl_GetError() == GL_NO_ERROR);

    // Positive control of the same allocation/format below the transfer limit.
    const uint32_t small = UINT32_C(0xff73d827);
    CHECK(PG(174, GL_TEXTURE_2D, 0, width / 2, height / 2, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)&small) == 0);
    gl_GenFramebuffers(1, &fbo);
    gl_BindFramebuffer(GL_FRAMEBUFFER, fbo);
    gl_FramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);
    CHECK(gl_CheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    uint32_t control = 0;
    gl_ReadPixels(width / 2, height / 2, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &control);
    CHECK(control == small && gl_GetError() == GL_NO_ERROR);
    puts("PASS: small texture upload control");
    gl_BindFramebuffer(GL_FRAMEBUFFER, 0);

#if defined(PODISH_LARGE_TEXTURE_4K) && !defined(PODISH_LARGE_TEXTURE_BOUND_ONLY)
    // Positive ES3 control: 5 source pixels per row, aligned to 8 bytes
    // (6 uint32_t), skip a row and a pixel; 60 bytes consumed.
    uint32_t padded[18] = {0};
    padded[7] = 0xff102030;
    padded[8] = 0xff405060;
    padded[13] = 0xff708090;
    padded[14] = 0xffa0b0c0;
    gl_PixelStorei(GL_UNPACK_ROW_LENGTH, 5);
    gl_PixelStorei(GL_UNPACK_SKIP_ROWS, 1);
    gl_PixelStorei(GL_UNPACK_SKIP_PIXELS, 1);
    gl_PixelStorei(GL_UNPACK_ALIGNMENT, 8);
    CHECK(PG(174, GL_TEXTURE_2D, 0, width / 2, height / 2, 2, 2, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)padded) == 0);
    gl_BindFramebuffer(GL_FRAMEBUFFER, fbo);
    uint32_t padded_actual[4] = {0};
    int padded_matched = 0;
    for (int i = 0; i < 4; ++i) {
        gl_ReadPixels(width / 2 + i % 2, height / 2 + i / 2, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &padded_actual[i]);
        padded_matched += padded_actual[i] == padded[7 + (i / 2) * 6 + i % 2];
    }
    GLenum padded_error = gl_GetError();
    printf("PADDED_RESULT matched=%d error=%x actual=%08x,%08x,%08x,%08x\n", padded_matched, padded_error,
           padded_actual[0], padded_actual[1], padded_actual[2], padded_actual[3]);
    retain_phase_output();
    gl_BindFramebuffer(GL_FRAMEBUFFER, 0);
    gl_PixelStorei(GL_UNPACK_ROW_LENGTH, 0);
    gl_PixelStorei(GL_UNPACK_SKIP_ROWS, 0);
    gl_PixelStorei(GL_UNPACK_SKIP_PIXELS, 0);
    gl_PixelStorei(GL_UNPACK_ALIGNMENT, 1);

#endif

    // The generated GL entry point is void; retain the real PG return
    // independently so a dropped command cannot be mistaken for success.
#ifdef PODISH_UPLOAD_CONCURRENT
    pthread_t worker;
    CHECK(pthread_create(&worker, NULL, progress_task, NULL) == 0);
    while (!atomic_load(&worker_ready))
        sched_yield();
    atomic_store(&upload_active, 1);
#endif
    uint64_t start = monotonic_ms();
    int sub = PG(174, GL_TEXTURE_2D, 0, 0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)pixels);
#ifdef PODISH_UPLOAD_CONCURRENT
    atomic_store(&upload_active, 0);
    printf("UPLOAD_CONCURRENT sub_progress=%d\n", atomic_load(&progress));
#endif
    printf("LARGE_SUBIMAGE %dx%d bytes=%zu rc=%d elapsed_ms=%llu\n", width, height, length, sub,
           (unsigned long long)(monotonic_ms() - start));
    gl_BindFramebuffer(GL_FRAMEBUFFER, fbo);
    CHECK(gl_CheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    int matched = 0;
    for (int i = 0; i < 4; ++i) {
        uint32_t actual = 0;
        gl_ReadPixels(i % 2 ? width - 1 : 0, i / 2 ? height - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        printf("LARGE_SUBIMAGE_PIXEL %d rgba=%08x expected=%08x\n", i, actual, colors[i]);
        matched += actual == colors[i];
    }
    GLenum sub_error = gl_GetError();
    int sub_ok = sub == 0 && matched == 4 && sub_error == GL_NO_ERROR;
    printf("LARGE_SUBIMAGE matched=%d gl_error=%x\n", matched, sub_error);
    retain_phase_output();

    // A different full-image upload must replace existing data as well.
    for (size_t i = 0; i < length / sizeof(*pixels); ++i)
        pixels[i] ^= UINT32_C(0x00ffffff);
    gl_BindFramebuffer(GL_FRAMEBUFFER, 0);
#ifdef PODISH_UPLOAD_CONCURRENT
    int before_image = atomic_load(&progress);
    atomic_store(&upload_active, 1);
#endif
    start = monotonic_ms();
    int image = PG(169, GL_TEXTURE_2D, 0, GL_RGBA, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)pixels);
#ifdef PODISH_UPLOAD_CONCURRENT
    atomic_store(&upload_active, 0);
    int total_progress = atomic_load(&progress);
    atomic_store(&upload_done, 1);
    CHECK(pthread_join(worker, NULL) == 0);
    printf("UPLOAD_CONCURRENT image_progress=%d total=%d\n", total_progress - before_image, total_progress);
    CHECK(total_progress > 0);
#endif
    printf("LARGE_IMAGE %dx%d bytes=%zu rc=%d elapsed_ms=%llu\n", width, height, length, image,
           (unsigned long long)(monotonic_ms() - start));
    gl_BindFramebuffer(GL_FRAMEBUFFER, fbo);
    CHECK(gl_CheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    matched = 0;
    for (int i = 0; i < 4; ++i) {
        uint32_t actual = 0, expected = colors[i] ^ UINT32_C(0x00ffffff);
        gl_ReadPixels(i % 2 ? width - 1 : 0, i / 2 ? height - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        printf("LARGE_IMAGE_PIXEL %d rgba=%08x expected=%08x\n", i, actual, expected);
        matched += actual == expected;
    }
    GLenum image_error = gl_GetError();
    printf("LARGE_IMAGE matched=%d gl_error=%x\n", matched, image_error);
    retain_phase_output();
    printf("LARGE_SUMMARY sub_rc=%d sub_ok=%d image_rc=%d image_matched=%d\n", sub, sub_ok, image, matched);
#if defined(PODISH_LARGE_TEXTURE_4K) && !defined(PODISH_LARGE_TEXTURE_BOUND_ONLY)
    printf("PADDED_SUMMARY matched=%d error=%x actual=%08x,%08x,%08x,%08x\n", padded_matched, padded_error,
           padded_actual[0], padded_actual[1], padded_actual[2], padded_actual[3]);
#endif
    CHECK(sub_ok && image == 0 && matched == 4 && image_error == GL_NO_ERROR);
    gl_BindFramebuffer(GL_FRAMEBUFFER, 0);
#ifdef PODISH_LARGE_TEXTURE_4K
    CHECK(length == 64u * 1024u * 1024u);
    // Both are otherwise legal layouts, with enough mapped source memory,
    // but the actual span exceeds 64 MiB. A tight 4096² RGBA8 image above
    // succeeded; an added 4 bytes of stride per row or skipped source row
    // must not silently extend the transfer cap.
    gl_PixelStorei(GL_UNPACK_ROW_LENGTH, width + 1);
    gl_PixelStorei(GL_UNPACK_SKIP_PIXELS, 1);
    int over_sub = PG(174, GL_TEXTURE_2D, 0, 0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)pixels);
    printf("OVER_CAP_SUBIMAGE span=%zu rc=%d\n", length + (size_t)height * 4, over_sub);
    CHECK(over_sub == -E2BIG);
    CHECK(gl_GetError() == GL_OUT_OF_MEMORY);
    gl_PixelStorei(GL_UNPACK_ROW_LENGTH, 0);
    gl_PixelStorei(GL_UNPACK_SKIP_PIXELS, 0);
    gl_PixelStorei(GL_UNPACK_SKIP_ROWS, 1);
    int over_image = PG(169, GL_TEXTURE_2D, 0, GL_RGBA, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)pixels);
    printf("OVER_CAP_IMAGE span=%zu rc=%d\n", length + (size_t)width * 4, over_image);
    CHECK(over_image == -E2BIG);
    CHECK(gl_GetError() == GL_OUT_OF_MEMORY);
    gl_PixelStorei(GL_UNPACK_SKIP_ROWS, 0);
    // Either rejected command must leave the prior complete texture
    // unchanged, not partially upload or redefine it.
    gl_BindFramebuffer(GL_FRAMEBUFFER, fbo);
    CHECK(gl_CheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    for (int i = 0; i < 4; ++i) {
        uint32_t actual = 0;
        gl_ReadPixels(i % 2 ? width - 1 : 0, i / 2 ? height - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        CHECK(actual == (colors[i] ^ UINT32_C(0x00ffffff)));
    }
    CHECK(gl_GetError() == GL_NO_ERROR);
    gl_BindFramebuffer(GL_FRAMEBUFFER, 0);
    puts("PASS: full unpack-span limit and unchanged texture");

    // Independent ordinary buffer transfer must retain the 16 MiB cap.
    LOAD(PFNGLGENBUFFERSPROC, GenBuffers);
    LOAD(PFNGLBINDBUFFERPROC, BindBuffer);
    LOAD(PFNGLDELETEBUFFERSPROC, DeleteBuffers);
    GLuint buffer = 0;
    gl_GenBuffers(1, &buffer);
    gl_BindBuffer(GL_ARRAY_BUFFER, buffer);
    CHECK(PG(76, GL_ARRAY_BUFFER, 16 * 1024 * 1024 + 4, (uintptr_t)pixels, GL_STATIC_DRAW) == -E2BIG);
    gl_DeleteBuffers(1, &buffer);
    puts("PASS: unchanged 16 MiB non-texture transfer limit");
    puts("PASS: exact 64 MiB RGBA8 uploads and actual wire bounds");
    retain_phase_output();
#ifndef PODISH_LARGE_TEXTURE_BOUND_ONLY
    CHECK(padded_matched == 4 && padded_error == GL_NO_ERROR);
    puts("PASS: padded ES3 unpack control");
#endif
#endif
#ifdef PODISH_UPLOAD_BENCH
    gl_BindFramebuffer(GL_FRAMEBUFFER, 0);
    for (int i = 0; i < 20; ++i) {
        CHECK(PG(174, GL_TEXTURE_2D, 0, 0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)pixels) == 0);
        CHECK(gl_GetError() == GL_NO_ERROR);
    }
    gl_BindFramebuffer(GL_FRAMEBUFFER, fbo);
    for (int i = 0; i < 4; ++i) {
        uint32_t actual = 0;
        gl_ReadPixels(i % 2 ? width - 1 : 0, i / 2 ? height - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        CHECK(actual == (colors[i] ^ UINT32_C(0x00ffffff)));
    }
    CHECK(gl_GetError() == GL_NO_ERROR);
    gl_BindFramebuffer(GL_FRAMEBUFFER, 0);
    printf("UPLOAD_BENCH %dx%d count=20 verified\n", width, height);
#endif
    gl_DeleteFramebuffers(1, &fbo);
    gl_DeleteTextures(1, &texture);
    CHECK(munmap(pixels, allocation) == 0);
    gl_ClearColor(0.2f, 0.4f, 0.8f, 1);
    gl_Clear(GL_COLOR_BUFFER_BIT);
    CHECK(gl_GetError() == GL_NO_ERROR && wait_fence(PG(21, surface)));
    uint32_t present[6] = {1, 5, 0, 0, 0, 0};
    CHECK(ioctl(fd, 0xc0185049ul, present) == 0 && wait_fence((int)present[2]));
    CHECK(PG(6, 0, 0, 0) == 0 && PG(5, surface) == 0 && PG(3, ctx) == 0);
    close(fd);
    dlclose(lib);
#ifdef PODISH_LARGE_TEXTURE_BOUND_ONLY
    puts("PASS: actual Browser 4096x4096 tight RGBA8 texture wire and bounds");
#elif defined(PODISH_LARGE_TEXTURE_4K)
    puts("PASS: actual Browser 4096x4096 RGBA8 texture wire and bounds");
#else
    puts("PASS: actual Browser large RGBA8 texture wire");
#endif
    return 0;
}
