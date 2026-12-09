// AArch64 GLES readback: exact tight/pitched source, clipped and padded destination.
#include "generated-gles-static-loader.h"
#include <GLES3/gl3.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <time.h>
#ifdef PODISH_READBACK_CONCURRENT
#include <pthread.h>
#include <sched.h>
#include <stdatomic.h>
static atomic_int active, finished, ready, progress;
static void* progress_task(void* unused) {
    (void)unused;
    atomic_store(&ready, 1);
    while (!atomic_load(&finished)) {
        if (atomic_load(&active))
            atomic_fetch_add(&progress, 1);
        sched_yield();
    }
    return NULL;
}
#define BEGIN_READ()                                                                                                   \
    do {                                                                                                               \
        atomic_store(&progress, 0);                                                                                    \
        atomic_store(&active, 1);                                                                                      \
    } while (0)
#define END_READ()                                                                                                     \
    do {                                                                                                               \
        atomic_store(&active, 0);                                                                                      \
    } while (0)
#define REPORT_PROGRESS(label)                                                                                         \
    do {                                                                                                               \
        int n = atomic_load(&progress);                                                                                \
        printf("READBACK_PROGRESS %s=%d\n", label, n);                                                                 \
        CHECK(n > 0);                                                                                                  \
    } while (0)
