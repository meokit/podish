// Same real AArch64 GL wire, serial and runnable-peer measurements.
// API latency and per-command fence-completed latency use one Guest clock.
#include "generated-gles-static-loader.h"
#include <GLES3/gl3.h>
#include <pthread.h>
#include <sched.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/ioctl.h>
#include <time.h>

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            printf("FAIL: transfer benchmark line %d: %s\n", __LINE__, #x);                                            \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define LOAD(type, sym)                                                                                                \
    type g##sym = (type)proc("gl" #sym);                                                                               \
    CHECK(g##sym)
typedef int (*pg_call_type)(uint32_t, const uint64_t*);
typedef void* (*pg_proc_type)(const char*);
#define PG(op, ...) call((op), (uint64_t[11]){__VA_ARGS__})
enum { MiB = 1024 * 1024, sourceBytes = 64 * MiB, outputBytes = 16 * MiB };
static atomic_int active, done, ready, peer_count;
static atomic_uint_fast64_t last_tick, max_gap;
static int peer_phase;
static uint64_t us(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (uint64_t)t.tv_sec * 1000000 + (uint64_t)t.tv_nsec / 1000;
}
static void gap(uint64_t value) {
    uint_fast64_t prev = atomic_load(&max_gap);
    while (value > prev && !atomic_compare_exchange_weak(&max_gap, &prev, value)) {
    }
}
static void* peer_task(void* unused) {
    (void)unused;
    atomic_store(&ready, 1);
    while (!atomic_load(&done)) {
        if (atomic_load(&active)) {
            uint64_t now = us(), prev = atomic_exchange(&last_tick, now);
            if (now >= prev)
                gap(now - prev);
            atomic_fetch_add(&peer_count, 1);
        }
        sched_yield();
    }
    return NULL;
}
typedef struct {
    uint64_t start, api, gap;
    int peer;
} sample;
static sample begin(void) {
    sample out = {.start = us()};
    if (peer_phase) {
        atomic_store(&peer_count, 0);
        atomic_store(&last_tick, out.start);
        atomic_store(&max_gap, 0);
        atomic_store(&active, 1);
    }
    return out;
}
static void api_end(sample* s) {
    uint64_t now = us();
    s->api = now - s->start;
    if (peer_phase) {
        atomic_store(&active, 0);
        uint64_t prev = atomic_load(&last_tick);
        if (now >= prev)
            gap(now - prev);
        s->gap = atomic_load(&max_gap);
        s->peer = atomic_load(&peer_count);
    }
}
typedef struct {
    const char* op;
    size_t bytes;
    int rep, phase, peer;
    uint64_t api, settled, gap;
} record;
static record records[1024];
static size_t record_count;
static void report(const char* op, size_t bytes, int rep, sample s, uint64_t end) {
    if (record_count >= sizeof(records) / sizeof(records[0])) {
        puts("FAIL: benchmark record capacity");
        exit(1);
    }
    records[record_count++] = (record){op, bytes, rep, peer_phase, s.peer, s.api, end - s.start, s.gap};
}
static void dump_records(void) {
    for (size_t i = 0; i < record_count; ++i) {
        record r = records[i];
        printf("TRANSFER phase=%s op=%s bytes=%zu rep=%d api_us=%llu settled_us=%llu peer=%d gap_us=%llu\n",
               r.phase ? "peer" : "serial", r.op, r.bytes, r.rep, (unsigned long long)r.api,
               (unsigned long long)r.settled, r.peer, (unsigned long long)r.gap);
        if ((i + 1) % 16 == 0) {
            fflush(stdout);
            usleep(15000);
        }
    }
    printf("TRANSFER_COUNT %zu\n", record_count);
    fflush(stdout);
    usleep(250000);
}
static uint32_t rgba(unsigned char v) {
    return (uint32_t)v * UINT32_C(0x01010101);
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
    int ctx = PG(2, 0, 0, 3, 0), fd = open("/dev/podish-angle-webgpu", O_RDWR);
    uint32_t allocation[6] = {1, 1, 0, 96, 64, 1};
    CHECK(ctx > 0 && fd >= 0 && ioctl(fd, 0xc0185049ul, allocation) == 0);
    int surface = PG(18, 96, 64);
    CHECK(surface > 0 && PG(19, surface, fd) == 0 && PG(6, ctx, surface, surface) == 0);
    LOAD(PFNGLGETERRORPROC, GetError);
    LOAD(PFNGLFINISHPROC, Finish);
    LOAD(PFNGLCLEARCOLORPROC, ClearColor);
    LOAD(PFNGLGENTEXTURESPROC, GenTextures);
    LOAD(PFNGLBINDTEXTUREPROC, BindTexture);
    LOAD(PFNGLTEXPARAMETERIPROC, TexParameteri);
    LOAD(PFNGLGENFRAMEBUFFERSPROC, GenFramebuffers);
    LOAD(PFNGLBINDFRAMEBUFFERPROC, BindFramebuffer);
    LOAD(PFNGLFRAMEBUFFERTEXTURE2DPROC, FramebufferTexture2D);
    LOAD(PFNGLCHECKFRAMEBUFFERSTATUSPROC, CheckFramebufferStatus);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
    LOAD(PFNGLDELETEFRAMEBUFFERSPROC, DeleteFramebuffers);
    LOAD(PFNGLDELETETEXTURESPROC, DeleteTextures);
    LOAD(PFNGLGENBUFFERSPROC, GenBuffers);
    LOAD(PFNGLBINDBUFFERPROC, BindBuffer);
    LOAD(PFNGLDELETEBUFFERSPROC, DeleteBuffers);
    unsigned char* src = mmap(NULL, sourceBytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    unsigned char* dst = mmap(NULL, outputBytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(src != MAP_FAILED && dst != MAP_FAILED);
    memset(src, 1, sourceBytes);
    memset(dst, 0, outputBytes);
    GLuint tex = 0, fbo = 0;
    gGenTextures(1, &tex);
    gBindTexture(GL_TEXTURE_2D, tex);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    gGenFramebuffers(1, &fbo);
    const int sizes[][2] = {{256, 256}, {1024, 1024}, {2160, 2400}, {4096, 4096}};
    pthread_t peer;
    for (peer_phase = 0; peer_phase < 2; ++peer_phase) {
        if (peer_phase) {
            CHECK(pthread_create(&peer, NULL, peer_task, NULL) == 0);
            while (!atomic_load(&ready))
                sched_yield();
        }
        for (int rep = 0; rep < 24; ++rep) {
            sample s = begin();
            GLenum err = gGetError();
            api_end(&s);
            CHECK(err == GL_NO_ERROR);
            report("geterror", 0, rep, s, s.start + s.api);
            s = begin();
            gClearColor(0, 0, 0, 1);
            api_end(&s);
            report("clearcolor", 0, rep, s, s.start + s.api);
        }
        for (unsigned k = 0; k < sizeof(sizes) / sizeof(sizes[0]); ++k) {
            int w = sizes[k][0], h = sizes[k][1];
            size_t n = (size_t)w * h * 4;
            int reps = k >= 2 ? 3 : 5;
            // Fence each call; no queue build-up hidden from the throughput metric.
            gBindFramebuffer(GL_FRAMEBUFFER, 0);
            for (int sub = 0; sub < 2; ++sub) {
                unsigned char v = 0;
                for (int rep = 0; rep < reps; ++rep) {
                    v = (unsigned char)(31 + rep + sub * 19);
                    memset(src, v, n);
                    sample s = begin();
                    int rc =
                        sub ? PG(174, GL_TEXTURE_2D, 0, 0, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)src)
                            : PG(169, GL_TEXTURE_2D, 0, GL_RGBA8, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)src);
                    api_end(&s);
                    CHECK(rc == 0);
                    gFinish();
                    uint64_t end = us();
                    CHECK(gGetError() == GL_NO_ERROR);
                    report(sub ? "texsub" : "teximage", n, rep, s, end);
                }
                gBindFramebuffer(GL_FRAMEBUFFER, fbo);
                gFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex, 0);
                CHECK(gCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
                for (int i = 0; i < 4; ++i) {
                    uint32_t pixel = 0;
                    gReadPixels(i & 1 ? w - 1 : 0, i & 2 ? h - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &pixel);
                    CHECK(pixel == rgba(v));
                }
                CHECK(gGetError() == GL_NO_ERROR);
                gBindFramebuffer(GL_FRAMEBUFFER, 0);
            }
        }

        const int read_sizes[] = {128, 256, 1024, 2048};
        for (unsigned k = 0; k < sizeof(read_sizes) / sizeof(read_sizes[0]); ++k) {
            int w = read_sizes[k];
            size_t n = (size_t)w * w * 4;
            memset(src, 53 + k, n);
            CHECK(PG(169, GL_TEXTURE_2D, 0, GL_RGBA8, w, w, 0, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)src) == 0);
            gBindFramebuffer(GL_FRAMEBUFFER, fbo);
            gFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex, 0);
            CHECK(gCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
            CHECK(gGetError() == GL_NO_ERROR);
            for (int rep = 0; rep < 5; ++rep) {
                memset(dst, 0, n);
                sample s = begin();
                CHECK(PG(156, 0, 0, w, w, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)dst) == 0);
                api_end(&s);
                CHECK(gGetError() == GL_NO_ERROR);
                report("readpixels", n, rep, s, s.start + s.api);
                CHECK(memcmp(src, dst, n) == 0);
            }
            gBindFramebuffer(GL_FRAMEBUFFER, 0);
        }

        const GLenum targets[] = {GL_ARRAY_BUFFER, GL_PIXEL_UNPACK_BUFFER};
        const char *data_op[] = {"vbo_data", "pbo_data"}, *sub_op[] = {"vbo_sub", "pbo_sub"};
        const char *read_op[] = {"vbo_mapread", "pbo_mapread"}, *unmap_op[] = {"vbo_unmap", "pbo_unmap"};
        const char* flush_op[] = {"vbo_flush", "pbo_flush"};
        const size_t buffer_sizes[] = {64 * 1024, 4 * MiB, 16 * MiB};
        for (int t = 0; t < 2; ++t) {
            GLenum target = targets[t];
            GLuint name = 0;
            gGenBuffers(1, &name);
            gBindBuffer(target, name);
            for (unsigned k = 0; k < sizeof(buffer_sizes) / sizeof(buffer_sizes[0]); ++k) {
                size_t n = buffer_sizes[k];
                unsigned char v = 0;
                for (int sub = 0; sub < 2; ++sub) {
                    for (int rep = 0; rep < 5; ++rep) {
                        v = (unsigned char)(91 + rep + sub * 17);
                        memset(src, v, n);
                        sample s = begin();
                        int rc = sub ? PG(77, target, 0, n, (uintptr_t)src)
                                     : PG(76, target, n, (uintptr_t)src, GL_DYNAMIC_DRAW);
                        api_end(&s);
                        CHECK(rc == 0);
                        gFinish();
                        uint64_t end = us();
                        CHECK(gGetError() == GL_NO_ERROR);
                        report(sub ? sub_op[t] : data_op[t], n, rep, s, end);
                    }
                    void* check = NULL;
                    CHECK(PG(232, target, 0, n, GL_MAP_READ_BIT, (uintptr_t)&check) == 0 && check);
                    CHECK(memcmp(check, src, n) == 0);
                    CHECK(PG(220, target) == GL_TRUE && gGetError() == GL_NO_ERROR);
                }
                for (int rep = 0; rep < 5; ++rep) {
                    void* map = NULL;
                    sample s = begin();
                    CHECK(PG(232, target, 0, n, GL_MAP_READ_BIT, (uintptr_t)&map) == 0 && map);
                    api_end(&s);
                    report(read_op[t], n, rep, s, s.start + s.api);
                    CHECK(memcmp(map, src, n) == 0);
                    CHECK(PG(220, target) == GL_TRUE && gGetError() == GL_NO_ERROR);
                }
                // Timed write commit excludes the Guest application fill.
                if (n != 4 * MiB)
                    continue;
                for (int flush = 0; flush < 2; ++flush) {
                    for (int rep = 0; rep < 5; ++rep) {
                        void* map = NULL;
                        unsigned access =
                            GL_MAP_WRITE_BIT | GL_MAP_INVALIDATE_RANGE_BIT | (flush ? GL_MAP_FLUSH_EXPLICIT_BIT : 0);
                        CHECK(PG(232, target, 0, n, access, (uintptr_t)&map) == 0 && map);
                        memset(map, 73 + rep, n);
                        memset(src, 73 + rep, n);
                        sample s = begin();
                        CHECK(flush ? PG(233, target, 0, n) == 0 : PG(220, target) == GL_TRUE);
                        api_end(&s);
                        gFinish();
                        uint64_t end = us();
                        CHECK(gGetError() == GL_NO_ERROR);
                        report(flush ? flush_op[t] : unmap_op[t], n, rep, s, end);
                        if (flush)
                            CHECK(PG(220, target) == GL_TRUE && gGetError() == GL_NO_ERROR);
                    }
                    void* check = NULL;
                    CHECK(PG(232, target, 0, n, GL_MAP_READ_BIT, (uintptr_t)&check) == 0 && check);
                    CHECK(memcmp(check, src, n) == 0);
                    CHECK(PG(220, target) == GL_TRUE && gGetError() == GL_NO_ERROR);
                }
            }
            gDeleteBuffers(1, &name);
        }
        if (peer_phase) {
            atomic_store(&done, 1);
            CHECK(pthread_join(peer, NULL) == 0);
        }
        printf("PASS: transfer benchmark phase=%s\n", peer_phase ? "peer" : "serial");
    }
    gDeleteFramebuffers(1, &fbo);
    gDeleteTextures(1, &tex);
    CHECK(gGetError() == GL_NO_ERROR);
    munmap(src, sourceBytes);
    munmap(dst, outputBytes);
    CHECK(PG(6, 0, 0, 0) == 0);
    CHECK(PG(5, surface) == 0);
    CHECK(PG(3, ctx) == 0);
    close(fd);
    dlclose(lib);
    dump_records();
    puts("PASS: actual Browser transfer benchmark wire");
    return 0;
}
