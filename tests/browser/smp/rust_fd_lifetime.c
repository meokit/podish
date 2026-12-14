#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <unistd.h>

// The source and seven sparse copies fit the eight per-table grants.
enum { Threads = 7, Iterations = 128, Page = 4096, Size = 4 * Page, Width = 64 };
static unsigned char pages[Size], larger[Size + Page];
static pthread_barrier_t gate;
static int source, replacement;
static uint32_t hashes[Threads];

static void check(int ok, int line) {
    if (!ok) {
        fprintf(stderr, "lifetime check failed at line %d (errno=%d)\n", line, errno);
        _Exit(1);
    }
}
#define CHECK(expr) check((expr), __LINE__)

static int create(const char* name, unsigned char* data, size_t size, int seed) {
    for (size_t i = 0; i < size; ++i)
        data[i] = seed + 17 * i + 41 * (i / Page);
    int fd = memfd_create(name, MFD_CLOEXEC);
    CHECK(fd >= 0 && write(fd, data, size) == (ssize_t)size);
    CHECK(lseek(fd, seed, SEEK_SET) == seed);
    return fd;
}

static uint32_t probe(int fd, const unsigned char* data, size_t size, size_t pos, uint32_t hash) {
    // Keep the destination in one stack page, independently of source boundaries.
    _Alignas(64) unsigned char buf[Width];
    memset(buf, 0xcc, Width);
    size_t len = size - pos < Width ? size - pos : Width;
    CHECK(syscall(SYS_pread64, fd, buf, Width, pos) == (ssize_t)len);
    CHECK(!memcmp(buf, data + pos, len));
    for (size_t i = len; i < Width; ++i)
        CHECK(buf[i] == 0xcc);
    for (size_t i = 0; i < len; ++i)
        hash = (hash ^ buf[i]) * 16777619u;
    return hash;
}

static void* worker(void* arg) {
    int id = (int)(uintptr_t)arg;
    int slot = 700 + id;
    uint32_t hash = 2166136261u;
    pthread_barrier_wait(&gate);
    for (int i = 0; i < Iterations; ++i) {
        size_t boundary = Page * (1 + (i + id) % 3);
        hash = probe(source, pages, Size, boundary + i, hash);
        hash = probe(source, pages, Size, boundary - 23, hash);
        hash = probe(source, pages, Size, Size - 17, hash);
        hash = probe(source, pages, Size, Size, hash);
    }

    // lseek returns through the owner before close. Reuse that exact number
    // with new flags in the same thread while the anchor stays open.
    pthread_barrier_wait(&gate);
    for (int i = 0; i < Iterations; ++i) {
        CHECK(syscall(SYS_fcntl, source, F_DUPFD, slot) == slot);
        CHECK(lseek(slot, 0, SEEK_CUR) == 43);
        CHECK(syscall(SYS_fcntl, slot, F_GETFD, 0) == 0);
        CHECK(syscall(SYS_close, slot) == 0);
        CHECK(syscall(SYS_fcntl, source, F_DUPFD_CLOEXEC, slot) == slot);
        CHECK(syscall(SYS_fcntl, slot, F_GETFD, 0) == FD_CLOEXEC);
        CHECK(syscall(SYS_close, slot) == 0);
    }
    CHECK(syscall(SYS_close, slot) == -1 && errno == EBADF);
    CHECK(syscall(SYS_fcntl, source, F_DUPFD, slot) == slot);
    CHECK(lseek(slot, 0, SEEK_CUR) == 43);
    pthread_barrier_wait(&gate);
    if (!id)
        CHECK(dup3(replacement, source, O_CLOEXEC) == source);
    pthread_barrier_wait(&gate);

    // The former anchor now points to a larger file. A fifth-page access
    // must use the owner even when the request begins inside page four.
    hash = probe(source, larger, sizeof(larger), Size - 13, hash);
    hash = probe(source, larger, sizeof(larger), Size + 31, hash);
    hash = probe(slot, pages, Size, Size - 13, hash);
    CHECK(lseek(slot, 0, SEEK_CUR) == 43 && lseek(source, 0, SEEK_CUR) == 97);
    CHECK(syscall(SYS_close, slot) == 0);
    CHECK(syscall(SYS_fcntl, source, F_DUPFD, slot) == slot);
    hash = probe(slot, larger, sizeof(larger), Size + 31, hash);
    CHECK(syscall(SYS_close, slot) == 0);
    hashes[id] = hash;
    return NULL;
}

int main(void) {
    source = create("four-pages", pages, sizeof(pages), 43);
    replacement = create("five-pages", larger, sizeof(larger), 97);
    CHECK(pthread_barrier_init(&gate, NULL, Threads) == 0);
    pthread_t threads[Threads];
    for (int i = 0; i < Threads; ++i)
        CHECK(pthread_create(&threads[i], NULL, worker, (void*)(uintptr_t)i) == 0);
    uint32_t hash = 0;
    for (int i = 0; i < Threads; ++i) {
        CHECK(pthread_join(threads[i], NULL) == 0);
        hash = hash * 31 + hashes[i];
    }
    CHECK(close(replacement) == 0);
    CHECK(lseek(source, 0, SEEK_CUR) == 97 && close(source) == 0);
    printf("rust-fd-lifetime-ok cpus=%ld checksum=%08x\n", sysconf(_SC_NPROCESSORS_ONLN), hash);
    return 0;
}
