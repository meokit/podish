#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/file.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/statvfs.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <sys/xattr.h>
#include <time.h>
#include <unistd.h>

/* A bounded client of an actual mounted Linux userspace filesystem. */
static const char* root;
static const char* phase;
static void failure(const char* check, int line) {
    fprintf(stderr, "FUSE_CLIENT_FAIL phase=%s line=%d check=%s errno=%d (%s)\n", phase, line, check, errno,
            strerror(errno));
    exit(1);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x))                                                                                                      \
            failure(#x, __LINE__);                                                                                     \
    } while (0)

static void name(char path[PATH_MAX], const char* suffix) {
    int n = snprintf(path, PATH_MAX, "%s/%s", root, suffix);
    CHECK(n > 0 && n < PATH_MAX);
}
static int open_file(const char* suffix, int flags) {
    char path[PATH_MAX];
    name(path, suffix);
    int fd = open(path, flags, 0640);
    CHECK(fd >= 0);
    return fd;
}
static void expect_contents(int fd, const char* expected) {
    char data[64];
    size_t n = strlen(expected);
    CHECK(n < sizeof(data));
    CHECK(pread(fd, data, n, 0) == (ssize_t)n);
    CHECK(memcmp(data, expected, n) == 0);
}
static void basic(void) {
    char path[PATH_MAX];
    int fd = open_file("basic", O_CREAT | O_EXCL | O_RDWR);
    CHECK(write(fd, "podish-fuse", 11) == 11);
    expect_contents(fd, "podish-fuse");
    CHECK(close(fd) == 0);
    fd = open_file("basic", O_RDONLY);
    expect_contents(fd, "podish-fuse");
    CHECK(close(fd) == 0);
    name(path, "basic");
    struct stat st;
    CHECK(stat(path, &st) == 0 && S_ISREG(st.st_mode) && st.st_size == 11);
    CHECK(unlink(path) == 0);
    CHECK(stat(path, &st) == -1 && errno == ENOENT);
}
static void namespace_ops(void) {
    char dir[PATH_MAX], a[PATH_MAX], b[PATH_MAX], hard[PATH_MAX], sym[PATH_MAX];
    name(dir, "dir");
    name(a, "dir/a");
    name(b, "dir/b");
    name(hard, "dir/hard");
    name(sym, "dir/sym");
    CHECK(mkdir(dir, 0755) == 0);
    int fd = open_file("dir/a", O_CREAT | O_EXCL | O_RDWR);
    CHECK(write(fd, "namespace", 9) == 9);
    CHECK(rename(a, b) == 0);
    expect_contents(fd, "namespace");
    CHECK(link(b, hard) == 0);
    struct stat fst, hst;
    CHECK(stat(b, &fst) == 0 && stat(hard, &hst) == 0);
    CHECK(fst.st_ino == hst.st_ino && hst.st_nlink == 2);
    CHECK(symlink("b", sym) == 0);
    char target[32];
    CHECK(readlink(sym, target, sizeof(target)) == 1 && target[0] == 'b');
    DIR* stream = opendir(dir);
    CHECK(stream != NULL);
    int found = 0;
    struct dirent* de;
    while ((de = readdir(stream)) != NULL) {
        if (!strcmp(de->d_name, "b"))
            found |= 1;
        else if (!strcmp(de->d_name, "hard"))
            found |= 2;
        else if (!strcmp(de->d_name, "sym"))
            found |= 4;
    }
    CHECK(closedir(stream) == 0 && found == 7);
    CHECK(unlink(hard) == 0);
    CHECK(unlink(b) == 0);
    expect_contents(fd, "namespace");
    CHECK(close(fd) == 0);
    CHECK(unlink(sym) == 0 && rmdir(dir) == 0);
}
static void metadata(void) {
    char path[PATH_MAX];
    name(path, "metadata");
    int fd = open_file("metadata", O_CREAT | O_EXCL | O_RDWR);
    CHECK(write(fd, "metadata", 8) == 8);
    CHECK(fchmod(fd, 0600) == 0);
    CHECK(fchown(fd, 1234, 2345) == 0);
    struct stat st;
    CHECK(fstat(fd, &st) == 0 && (st.st_mode & 0777) == 0600);
    CHECK(st.st_uid == 1234 && st.st_gid == 2345);
    struct timespec ts[2] = {{123456789, 0}, {123456789, 0}};
    CHECK(futimens(fd, ts) == 0);
    CHECK(fstat(fd, &st) == 0 && st.st_mtime == 123456789);
    CHECK(fsetxattr(fd, "user.podish", "attribute", 9, 0) == 0);
    char buf[32];
    CHECK(fgetxattr(fd, "user.podish", buf, sizeof(buf)) == 9 && !memcmp(buf, "attribute", 9));
    CHECK(flistxattr(fd, buf, sizeof(buf)) > 0);
    CHECK(fremovexattr(fd, "user.podish") == 0);
    CHECK(ftruncate(fd, 2) == 0);
    CHECK(fsync(fd) == 0);
    CHECK(close(fd) == 0);
    CHECK(unlink(path) == 0);
}
static void mapped(void) {
    char path[PATH_MAX];
    name(path, "mapped");
    int fd = open_file("mapped", O_CREAT | O_EXCL | O_RDWR);
    CHECK(ftruncate(fd, 8192) == 0);
    char* mapping = mmap(NULL, 8192, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    CHECK(mapping != MAP_FAILED);
    memcpy(mapping + 4094, "mmap", 4);
    CHECK(msync(mapping, 8192, MS_SYNC) == 0);
    CHECK(munmap(mapping, 8192) == 0);
    char bytes[4];
    CHECK(pread(fd, bytes, sizeof(bytes), 4094) == 4 && !memcmp(bytes, "mmap", 4));
    CHECK(close(fd) == 0 && unlink(path) == 0);
}
static void mapped_read(void) {
    char path[PATH_MAX];
    name(path, "mapped-read");
    int fd = open_file("mapped-read", O_CREAT | O_EXCL | O_RDWR);
    CHECK(ftruncate(fd, 8192) == 0);
    CHECK(pwrite(fd, "mapping", 7, 4093) == 7);
    CHECK(fsync(fd) == 0 && close(fd) == 0);
    fd = open_file("mapped-read", O_RDONLY);
    char* shared = mmap(NULL, 8192, PROT_READ, MAP_SHARED, fd, 0);
    CHECK(shared != MAP_FAILED && close(fd) == 0);
    CHECK(!memcmp(shared + 4093, "mapping", 7));
    // Same guest FUSE file is changed through normal daemon-mediated write.
    // Clean mapped pages must refault, not return stale backing bytes.
    fd = open_file("mapped-read", O_RDWR);
    CHECK(pwrite(fd, "changed", 7, 4093) == 7);
    CHECK(!memcmp(shared + 4093, "changed", 7));
    CHECK(pwrite(fd, "mapping", 7, 4093) == 7 && close(fd) == 0);
    CHECK(munmap(shared, 8192) == 0);
    fd = open_file("mapped-read", O_RDONLY);
    char* mapping = mmap(NULL, 8192, PROT_READ | PROT_WRITE, MAP_PRIVATE, fd, 0);
    CHECK(mapping != MAP_FAILED);
    // Force both cold mapped pages after the original guest FD is closed.
    CHECK(close(fd) == 0);
    CHECK(!memcmp(mapping + 4093, "mapping", 7));
    mapping[4096] = 'X';
    CHECK(mapping[4096] == 'X');
    CHECK(munmap(mapping, 8192) == 0);
    fd = open_file("mapped-read", O_RDONLY);
    char bytes[7];
    CHECK(pread(fd, bytes, sizeof(bytes), 4093) == 7 && !memcmp(bytes, "mapping", 7));
    CHECK(close(fd) == 0 && unlink(path) == 0);
}
static void permissions(void) {
    char path[PATH_MAX];
    name(path, "private");
    int fd = open_file("private", O_CREAT | O_EXCL | O_WRONLY);
    CHECK(write(fd, "p", 1) == 1);
    CHECK(fchmod(fd, 0600) == 0);
    CHECK(fchown(fd, 10001, 10001) == 0);
    CHECK(close(fd) == 0);
    // The mount uses both allow_other and default_permissions: confirm
    // the owner can read through the real FUSE mount, while an unrelated
    // guest UID is denied by the mode bits.
    pid_t owner = fork();
    CHECK(owner >= 0);
    if (owner == 0) {
        if (setgid(10001) != 0 || setuid(10001) != 0)
            _exit(2);
        int mine = open(path, O_RDONLY);
        char value;
        if (mine < 0 || read(mine, &value, 1) != 1 || value != 'p')
            _exit(3);
        close(mine);
        _exit(0);
    }
    int owner_status;
    CHECK(waitpid(owner, &owner_status, 0) == owner && WIFEXITED(owner_status) && WEXITSTATUS(owner_status) == 0);
    pid_t child = fork();
    CHECK(child >= 0);
    if (child == 0) {
        if (setgid(10002) != 0 || setuid(10002) != 0)
            _exit(2);
        int other = open(path, O_RDONLY);
        if (other >= 0) {
            close(other);
            _exit(3);
        }
        _exit(errno == EACCES || errno == EPERM ? 0 : 4);
    }
    int status;
    CHECK(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    CHECK(unlink(path) == 0);
}
static void locks(void) {
    char path[PATH_MAX];
    name(path, "locked");
    int fd = open_file("locked", O_CREAT | O_EXCL | O_RDWR);
    struct flock lock = {.l_type = F_WRLCK, .l_whence = SEEK_SET, .l_len = 1};
    CHECK(fcntl(fd, F_SETLK, &lock) == 0);
    CHECK(flock(fd, LOCK_EX | LOCK_NB) == 0);
    pid_t child = fork();
    CHECK(child >= 0);
    if (child == 0) {
        int other = open(path, O_RDWR);
        if (other < 0)
            _exit(2);
        struct flock request = {.l_type = F_WRLCK, .l_whence = SEEK_SET, .l_len = 1};
        if (fcntl(other, F_SETLK, &request) != -1 || (errno != EACCES && errno != EAGAIN))
            _exit(3);
        if (flock(other, LOCK_EX | LOCK_NB) != -1 || errno != EWOULDBLOCK)
            _exit(4);
        close(other);
        _exit(0);
    }
    int status;
    CHECK(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    lock.l_type = F_UNLCK;
    CHECK(fcntl(fd, F_SETLK, &lock) == 0 && flock(fd, LOCK_UN) == 0);
    CHECK(close(fd) == 0 && unlink(path) == 0);
}
static void stats(void) {
    struct statvfs fs;
    CHECK(statvfs(root, &fs) == 0 && fs.f_bsize > 0 && fs.f_blocks >= fs.f_bavail);
    printf("FUSE_STATVFS bsize=%lu blocks=%lu available=%lu\n", fs.f_bsize, fs.f_blocks, fs.f_bavail);
}
static void persist_write(void) {
    int fd = open_file("persisted", O_CREAT | O_EXCL | O_RDWR);
    CHECK(write(fd, "durable-fuse", 12) == 12);
    CHECK(fchmod(fd, 0640) == 0 && fsync(fd) == 0);
    CHECK(close(fd) == 0);
}

static void persist_read(void) {
    int fd = open_file("persisted", O_RDONLY);
    expect_contents(fd, "durable-fuse");
    struct stat st;
    CHECK(fstat(fd, &st) == 0 && (st.st_mode & 0777) == 0640);
    CHECK(close(fd) == 0);
}
static void disconnected(void) {
    char path[PATH_MAX];
    name(path, "after-daemon-loss");
    int fd = open(path, O_RDONLY);
    CHECK(fd < 0 && (errno == ENOTCONN || errno == EIO || errno == ENODEV));
}
static double now(void) {
    struct timespec time;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &time) == 0);
    return (double)time.tv_sec + (double)time.tv_nsec / 1e9;
}
static void stress(void) {
    enum { FILES = 128, CHUNK = 4096, BLOCKS = 256 };
    unsigned char input[CHUNK], output[CHUNK];
    char path[PATH_MAX], newpath[PATH_MAX], suffix[64];
    for (int j = 0; j < CHUNK; ++j)
        input[j] = (unsigned char)(j * 13);
    double start = now();
    for (int i = 0; i < FILES; ++i) {
        snprintf(suffix, sizeof(suffix), "small-%d", i);
        name(path, suffix);
        int fd = open_file(suffix, O_CREAT | O_EXCL | O_RDWR);
        CHECK(write(fd, input, CHUNK) == CHUNK);
        CHECK(close(fd) == 0);
        struct stat st;
        CHECK(stat(path, &st) == 0 && st.st_size == CHUNK);
        snprintf(suffix, sizeof(suffix), "renamed-%d", i);
        name(newpath, suffix);
        CHECK(rename(path, newpath) == 0);
        fd = open_file(suffix, O_RDONLY);
        CHECK(read(fd, output, CHUNK) == CHUNK && memcmp(input, output, CHUNK) == 0);
        CHECK(close(fd) == 0 && unlink(newpath) == 0);
    }
    double small_seconds = now() - start;
    start = now();
    int fd = open_file("bulk", O_CREAT | O_EXCL | O_RDWR);
    for (int i = 0; i < BLOCKS; ++i)
        CHECK(pwrite(fd, input, CHUNK, (off_t)i * CHUNK) == CHUNK);
    CHECK(fsync(fd) == 0);
    for (int i = BLOCKS - 1; i >= 0; --i)
        CHECK(pread(fd, output, CHUNK, (off_t)i * CHUNK) == CHUNK && !memcmp(input, output, CHUNK));
    CHECK(close(fd) == 0);
    name(path, "bulk");
    CHECK(unlink(path) == 0);
    printf("FUSE_STRESS small_files=%d small_seconds=%.6f bulk_bytes=%d bulk_seconds=%.6f\n", FILES, small_seconds,
           CHUNK * BLOCKS, now() - start);
}
/* Explicit additional diagnostics; existing default libfuse phases are unchanged. */
static void metadata_hot(void) {
    enum { FILES = 128, REPEATS = 5 };
    char path[PATH_MAX], suffix[64];
    for (int i = 0; i < FILES; i++) {
        snprintf(suffix, sizeof(suffix), "metadata-%d", i);
        int fd = open_file(suffix, O_CREAT | O_EXCL | O_WRONLY);
        CHECK(write(fd, "x", 1) == 1 && close(fd) == 0);
    }
    double start = now();
    for (int r = 0; r < REPEATS; r++) {
        for (int i = 0; i < FILES; i++) {
            snprintf(suffix, sizeof(suffix), "metadata-%d", i);
            name(path, suffix);
            struct stat st;
            CHECK(stat(path, &st) == 0 && st.st_size == 1);
        }
        DIR* stream = opendir(root);
        CHECK(stream != NULL);
        int count = 0;
        struct dirent* item;
        while ((item = readdir(stream)) != NULL)
            if (!strncmp(item->d_name, "metadata-", 9))
                count++;
        CHECK(closedir(stream) == 0 && count == FILES);
    }
    printf("FUSE_METADATA stat_ops=%d readdir_ops=%d seconds=%.6f\n", FILES * REPEATS, REPEATS, now() - start);
    for (int i = 0; i < FILES; i++) {
        snprintf(suffix, sizeof(suffix), "metadata-%d", i);
        name(path, suffix);
        CHECK(unlink(path) == 0);
    }
}

static void open_unlink(void) {
    char first[PATH_MAX], second[PATH_MAX];
    name(first, "open-first");
    name(second, "open-second");
    int fd = open_file("open-first", O_CREAT | O_EXCL | O_RDWR);
    CHECK(write(fd, "kept", 4) == 4);
    CHECK(rename(first, second) == 0);
    expect_contents(fd, "kept");
    CHECK(unlink(second) == 0);
    expect_contents(fd, "kept");
    struct stat st;
    CHECK(fstat(fd, &st) == 0 && st.st_nlink == 0);
    CHECK(close(fd) == 0);
    CHECK(stat(second, &st) == -1 && errno == ENOENT);
}

static void large_io(void) {
    enum { BYTES = 1024 * 1024, BLOCKS = 4 };
    unsigned char* input = malloc(BYTES);
    unsigned char* output = malloc(BYTES);
    CHECK(input && output);
    for (int i = 0; i < BYTES; i++)
        input[i] = (unsigned char)(i * 13);
    int fd = open_file("large-io", O_CREAT | O_EXCL | O_RDWR);
    double start = now();
    for (int i = 0; i < BLOCKS; i++)
        CHECK(pwrite(fd, input, BYTES, (off_t)i * BYTES) == BYTES);
    CHECK(fsync(fd) == 0);
    for (int i = 0; i < BLOCKS; i++)
        CHECK(pread(fd, output, BYTES, (off_t)i * BYTES) == BYTES && !memcmp(input, output, BYTES));
    CHECK(close(fd) == 0);
    printf("FUSE_LARGE bytes=%d seconds=%.6f\n", BYTES * BLOCKS, now() - start);
    char path[PATH_MAX];
    name(path, "large-io");
    CHECK(unlink(path) == 0);
    free(input);
    free(output);
}

int main(int argc, char** argv) {
    if (argc != 3)
        return 2;
    root = argv[1];
    phase = argv[2];
    if (!strcmp(phase, "basic"))
        basic();
    else if (!strcmp(phase, "namespace"))
        namespace_ops();
    else if (!strcmp(phase, "metadata"))
        metadata();
    else if (!strcmp(phase, "mapped"))
        mapped();
    else if (!strcmp(phase, "mapped_read"))
        mapped_read();
    else if (!strcmp(phase, "permissions"))
        permissions();
    else if (!strcmp(phase, "locks"))
        locks();
    else if (!strcmp(phase, "statfs"))
        stats();
    else if (!strcmp(phase, "stress"))
        stress();
    else if (!strcmp(phase, "metadata_hot"))
        metadata_hot();
    else if (!strcmp(phase, "large_io"))
        large_io();
    else if (!strcmp(phase, "open_unlink"))
        open_unlink();
    else if (!strcmp(phase, "disconnect"))
        disconnected();
    else if (!strcmp(phase, "persist_write"))
        persist_write();
    else if (!strcmp(phase, "persist_read"))
        persist_read();
    else
        return 2;
    printf("FUSE_CLIENT_PASS phase=%s\n", phase);
    return 0;
}
