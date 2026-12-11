/*
 * Bounded deterministic ARM64 Alpine storage stress/profile probe.
 * All paths are within the explicitly mounted disposable /data volume.
 * Phases run in distinct guest processes; verify after remount and SIGKILL.
 */
#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <sys/xattr.h>
#include <time.h>
#include <unistd.h>

#define PAGE 4096
#define SMALL 512
#define GROUP 32
#define XATTR "user.podish.stress"

static void fail(const char* expression, int line) {
    fprintf(stderr, "STORAGE_STRESS_FAIL line=%d %s errno=%d (%s)\n", line, expression, errno, strerror(errno));
    exit(1);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x))                                                                                                      \
            fail(#x, __LINE__);                                                                                        \
    } while (0)

static uint64_t now_ns(void) {
    struct timespec ts;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &ts) == 0);
    return (uint64_t)ts.tv_sec * UINT64_C(1000000000) + (uint64_t)ts.tv_nsec;
}

static int u64cmp(const void* a, const void* b) {
    uint64_t aa = *(const uint64_t*)a, bb = *(const uint64_t*)b;
    return aa > bb ? 1 : aa < bb ? -1 : 0;
}

static void report(const char* name, uint64_t start, uint64_t ops, uint64_t bytes) {
    printf("STRESS_METRIC name=%s ops=%" PRIu64 " bytes=%" PRIu64 " elapsed_ns=%" PRIu64 "\n", name, ops, bytes,
           now_ns() - start);
    fflush(stdout);
}

static void report_lat(const char* name, uint64_t* samples, unsigned n) {
    CHECK(n > 0);
    qsort(samples, n, sizeof(*samples), u64cmp);
    uint64_t total = 0;
    for (unsigned i = 0; i < n; i++)
        total += samples[i];
    printf("STRESS_LATENCY name=%s count=%u mean_ns=%" PRIu64 " p50_ns=%" PRIu64 " p95_ns=%" PRIu64 " p99_ns=%" PRIu64
           " max_ns=%" PRIu64 "\n",
           name, n, total / n, samples[(n - 1) * 50 / 100], samples[(n - 1) * 95 / 100], samples[(n - 1) * 99 / 100],
           samples[n - 1]);
    fflush(stdout);
}

/* Cheap repeatable pattern; verify every byte, not only marker/size. */
static void fill(unsigned char* buf, size_t len, uint32_t id, uint32_t version) {
    uint32_t x = id * UINT32_C(2654435761) ^ version * UINT32_C(2246822519) ^ UINT32_C(0xa5f53dea);
    for (size_t i = 0; i < len; ++i) {
        x = x * UINT32_C(1664525) + UINT32_C(1013904223);
        buf[i] = (unsigned char)(x >> 24);
    }
}

static void pwrite_exact(int fd, const void* buf, size_t len, off_t offset) {
    const unsigned char* p = buf;
    while (len) {
        ssize_t n = pwrite(fd, p, len, offset);
        if (n < 0 && errno == EINTR)
            continue;
        CHECK(n > 0 && (size_t)n <= len);
        p += n;
        offset += n;
        len -= (size_t)n;
    }
}

static void pread_exact(int fd, void* buf, size_t len, off_t offset) {
    unsigned char* p = buf;
    while (len) {
        ssize_t n = pread(fd, p, len, offset);
        if (n < 0 && errno == EINTR)
            continue;
        CHECK(n > 0 && (size_t)n <= len);
        p += n;
        offset += n;
        len -= (size_t)n;
    }
}

static void sync_dir(const char* path) {
    int fd = open(path, O_RDONLY | O_DIRECTORY);
    CHECK(fd >= 0);
    CHECK(fsync(fd) == 0);
    CHECK(close(fd) == 0);
}

static void small_path(char* path, size_t size, unsigned id, char name) {
    CHECK(snprintf(path, size, "/data/tree/d%04u/%c%06u", id / GROUP, name, id) > 0);
}

