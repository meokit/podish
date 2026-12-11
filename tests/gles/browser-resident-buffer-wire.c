// AArch64 real generated GLES wire: large ordinary buffer sources,
// PBO writes, mapped write/flush lifetime, and existing bounds.
#include "generated-gles-static-loader.h"
#include <GLES3/gl3.h>
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <time.h>

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            printf("FAIL: buffer line %d: %s\n", __LINE__, #x);                                                        \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
typedef int (*pg_call_type)(uint32_t, const uint64_t*);
#define PG(op, ...) call((op), (uint64_t[11]){__VA_ARGS__})
enum {
    BindBuffer = 67,
    BufferData = 76,
    BufferSubData = 77,
    DeleteBuffers = 92,
    GenBuffers = 113,
    GetError = 124,
    GetBufferPointer = 221,
    UnmapBuffer = 220,
    MapBufferRange = 232,
    FlushMappedBufferRange = 233
};
enum { MiB = 1024 * 1024, total = 16 * MiB };
#ifdef PODISH_BUFFER_LARGE_MAP
enum { map_size = 8 * MiB, flush_size = 4 * MiB };
#else
enum { map_size = 8192, flush_size = 4096 };
#endif

static uint64_t us(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (uint64_t)t.tv_sec * 1000000 + (uint64_t)t.tv_nsec / 1000;
}

// Compare all bytes, not just endpoint samples.
static int check_range(pg_call_type call, GLenum target, size_t offset, size_t length, const void* expected) {
    void* mapped = NULL;
    CHECK(PG(MapBufferRange, target, offset, length, GL_MAP_READ_BIT, (uintptr_t)&mapped) == 0 && mapped);
    CHECK(memcmp(mapped, expected, length) == 0);
    CHECK(PG(UnmapBuffer, target) == GL_TRUE && PG(GetError, 0) == GL_NO_ERROR);
    return 0;
}

static int target_test(pg_call_type call, GLenum target, unsigned char* src, unsigned char* expected) {
    GLuint name = 0;
    CHECK(PG(GenBuffers, 1, (uintptr_t)&name) == 0 && name);
    CHECK(PG(BindBuffer, target, name) == 0);
    memset(src, 0x37, total);
    memset(expected, 0x37, total);
    uint64_t start = us();
    CHECK(PG(BufferData, target, total, (uintptr_t)src, GL_DYNAMIC_DRAW) == 0);
    printf("BUFFER_DATA target=%x bytes=%d elapsed_us=%llu\n", target, total, (unsigned long long)(us() - start));
    CHECK(PG(GetError, 0) == GL_NO_ERROR);
    // Partial aligned update using the same privately resident source.
    memset(src, 0x91, 8 * MiB);
    memset(expected + 4 * MiB, 0x91, 8 * MiB);
    start = us();
    CHECK(PG(BufferSubData, target, 4 * MiB, 8 * MiB, (uintptr_t)src) == 0);
    printf("BUFFER_SUBDATA target=%x bytes=%d elapsed_us=%llu\n", target, 8 * MiB, (unsigned long long)(us() - start));
    CHECK(PG(GetError, 0) == GL_NO_ERROR);
    CHECK(check_range(call, target, 0, total, expected) == 0);
#ifdef PODISH_BUFFER_DIRECT_VALIDATION
    // Legal resident source with invalid native GL arguments: preserve the
    // original error and the existing data store. No command replay.
    CHECK(PG(BufferData, target, 8 * MiB, (uintptr_t)src, GL_NONE) == 0);
    CHECK(PG(GetError, 0) == GL_INVALID_ENUM);
    CHECK(PG(BufferSubData, target, total - 4096, 1 * MiB, (uintptr_t)src) == 0);
    CHECK(PG(GetError, 0) == GL_INVALID_VALUE);
    CHECK(check_range(call, target, 0, total, expected) == 0);
    printf("PASS: native buffer validation target=%x preserves allocation\n", target);
    // A source wholly inside a backing run can use one direct queue write.
    memset(src + 2 * MiB, 0xa1, MiB);
    memset(expected + MiB, 0xa1, MiB);
    CHECK(PG(BufferSubData, target, MiB, MiB, (uintptr_t)(src + 2 * MiB)) == 0);
    CHECK(PG(GetError, 0) == GL_NO_ERROR);
    CHECK(check_range(call, target, MiB, MiB, expected + MiB) == 0);
    // Nonzero mapped offset, explicit subrange relative to the mapping.
    unsigned char* partial = NULL;
    CHECK(PG(MapBufferRange, target, MiB, MiB, GL_MAP_WRITE_BIT | GL_MAP_FLUSH_EXPLICIT_BIT, (uintptr_t)&partial) ==
              0 &&
          partial);
    memset(partial + 256 * 1024, 0x72, 256 * 1024);
    memset(expected + MiB + 256 * 1024, 0x72, 256 * 1024);
    CHECK(PG(FlushMappedBufferRange, target, 256 * 1024, 256 * 1024) == 0);
    CHECK(PG(GetError, 0) == GL_NO_ERROR && PG(UnmapBuffer, target) == GL_TRUE);
    CHECK(check_range(call, target, MiB, MiB, expected + MiB) == 0);
#endif
    // The exact 16 MiB input cap has not changed; rejected call keeps bytes.
    CHECK(PG(BufferData, target, total + 4, (uintptr_t)src, GL_DYNAMIC_DRAW) == -E2BIG);
    CHECK(check_range(call, target, 0, 8192, expected) == 0);
    // A write-only invalidated map still uses driver-owned Guest staging.
    unsigned char* mapped = NULL;
    CHECK(PG(MapBufferRange, target, 0, map_size, GL_MAP_WRITE_BIT | GL_MAP_INVALIDATE_RANGE_BIT, (uintptr_t)&mapped) ==
              0 &&
          mapped);
    memset(mapped, 0x54, map_size);
    memset(expected, 0x54, map_size);
    start = us();
    CHECK(PG(UnmapBuffer, target) == GL_TRUE);
    printf("BUFFER_UNMAP target=%x bytes=%d elapsed_us=%llu\n", target, map_size, (unsigned long long)(us() - start));
    CHECK(PG(GetError, 0) == GL_NO_ERROR);
    CHECK(check_range(call, target, 0, map_size, expected) == 0);
    mapped = NULL;
    CHECK(PG(MapBufferRange, target, 0, map_size, GL_MAP_WRITE_BIT | GL_MAP_FLUSH_EXPLICIT_BIT, (uintptr_t)&mapped) ==
              0 &&
          mapped);
    memset(mapped + flush_size, 0x62, flush_size);
    memset(expected + flush_size, 0x62, flush_size);
    start = us();
    CHECK(PG(FlushMappedBufferRange, target, flush_size, flush_size) == 0);
    printf("BUFFER_FLUSH target=%x bytes=%d elapsed_us=%llu\n", target, flush_size, (unsigned long long)(us() - start));
    CHECK(PG(GetError, 0) == GL_NO_ERROR && PG(UnmapBuffer, target) == GL_TRUE);
    CHECK(check_range(call, target, 0, map_size, expected) == 0);
    // Normal mapped BufferData reallocation retains the existing cleanup path.
    mapped = NULL;
    CHECK(PG(MapBufferRange, target, 0, 8192, GL_MAP_WRITE_BIT | GL_MAP_INVALIDATE_RANGE_BIT, (uintptr_t)&mapped) ==
              0 &&
          mapped);
    CHECK(PG(BufferData, target, 8192, (uintptr_t)src, GL_DYNAMIC_DRAW) == 0);
    CHECK(PG(GetError, 0) == GL_NO_ERROR);
    void* queried = (void*)(uintptr_t)1;
    CHECK(PG(GetBufferPointer, target, GL_BUFFER_MAP_POINTER, (uintptr_t)&queried) == 0 && !queried);
    CHECK(check_range(call, target, 0, 8192, src) == 0);
    // Non-aligned allocation continues using the ordinary checked fallback.
    CHECK(PG(BufferData, target, 4097, (uintptr_t)src, GL_DYNAMIC_DRAW) == 0);
    CHECK(PG(GetError, 0) == GL_NO_ERROR && check_range(call, target, 0, 4097, src) == 0);
#ifdef PODISH_BUFFER_DIRECT_VALIDATION
    // A legal, large nonaligned store uses the old heap/shadow fallback.
    CHECK(PG(BufferData, target, MiB + 1, (uintptr_t)src, GL_DYNAMIC_DRAW) == 0);
    CHECK(PG(GetError, 0) == GL_NO_ERROR && check_range(call, target, 0, MiB + 1, src) == 0);
#endif
    CHECK(PG(DeleteBuffers, 1, (uintptr_t)&name) == 0);
    printf("PASS: buffer target=%x exact data/subdata/map/flush/bounds\n", target);
    fflush(stdout);
    usleep(600000);
    return 0;
}

int main(void) {
    void* lib = dlopen("/run/podish-gles-generated/libGLES_podish_thunks.so", 2);
    if (!lib) {
        printf("FAIL: %s\n", dlerror());
        return 1;
    }
    pg_call_type call = (pg_call_type)dlsym(lib, "pg_call");
    CHECK(call);
    uint32_t renderable = 0, present = 0;
    CHECK(PG(1, 2, (uintptr_t)&renderable, 0, 0, (uintptr_t)&present, 0, 1) == 2 && (present & 8));
    int context = PG(2, 0, 0, 3, 0), fd = open("/dev/podish-angle-webgpu", O_RDWR);
    uint32_t allocation[6] = {1, 1, 0, 96, 64, 1};
    CHECK(context > 0 && fd >= 0 && ioctl(fd, 0xc0185049ul, allocation) == 0);
    int surface = PG(18, 96, 64);
    CHECK(surface > 0 && PG(19, surface, fd) == 0 && PG(6, context, surface, surface) == 0);
    unsigned char* region = mmap(NULL, total + 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    unsigned char* expected = mmap(NULL, total, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(region != MAP_FAILED && expected != MAP_FAILED);
    // Unaligned Guest pointer crosses both Guest pages and pool allocations.
    CHECK(target_test(call, GL_ARRAY_BUFFER, region + 7, expected) == 0);
    CHECK(target_test(call, GL_PIXEL_UNPACK_BUFFER, region + 7, expected) == 0);
#ifdef PODISH_BUFFER_DIRECT_VALIDATION
    CHECK(target_test(call, GL_ELEMENT_ARRAY_BUFFER, region + 7, expected) == 0);
    CHECK(target_test(call, GL_UNIFORM_BUFFER, region + 7, expected) == 0);
#endif
    CHECK(munmap(region, total + 4096) == 0 && munmap(expected, total) == 0);
    close(fd);
    dlclose(lib);
    puts("PASS: actual Browser resident buffer wire");
    return 0;
}
