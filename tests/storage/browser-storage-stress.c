/* Bounded, deterministic Alpine/AArch64 guest storage benchmark.
 * "write" prepares one volume; "recover" validates after an abrupt worker loss.
 * Every timing is guest CLOCK_MONOTONIC, not guest CPU time. */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

#define BLOCK 4096
#define ROOT "/data/stress"
static void die(const char* expr) {
    fprintf(stderr, "STRESS_FAIL %s errno=%d (%s)\n", expr, errno, strerror(errno));
    exit(1);
}
#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr))                                                                                                   \
            die(#expr);                                                                                                \
    } while (0)

static uint64_t now_ns(void) {
    struct timespec ts;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &ts) == 0);
    return (uint64_t)ts.tv_sec * 1000000000 + ts.tv_nsec;
}
static void report(const char* name, uint64_t start, unsigned n, uint64_t bytes) {
    printf("STRESS_METRIC %s %" PRIu64 " %u %" PRIu64 "\n", name, (now_ns() - start) / 1000, n, bytes);
    fflush(stdout);
}
/* deterministic bytes including index and version; verify complete file */
static void pattern(unsigned char* buf, unsigned idx, unsigned version) {
    uint32_t state = idx + 17 + version * 65537u;
    for (unsigned i = 0; i < BLOCK; ++i) {
        state = state * 1664525u + 1013904223u;
        buf[i] = state >> 24;
    }
}
static void pwrite_exact(int fd, const unsigned char* buf, off_t offset) {
    size_t done = 0;
    while (done < BLOCK) {
        ssize_t n = pwrite(fd, buf + done, BLOCK - done, offset + (off_t)done);
        CHECK(n > 0);
        done += n;
    }
}
static void pread_exact(int fd, unsigned char* buf, off_t offset) {
    size_t done = 0;
    while (done < BLOCK) {
        ssize_t n = pread(fd, buf + done, BLOCK - done, offset + (off_t)done);
        CHECK(n > 0);
        done += n;
    }
}
static void file_name(char* path, size_t len, unsigned i, int renamed) {
    snprintf(path, len, ROOT "/small/%s%05u", renamed ? "r" : "f", i);
}
static unsigned random_block(unsigned i, unsigned blocks) {
    return (i * 65537u + 13) % blocks;
}
static void write_phase(unsigned blocks, unsigned files, unsigned updates, int crash) {
    unsigned char buf[BLOCK];
    CHECK(mkdir(ROOT, 0700) == 0);
    CHECK(mkdir(ROOT "/small", 0700) == 0);
    int fd = open(ROOT "/seq", O_CREAT | O_EXCL | O_RDWR, 0600);
    CHECK(fd >= 0);
    uint64_t start = now_ns();
    for (unsigned i = 0; i < blocks; i++) {
        pattern(buf, i, 0);
        pwrite_exact(fd, buf, (off_t)i * BLOCK);
    }
    report("seq_write", start, blocks, (uint64_t)blocks * BLOCK);
    start = now_ns();
    CHECK(fsync(fd) == 0);
    report("seq_fsync", start, 1, 0);
    start = now_ns();
    for (unsigned i = 0; i < updates; i++) {
        unsigned j = random_block(i, blocks);
        pattern(buf, j, i + 1);
        pwrite_exact(fd, buf, (off_t)j * BLOCK);
    }
    report("random_write", start, updates, (uint64_t)updates * BLOCK);
    start = now_ns();
    CHECK(fsync(fd) == 0);
    report("random_fsync", start, 1, 0);
    start = now_ns();
    unsigned char* mapped = mmap(NULL, (size_t)blocks * BLOCK, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    CHECK(mapped != MAP_FAILED);
    for (unsigned i = 0; i < blocks; i += 17)
        mapped[(size_t)i * BLOCK + 11] = 0xAB;
    report("mmap_dirty", start, (blocks + 16) / 17, (blocks + 16) / 17);
    start = now_ns();
    CHECK(msync(mapped, (size_t)blocks * BLOCK, MS_SYNC) == 0);
    CHECK(munmap(mapped, (size_t)blocks * BLOCK) == 0);
    report("mmap_msync", start, 1, 0);
    CHECK(close(fd) == 0);
    char path[128], target[128];
    start = now_ns();
    for (unsigned i = 0; i < files; i++) {
        file_name(path, sizeof path, i, 0);
        fd = open(path, O_CREAT | O_EXCL | O_RDWR, 0600);
        CHECK(fd >= 0);
        pattern(buf, i, 2);
        pwrite_exact(fd, buf, 0);
        CHECK(close(fd) == 0);
    }
    report("small_create", start, files, (uint64_t)files * BLOCK);
    int dir = open(ROOT "/small", O_RDONLY | O_DIRECTORY);
    CHECK(dir >= 0);
    start = now_ns();
    CHECK(fsync(dir) == 0);
    report("small_dir_fsync", start, 1, 0);
    const unsigned sync_count = files < 64 ? files : 64;
    start = now_ns();
    for (unsigned i = 0; i < sync_count; i++) {
        file_name(path, sizeof path, i, 0);
        fd = open(path, O_RDWR);
        CHECK(fd >= 0);
        pattern(buf, i, 3);
        pwrite_exact(fd, buf, 0);
        CHECK(fsync(fd) == 0);
        CHECK(close(fd) == 0);
    }
    report("small_individual_fsync", start, sync_count, (uint64_t)sync_count * BLOCK);
    start = now_ns();
    for (unsigned i = 0; i < files / 4; i++) {
        file_name(path, sizeof path, i, 0);
        file_name(target, sizeof target, i, 1);
        CHECK(rename(path, target) == 0);
    }
    for (unsigned i = files / 4; i < files / 2; i++) {
        file_name(path, sizeof path, i, 0);
        CHECK(unlink(path) == 0);
    }
    report("rename_unlink", start, 2 * (files / 4), 0);
    start = now_ns();
    CHECK(fsync(dir) == 0);
    CHECK(close(dir) == 0);
    report("namespace_fsync", start, 1, 0);
    int root = open(ROOT, O_RDONLY | O_DIRECTORY);
    CHECK(root >= 0);
    CHECK(fsync(root) == 0);
    CHECK(close(root) == 0);
    puts("STRESS_DURABLE_READY");
    fflush(stdout);
    if (crash) {
        /* Do not gracefully stop. The harness terminates the owned worker now. */
        for (;;)
            sleep(1);
    }
}
static void recover(unsigned blocks, unsigned files, unsigned updates) {
    unsigned* versions = calloc(blocks, sizeof(*versions));
    CHECK(versions != NULL);
    for (unsigned i = 0; i < updates; i++)
        versions[random_block(i, blocks)] = i + 1;
    unsigned char buf[BLOCK], expected[BLOCK];
    int fd = open(ROOT "/seq", O_RDONLY);
    CHECK(fd >= 0);
    struct stat st;
    CHECK(fstat(fd, &st) == 0 && st.st_size == (off_t)blocks * BLOCK);
    uint64_t start = now_ns();
    for (unsigned i = 0; i < blocks; i++) {
        pread_exact(fd, buf, (off_t)i * BLOCK);
        pattern(expected, i, versions[i]);
        if (i % 17 == 0)
            expected[11] = 0xAB;
        CHECK(memcmp(buf, expected, BLOCK) == 0);
    }
    report("seq_verify", start, blocks, (uint64_t)blocks * BLOCK);
    start = now_ns();
    for (unsigned i = 0; i < updates; i++) {
        unsigned j = random_block(i, blocks);
        pread_exact(fd, buf, (off_t)j * BLOCK);
        pattern(expected, j, versions[j]);
        if (j % 17 == 0)
            expected[11] = 0xAB;
        CHECK(memcmp(buf, expected, BLOCK) == 0);
    }
    report("random_verify", start, updates, (uint64_t)updates * BLOCK);
    CHECK(close(fd) == 0);
    free(versions);
    char path[128];
    start = now_ns();
    unsigned present = 0;
    for (unsigned i = 0; i < files; i++) {
        file_name(path, sizeof path, i, i < files / 4);
        fd = open(path, O_RDONLY);
        if (i >= files / 4 && i < files / 2) {
            CHECK(fd < 0 && errno == ENOENT);
            continue;
        }
        CHECK(fd >= 0);
        CHECK(fstat(fd, &st) == 0 && st.st_size == BLOCK);
        pread_exact(fd, buf, 0);
        pattern(expected, i, i < 64 ? 3 : 2);
        CHECK(memcmp(buf, expected, BLOCK) == 0);
        CHECK(close(fd) == 0);
        present++;
    }
    report("small_verify", start, files, (uint64_t)present * BLOCK);
    puts("STRESS_RECOVERY_PASS");
}
int main(int argc, char** argv) {
    CHECK(argc == 5);
    unsigned blocks = (unsigned)strtoul(argv[2], 0, 10), files = (unsigned)strtoul(argv[3], 0, 10),
             updates = (unsigned)strtoul(argv[4], 0, 10);
    CHECK(blocks >= 32 && blocks <= 16384 && files >= 4 && files <= 4096 && files % 4 == 0 && updates <= 8192);
    if (!strcmp(argv[1], "write") || !strcmp(argv[1], "crash"))
        write_phase(blocks, files, updates, !strcmp(argv[1], "crash"));
    else if (!strcmp(argv[1], "recover"))
        recover(blocks, files, updates);
    else
        return 2;
    return 0;
}