static void setup(unsigned n) {
    unsigned char data[SMALL];
    uint64_t* times = calloc(n, sizeof(*times));
    CHECK(times != NULL);
    uint64_t start = now_ns();
    CHECK(mkdir("/data/tree", 0755) == 0);
    for (unsigned i = 0; i < n; ++i) {
        char path[128];
        if (i % GROUP == 0) {
            CHECK(snprintf(path, sizeof(path), "/data/tree/d%04u", i / GROUP) > 0);
            CHECK(mkdir(path, 0755) == 0);
        }
        small_path(path, sizeof(path), i, 'x');
        uint64_t file_start = now_ns();
        int fd = open(path, O_WRONLY | O_CREAT | O_EXCL, 0640);
        CHECK(fd >= 0);
        fill(data, sizeof(data), i, 0);
        pwrite_exact(fd, data, sizeof(data), 0);
        if (i % 16 == 0) {
            CHECK(fchown(fd, 1234, 2345) == 0);
            CHECK(fchmod(fd, 0640) == 0);
            CHECK(fsetxattr(fd, XATTR, data, 16, 0) == 0);
        }
        CHECK(close(fd) == 0);
        times[i] = now_ns() - file_start;
    }
    uint64_t sync_start = now_ns();
    sync();
    report("create_global_sync", sync_start, 1, 0);
    report("small_file_create", start, n, (uint64_t)n * SMALL);
    report_lat("create_close", times, n);
    free(times);
}

static unsigned random_page(unsigned i, unsigned pages) {
    /* Mib powers of two; odd multiplier gives a permutation. */
    return (unsigned)((uint64_t)i * UINT32_C(2654435761) % pages);
}