#else
#define BEGIN_READ() ((void)0)
#define END_READ() ((void)0)
#define REPORT_PROGRESS(label) ((void)0)
#endif

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            printf("FAIL: readback line %d: %s\n", __LINE__, #x);                                                      \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define LOAD(type, sym)                                                                                                \
    type g##sym = (type)proc("gl" #sym);                                                                               \
    CHECK(g##sym)
typedef int (*pg_call_type)(uint32_t, const uint64_t*);
typedef void* (*pg_proc_type)(const char*);
#define PG(op, ...) call((op), (uint64_t[11]){__VA_ARGS__})
static uint64_t us(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (uint64_t)t.tv_sec * 1000000 + (uint64_t)t.tv_nsec / 1000;
}
static uint32_t color(int x, int y) {
    return 0xff000000u | ((x * 13 + y * 17) & 255u) | (((x * 7 + y * 31) & 255u) << 8) |
           (((x * 23 + y * 3) & 255u) << 16);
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
    uint32_t renderable = 0, present = 0;
    CHECK(PG(1, 2, (uintptr_t)&renderable, 0, 0, (uintptr_t)&present, 0, 1) == 2 && (present & 8));
    int context = PG(2, 0, 0, 3, 0), fd = open("/dev/podish-angle-webgpu", O_RDWR);
    uint32_t allocation[6] = {1, 1, 0, 96, 64, 1};
    CHECK(context > 0 && fd >= 0 && ioctl(fd, 0xc0185049ul, allocation) == 0);
    int surface = PG(18, 96, 64);
    CHECK(surface > 0 && PG(19, surface, fd) == 0 && PG(6, context, surface, surface) == 0);
    LOAD(PFNGLGETERRORPROC, GetError);
    LOAD(PFNGLGENTEXTURESPROC, GenTextures);
    LOAD(PFNGLBINDTEXTUREPROC, BindTexture);
    LOAD(PFNGLTEXPARAMETERIPROC, TexParameteri);
    LOAD(PFNGLTEXIMAGE2DPROC, TexImage2D);
    LOAD(PFNGLGENFRAMEBUFFERSPROC, GenFramebuffers);
    LOAD(PFNGLBINDFRAMEBUFFERPROC, BindFramebuffer);
    LOAD(PFNGLFRAMEBUFFERTEXTURE2DPROC, FramebufferTexture2D);
    LOAD(PFNGLCHECKFRAMEBUFFERSTATUSPROC, CheckFramebufferStatus);
    LOAD(PFNGLPIXELSTOREIPROC, PixelStorei);
    LOAD(PFNGLDELETEFRAMEBUFFERSPROC, DeleteFramebuffers);
    LOAD(PFNGLDELETETEXTURESPROC, DeleteTextures);
#ifdef PODISH_READBACK_CONCURRENT
    LOAD(PFNGLGENBUFFERSPROC, GenBuffers);
    LOAD(PFNGLBINDBUFFERPROC, BindBuffer);
    LOAD(PFNGLBUFFERDATAPROC, BufferData);
    LOAD(PFNGLDELETEBUFFERSPROC, DeleteBuffers);
    pthread_t worker;
    CHECK(pthread_create(&worker, NULL, progress_task, NULL) == 0);
    while (!atomic_load(&ready))
        sched_yield();
#endif
    enum { h = 1024, maxw = 1024, total = (maxw + 8) * (h + 4), guard = 4 };
    uint32_t* input = mmap(NULL, maxw * h * 4, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    uint32_t* storage = mmap(NULL, (total + 2 * guard) * 4, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(input != MAP_FAILED && storage != MAP_FAILED);
    uint32_t* output = storage + guard;
    GLuint tex = 0, fbo = 0;
    gGenTextures(1, &tex);
    gBindTexture(GL_TEXTURE_2D, tex);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    gGenFramebuffers(1, &fbo);
    gBindFramebuffer(GL_FRAMEBUFFER, fbo);
    for (int pass = 0; pass < 2; ++pass) {
        int w = pass ? 1000 : 1024;
        for (int y = 0; y < h; ++y)
            for (int x = 0; x < w; ++x)
                input[y * w + x] = color(x, y);
        gTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, input);
        gFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex, 0);
        CHECK(gCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
        CHECK(gGetError() == GL_NO_ERROR);
        for (int rep = 0; rep < 3; ++rep) {
            memset(storage, 0xA5, (total + 2 * guard) * 4);
            BEGIN_READ();
            uint64_t start = us();
            CHECK(PG(156, 0, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)output) == 0);
            END_READ();
            REPORT_PROGRESS("image");
            printf("READBACK_TIGHT width=%d bytes=%d rep=%d elapsed_us=%llu\n", w, w * h * 4, rep,
                   (unsigned long long)(us() - start));
            CHECK(gGetError() == GL_NO_ERROR);
            CHECK(memcmp(input, output, w * h * 4) == 0);
            for (int i = 0; i < guard; ++i)
                CHECK(storage[i] == 0xA5A5A5A5u && output[w * h + i] == 0xA5A5A5A5u);
        }
        // One-pixel clipped left edge must keep the sentinel.
        memset(storage, 0xA5, (total + 2 * guard) * 4);
        CHECK(PG(156, (uint32_t)-1, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)output) == 0);
        CHECK(gGetError() == GL_NO_ERROR);
        for (int y = 0; y < h; ++y) {
            CHECK(output[y * w] == 0xA5A5A5A5u);
            CHECK(memcmp(output + y * w + 1, input + y * w, (w - 1) * 4) == 0);
        }
        // Explicit pack padding + skips: only the image pixels may change.
        memset(storage, 0xA5, (total + 2 * guard) * 4);
        gPixelStorei(GL_PACK_ROW_LENGTH, w + 4);
        gPixelStorei(GL_PACK_SKIP_ROWS, 1);
        gPixelStorei(GL_PACK_SKIP_PIXELS, 2);
        CHECK(PG(156, 0, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)output) == 0);
        CHECK(gGetError() == GL_NO_ERROR);
        for (int y = 0; y < h; ++y) {
            uint32_t* row = output + (y + 1) * (w + 4);
            CHECK(row[0] == 0xA5A5A5A5u && row[1] == 0xA5A5A5A5u);
            CHECK(memcmp(row + 2, input + y * w, w * 4) == 0);
            CHECK(row[w + 2] == 0xA5A5A5A5u && row[w + 3] == 0xA5A5A5A5u);
        }
        for (int x = 0; x < w + 4; ++x)
            CHECK(output[x] == 0xA5A5A5A5u);
        gPixelStorei(GL_PACK_ROW_LENGTH, 0);
        gPixelStorei(GL_PACK_SKIP_ROWS, 0);
        gPixelStorei(GL_PACK_SKIP_PIXELS, 0);
        printf("PASS: tight, clipped, padded readback width=%d\n", w);
    }
#ifdef PODISH_READBACK_OUTPUT_VALIDATION
    // Readable but not writable output: native work may complete, but the
    // driver must refuse external write and preserve the entire range.
    const size_t storage_bytes = (total + 2 * guard) * 4;
    memset(storage, 0xA5, storage_bytes);
    CHECK(mprotect(storage, storage_bytes, PROT_READ) == 0);
    CHECK(PG(156, 0, 0, 1000, h, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)output) == 0);
    CHECK(gGetError() == GL_INVALID_OPERATION);
    for (int i = 0; i < total + 2 * guard; ++i)
        CHECK(storage[i] == 0xA5A5A5A5u);
    CHECK(mprotect(storage, storage_bytes, PROT_READ | PROT_WRITE) == 0);
    // Shared anonymous memory is legal for checked output, but not a
    // privately owned external write run.
    uint32_t* shared = mmap(NULL, 1000 * h * 4, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    CHECK(shared != MAP_FAILED);
    memset(shared, 0xA5, 1000 * h * 4);
    CHECK(PG(156, 0, 0, 1000, h, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)shared) == 0);
    CHECK(gGetError() == GL_NO_ERROR && memcmp(input, shared, 1000 * h * 4) == 0);
    CHECK(munmap(shared, 1000 * h * 4) == 0);
    puts("PASS: read-only destination rejected and shared checked fallback");