static void io_phase(unsigned mib) {
    unsigned pages = mib * 1024 * 1024 / PAGE;
    CHECK((pages & (pages - 1)) == 0);
    size_t len = (size_t)pages * PAGE;
    int fd = open("/data/block.bin", O_RDWR | O_CREAT | O_EXCL, 0600);
    CHECK(fd >= 0);
    unsigned char buf[16 * PAGE];
    uint64_t start = now_ns();
    for (unsigned i = 0; i < pages; i += 16) {
        unsigned n = pages - i < 16 ? pages - i : 16;
        for (unsigned k = 0; k < n; ++k)
            fill(buf + k * PAGE, PAGE, i + k, 0);
        pwrite_exact(fd, buf, n * PAGE, (off_t)i * PAGE);
    }
    CHECK(fsync(fd) == 0);
    report("sequential_write_fsync", start, pages, len);

    start = now_ns();
    for (unsigned i = 0; i < pages / 4; ++i) {
        unsigned p = random_page(i, pages);
        fill(buf, PAGE, p, 1);
        pwrite_exact(fd, buf, PAGE, (off_t)p * PAGE);
    }
    CHECK(fdatasync(fd) == 0);
    report("random_page_write_fdatasync", start, pages / 4, len / 4);

    start = now_ns();
    unsigned char* map = mmap(NULL, len, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    CHECK(map != MAP_FAILED);
    for (unsigned i = 3; i < pages; i += 8)
        fill(map + (size_t)i * PAGE, PAGE, i, 2);
    CHECK(msync(map, len, MS_SYNC) == 0);
    CHECK(munmap(map, len) == 0);
    CHECK(fsync(fd) == 0);
    CHECK(close(fd) == 0);
    report("mmap_dirty_msync_fsync", start, pages / 8, len / 8);
}

static void hot_file(unsigned ops, unsigned cadence) {
    char path[128];
    CHECK(snprintf(path, sizeof(path), "/data/hot-%u", cadence) > 0);
    int fd = open(path, O_RDWR | O_CREAT | O_EXCL, 0600);
    CHECK(fd >= 0);
    uint64_t* times = calloc(ops, sizeof(*times));
    CHECK(times != NULL);
    unsigned samples = 0;
    uint64_t start = now_ns();
    for (unsigned i = 1; i <= ops; ++i) {
        unsigned char buf[PAGE];
        fill(buf, PAGE, cadence, i);
        pwrite_exact(fd, buf, PAGE, 0);
        if ((i % cadence == 0) || i == ops) {
            uint64_t then = now_ns();
            CHECK(fsync(fd) == 0);
            times[samples++] = now_ns() - then;
        }
    }
    CHECK(close(fd) == 0);
    report("hot_overwrite", start, ops, (uint64_t)PAGE * ops);
    report_lat("hot_fsync", times, samples);
    free(times);
}

static void churn(unsigned n) {
    uint64_t start = now_ns(), count = 0;
    for (unsigned i = 0; i < n; ++i) {
        char src[128], dst[128];
        small_path(src, sizeof(src), i, 'x');
        if (i % 4 == 0) {
            small_path(dst, sizeof(dst), i, 'r');
            CHECK(rename(src, dst) == 0);
            count++;
        } else if (i % 4 == 1) {
            /* Exercise open-unlinked lifetime repeatedly. */
            int fd = open(src, O_RDONLY);
            CHECK(fd >= 0);
            CHECK(unlink(src) == 0);
            unsigned char bytes[SMALL], expected[SMALL];
            pread_exact(fd, bytes, sizeof(bytes), 0);
            fill(expected, sizeof(expected), i, 0);
            CHECK(memcmp(bytes, expected, sizeof(bytes)) == 0);
            CHECK(close(fd) == 0);
            count++;
        } else if (i % 16 == 2) {
            small_path(dst, sizeof(dst), i, 'h');
            CHECK(link(src, dst) == 0);
            count++;
        } else if (i % 16 == 3) {
            char target[24];
            CHECK(snprintf(target, sizeof(target), "x%06u", i) > 0);
            small_path(dst, sizeof(dst), i, 's');
            CHECK(symlink(target, dst) == 0);
            count++;
        }
    }
    sync();
    report("namespace_churn_sync", start, count, 0);
}

static void verify_tree(unsigned n) {
    uint64_t start = now_ns(), count = 0, bytes = 0;
    unsigned char data[SMALL], expected[SMALL], xa[16];
    for (unsigned i = 0; i < n; ++i) {
        char path[128], alias[128];
        struct stat st, alias_st;
        small_path(path, sizeof(path), i, 'x');
        if (i % 4 == 0 || i % 4 == 1) {
            CHECK(lstat(path, &st) < 0 && errno == ENOENT);
            if (i % 4 == 1)
                continue;
            small_path(path, sizeof(path), i, 'r');
        }
        int fd = open(path, O_RDONLY);
        CHECK(fd >= 0);
        CHECK(fstat(fd, &st) == 0 && st.st_size == SMALL && (st.st_mode & 0777) == 0640);
        fill(expected, sizeof(expected), i, 0);
        pread_exact(fd, data, sizeof(data), 0);
        CHECK(memcmp(data, expected, sizeof(data)) == 0);
        if (i % 16 == 0) {
            CHECK(st.st_uid == 1234 && st.st_gid == 2345);
            CHECK(fgetxattr(fd, XATTR, xa, sizeof(xa)) == 16);
            CHECK(memcmp(xa, expected, sizeof(xa)) == 0);
        }
        if (i % 16 == 2) {
            small_path(alias, sizeof(alias), i, 'h');
            CHECK(lstat(alias, &alias_st) == 0 && alias_st.st_ino == st.st_ino && st.st_nlink == 2);
        }
        if (i % 16 == 3) {
            char target[24], linkname[24];
            CHECK(snprintf(target, sizeof(target), "x%06u", i) > 0);
            small_path(alias, sizeof(alias), i, 's');
            ssize_t len = readlink(alias, linkname, sizeof(linkname));
            CHECK(len == (ssize_t)strlen(target) && memcmp(target, linkname, len) == 0);
        }
        CHECK(close(fd) == 0);
        count++;
        bytes += SMALL;
    }
    for (unsigned i = 0; i < n; i += GROUP) {
        char dir[128];
        CHECK(snprintf(dir, sizeof(dir), "/data/tree/d%04u", i / GROUP) > 0);
        unsigned want = 0, actual = 0, upper = i + GROUP < n ? i + GROUP : n;
        for (unsigned j = i; j < upper; ++j) {
            if (j % 4 != 1)
                want++;
            if (j % 16 == 2 || j % 16 == 3)
                want++;
        }
        DIR* d = opendir(dir);
        CHECK(d != NULL);
        struct dirent* entry;
        errno = 0;
        while ((entry = readdir(d)) != NULL) {
            if (strcmp(entry->d_name, ".") && strcmp(entry->d_name, ".."))
                actual++;
        }
        CHECK(errno == 0 && actual == want);
        CHECK(closedir(d) == 0);
    }
    report("verify_tree", start, count, bytes);
}

static void verify_io(unsigned mib) {
    unsigned pages = mib * 1024 * 1024 / PAGE;
    unsigned char* versions = calloc(pages, 1);
    CHECK(versions != NULL);
    for (unsigned i = 0; i < pages / 4; ++i)
        versions[random_page(i, pages)] = 1;
    for (unsigned i = 3; i < pages; i += 8)
        versions[i] = 2;
    uint64_t start = now_ns();
    int fd = open("/data/block.bin", O_RDONLY);
    CHECK(fd >= 0);
    struct stat st;
    CHECK(fstat(fd, &st) == 0 && st.st_size == (off_t)pages * PAGE);
    unsigned char data[16 * PAGE], want[PAGE];
    for (unsigned i = 0; i < pages; i += 16) {
        unsigned n = pages - i < 16 ? pages - i : 16;
        pread_exact(fd, data, n * PAGE, (off_t)i * PAGE);
        for (unsigned k = 0; k < n; ++k) {
            fill(want, PAGE, i + k, versions[i + k]);
            CHECK(memcmp(want, data + k * PAGE, PAGE) == 0);
        }
    }
    CHECK(close(fd) == 0);
    free(versions);
    report("verify_block", start, pages, (uint64_t)pages * PAGE);
}

static void verify_hot(unsigned ops, unsigned cadence) {
    char path[128];
    CHECK(snprintf(path, sizeof(path), "/data/hot-%u", cadence) > 0);
    int fd = open(path, O_RDONLY);
    CHECK(fd >= 0);
    unsigned char data[PAGE], want[PAGE];
    pread_exact(fd, data, PAGE, 0);
    fill(want, PAGE, cadence, ops);
    CHECK(memcmp(want, data, PAGE) == 0);
    CHECK(close(fd) == 0);
}

static void crash_phase(unsigned iteration) {
    char path[128];
    CHECK(snprintf(path, sizeof(path), "/data/durable-%u", iteration) > 0);
    int fd = open(path, O_CREAT | O_EXCL | O_RDWR, 0600);
    CHECK(fd >= 0);
    unsigned char data[PAGE];
    fill(data, PAGE, iteration, 99);
    pwrite_exact(fd, data, PAGE, 0);
    CHECK(fsync(fd) == 0);
    CHECK(close(fd) == 0);
    sync_dir("/data");
    sync();
    printf("CRASH_COMMIT_ACK iteration=%u\n", iteration);
    fflush(stdout);
    CHECK(snprintf(path, sizeof(path), "/data/volatile-%u", iteration) > 0);
    fd = open(path, O_CREAT | O_EXCL | O_RDWR, 0600);
    CHECK(fd >= 0);
    printf("CRASH_ARMED iteration=%u\n", iteration);
    fflush(stdout);
    /* Host kills an owned process during this bounded loop or after it pauses.
       Volatile file state is intentionally not part of the durability oracle. */
    for (unsigned i = 0; i < 512; ++i) {
        fill(data, PAGE, iteration, i);
        pwrite_exact(fd, data, PAGE, 0);
        CHECK(fsync(fd) == 0);
    }
    CHECK(close(fd) == 0);
    for (;;)
        pause();
}

static void recover_phase(unsigned n, unsigned mib, unsigned ops, unsigned iteration) {
    verify_tree(n);
    verify_io(mib);
    verify_hot(ops, 1);
    verify_hot(ops, 32);
    for (unsigned j = 1; j <= iteration; ++j) {
        char path[128];
        CHECK(snprintf(path, sizeof(path), "/data/durable-%u", j) > 0);
        int fd = open(path, O_RDONLY);
        CHECK(fd >= 0);
        unsigned char data[PAGE], want[PAGE];
        pread_exact(fd, data, PAGE, 0);
        fill(want, PAGE, j, 99);
        CHECK(memcmp(want, data, PAGE) == 0);
        CHECK(close(fd) == 0);
    }
    printf("CRASH_RECOVER_VERIFIED iteration=%u\n", iteration);
}

static void quota_fill(void) {
    unsigned char page[PAGE], data[PAGE];
    uint64_t start = now_ns();
    for (unsigned i = 0; i < 64; ++i) {
        char path[64];
        snprintf(path, sizeof(path), "/data/q%03u", i);
        int fd = open(path, O_CREAT | O_EXCL | O_RDWR, 0600);
        CHECK(fd >= 0);
        fill(page, PAGE, i, 0);
        pwrite_exact(fd, page, PAGE, 0);
        CHECK(close(fd) == 0);
    }
    int held = open("/data/q000", O_RDWR);
    CHECK(held >= 0);
    CHECK(link("/data/q000", "/data/qalias") == 0);
    CHECK(unlink("/data/qalias") == 0);
    CHECK(unlink("/data/q000") == 0);
    int extra = open("/data/extra", O_CREAT | O_EXCL | O_RDWR, 0600);
    CHECK(extra >= 0);
    fill(page, PAGE, 0, 0);
    pread_exact(held, data, PAGE, 0);
    CHECK(memcmp(page, data, PAGE) == 0);
    CHECK(pwrite(extra, page, 1, 0) == -1 && errno == ENOSPC);
    CHECK(close(held) == 0);
    fill(page, PAGE, 99, 0);
    pwrite_exact(extra, page, PAGE, 0);
    CHECK(pwrite(extra, page, 1, PAGE) == -1 && errno == ENOSPC);
    CHECK(fsync(extra) == 0);
    CHECK(close(extra) == 0);
    sync();
    report("quota_fill_and_open_unlinked", start, 65, 64 * PAGE);
}

static void quota_shrink(void) {
    unsigned char page[PAGE], data[PAGE];
    uint64_t start = now_ns();
    int fd = open("/data/extra", O_RDWR);
    CHECK(fd >= 0);
    fill(page, PAGE, 99, 0);
    pread_exact(fd, data, PAGE, 0);
    CHECK(memcmp(page, data, PAGE) == 0);
    CHECK(pwrite(fd, page, 1, PAGE) == -1 && errno == ENOSPC);
    fill(page, PAGE, 100, 0);
    pwrite_exact(fd, page, PAGE, 0);
    CHECK(close(fd) == 0);
    for (unsigned i = 1; i <= 33; ++i) {
        char path[64];
        snprintf(path, sizeof(path), "/data/q%03u", i);
        CHECK(unlink(path) == 0);
    }
    fd = open("/data/shrink-reclaim", O_CREAT | O_EXCL | O_RDWR, 0600);
    CHECK(fd >= 0);
    pwrite_exact(fd, page, PAGE, 0);
    CHECK(pwrite(fd, page, 1, PAGE) == -1 && errno == ENOSPC);
    CHECK(fsync(fd) == 0);
    CHECK(close(fd) == 0);
    sync();
    report("quota_shrink_and_reclaim", start, 34, 2 * PAGE);
}

static unsigned parse(const char* s, unsigned limit) {
    char* end;
    unsigned long result = strtoul(s, &end, 10);
    CHECK(*s && !*end && result >= 1 && result <= limit);
    return (unsigned)result;
}

int main(int argc, char** argv) {
    CHECK(argc >= 2);
    const char* phase = argv[1];
    if (!strcmp(phase, "setup") && argc == 3)
        setup(parse(argv[2], 8192));
    else if (!strcmp(phase, "io") && argc == 3)
        io_phase(parse(argv[2], 64));
    else if (!strcmp(phase, "hot") && argc == 4)
        hot_file(parse(argv[2], 512), parse(argv[3], 512));
    else if (!strcmp(phase, "churn") && argc == 3)
        churn(parse(argv[2], 8192));
    else if (!strcmp(phase, "verify") && argc == 5) {
        verify_tree(parse(argv[2], 8192));
        verify_io(parse(argv[3], 64));
        verify_hot(parse(argv[4], 512), 1);
        verify_hot(parse(argv[4], 512), 32);
    } else if (!strcmp(phase, "crash") && argc == 3)
        crash_phase(parse(argv[2], 8));
    else if (!strcmp(phase, "recover") && argc == 6)
        recover_phase(parse(argv[2], 8192), parse(argv[3], 64), parse(argv[4], 512), parse(argv[5], 8));
    else if (!strcmp(phase, "quota-fill") && argc == 2)
        quota_fill();
    else if (!strcmp(phase, "quota-shrink") && argc == 2)
        quota_shrink();
    else
        CHECK(0);
    printf("STORAGE_STRESS_PASS phase=%s\n", phase);
    return 0;
}