#endif
#ifdef PODISH_READBACK_CONCURRENT
    const size_t length = 4 * 1024 * 1024;
    for (size_t i = 0; i < length / 4; ++i)
        input[i] = 0x12345678u ^ (uint32_t)i;
    const GLenum targets[] = {GL_ARRAY_BUFFER, GL_PIXEL_UNPACK_BUFFER};
    for (int t = 0; t < 2; ++t) {
        GLuint name = 0;
        GLenum target = targets[t];
        gGenBuffers(1, &name);
        gBindBuffer(target, name);
        gBufferData(target, length, input, GL_DYNAMIC_DRAW);
        CHECK(gGetError() == GL_NO_ERROR);
        for (int rep = 0; rep < 3; ++rep) {
            void* map = NULL;
            BEGIN_READ();
            uint64_t start = us();
            CHECK(PG(232, target, 0, length, GL_MAP_READ_BIT, (uintptr_t)&map) == 0 && map);
            END_READ();
            REPORT_PROGRESS("buffer");
            printf("READBACK_MAP target=%x bytes=%zu rep=%d elapsed_us=%llu\n", target, length, rep,
                   (unsigned long long)(us() - start));
            CHECK(memcmp(map, input, length) == 0);
            CHECK(PG(220, target) == GL_TRUE && gGetError() == GL_NO_ERROR);
        }
        // Read+write must retain its normal initialized shadow and flush semantics.
        uint32_t* mixed = NULL;
        CHECK(PG(232, target, 0, length, GL_MAP_READ_BIT | GL_MAP_WRITE_BIT, (uintptr_t)&mixed) == 0 && mixed);
        CHECK(memcmp(mixed, input, length) == 0);
        mixed[7] ^= 0xFFFFFFFFu;
        input[7] ^= 0xFFFFFFFFu;
        CHECK(PG(220, target) == GL_TRUE && gGetError() == GL_NO_ERROR);
        uint32_t* check = NULL;
        CHECK(PG(232, target, 0, length, GL_MAP_READ_BIT, (uintptr_t)&check) == 0 && check);
        CHECK(memcmp(check, input, length) == 0);
        CHECK(PG(220, target) == GL_TRUE && gGetError() == GL_NO_ERROR);
        gDeleteBuffers(1, &name);
    }
    atomic_store(&finished, 1);
    CHECK(pthread_join(worker, NULL) == 0);
    puts("PASS: concurrent image and Buffer readback with mixed map control");
#endif
    gDeleteFramebuffers(1, &fbo);
    gDeleteTextures(1, &tex);
    CHECK(gGetError() == GL_NO_ERROR);
    munmap(input, maxw * h * 4);
    munmap(storage, (total + 2 * guard) * 4);
    CHECK(PG(6, 0, 0, 0) == 0);
    CHECK(PG(5, surface) == 0);
    CHECK(PG(3, context) == 0);
    close(fd);
    dlclose(lib);
    puts("PASS: actual Browser strict readback wire");
    return 0;
}
