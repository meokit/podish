#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/mount.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "line %d: %s failed (errno %d)\n", __LINE__, #expr, errno);                                \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)

static int resolve(int dir, const char* path, uint64_t flags) {
    uint64_t how[] = {O_RDONLY, 0, flags};
    return syscall(SYS_openat2, dir, path, how, sizeof(how));
}

static void paths(void) {
    CHECK(mkdir("/tmp/vfs", 0755) == 0);
    int dir = open("/tmp//vfs///", O_DIRECTORY | O_RDONLY);
    CHECK(dir >= 0);
    CHECK(mkdirat(dir, "child", 0755) == 0);
    CHECK(symlinkat("../alias", dir, "child/link") == 0);
    CHECK(symlinkat("data", dir, "alias") == 0);
    int fd = openat(dir, "child//./link", O_CREAT | O_RDWR, 0600);
    CHECK(fd >= 0 && write(fd, "old", 3) == 3);
    CHECK(openat(dir, "data/", O_RDONLY) == -1 && errno == ENOTDIR);
    CHECK(openat(dir, "alias", O_CREAT | O_EXCL | O_RDWR, 0600) == -1 && errno == EEXIST);
    CHECK(resolve(dir, "child/link", 4) == -1 && errno == ELOOP);
    CHECK(symlinkat("loop", dir, "loop") == 0);
    CHECK(openat(dir, "loop", O_RDONLY) == -1 && errno == ELOOP);
    CHECK(linkat(dir, "data", dir, "hard", 0) == 0);
    CHECK(renameat(dir, "hard", dir, "raw-\xff") == 0);
    int copy = openat(dir, "raw-\xff", O_RDONLY);
    char bytes[3];
    CHECK(copy >= 0 && read(copy, bytes, 3) == 3 && !memcmp(bytes, "old", 3));
    CHECK(close(copy) == 0);
    CHECK(unlinkat(dir, "data", 0) == 0);
    CHECK(unlinkat(dir, "raw-\xff", 0) == 0);
    CHECK(pread(fd, bytes, 3, 0) == 3 && !memcmp(bytes, "old", 3));
    int fresh = openat(dir, "data", O_CREAT | O_EXCL | O_RDWR, 0600);
    CHECK(fresh == copy && write(fresh, "new", 3) == 3);
    CHECK(pread(fd, bytes, 3, 0) == 3 && !memcmp(bytes, "old", 3));
    CHECK(close(fresh) == 0 && close(fd) == 0);
    int path_fd = openat(dir, "data", O_PATH | O_TRUNC);
    CHECK(path_fd >= 0 && close(path_fd) == 0);
    struct stat info;
    CHECK(fstatat(dir, "data", &info, 0) == 0 && info.st_size == 3);
    int truncated = openat(dir, "scratch", O_CREAT | O_RDWR, 0600);
    CHECK(truncated >= 0 && write(truncated, "X", 1) == 1);
    CHECK(close(truncated) == 0);
    truncated = openat(dir, "scratch", O_WRONLY | O_TRUNC);
    CHECK(truncated >= 0 && fstat(truncated, &info) == 0 && info.st_size == 0);
    CHECK(close(truncated) == 0);
    char name[257];
    memset(name, 'x', 256);
    name[256] = 0;
    CHECK(openat(dir, name, O_CREAT | O_RDWR, 0600) == -1 && errno == ENAMETOOLONG);
    name[255] = 0;
    fd = openat(dir, name, O_CREAT | O_RDWR, 0600);
    CHECK(fd >= 0 && close(fd) == 0);
    DIR* entries = fdopendir(dir);
    CHECK(entries);
    int seen = 0;
    struct dirent* entry;
    while ((entry = readdir(entries))) {
        if (!strcmp(entry->d_name, "data"))
            seen |= 1;
        if (!strcmp(entry->d_name, name))
            seen |= 2;
        CHECK(strcmp(entry->d_name, "raw-\xff") != 0);
    }
    CHECK(seen == 3 && closedir(entries) == 0);
    puts("path-ok");
}

// Rotate one shared slot while all readers are between epochs. The same
// symlink must follow the replacement inode even with a warm dentry cache.
enum { readers = 3, epochs = 16 };
static pthread_barrier_t ready;
static int shared_fd;

static void* read_slot(void* unused) {
    (void)unused;
    for (int i = 0; i < epochs; i++) {
        pthread_barrier_wait(&ready);
        char bytes[3];
        int fd = dup(shared_fd);
        CHECK(fd >= 0 && pread(fd, bytes, sizeof(bytes), 0) == 3);
        CHECK(!memcmp(bytes, i % 2 ? "alt" : "new", 3));
        CHECK(close(fd) == 0);
        pthread_barrier_wait(&ready);
    }
    return NULL;
}

static void reuse(void) {
    int dir = open("/tmp/vfs", O_DIRECTORY | O_RDONLY);
    CHECK(dir >= 0);
    int other = openat(dir, "other", O_CREAT | O_EXCL | O_WRONLY, 0600);
    CHECK(other >= 0 && write(other, "alt", 3) == 3);
    CHECK(close(other) == 0);
    pthread_t threads[readers];
    CHECK(pthread_barrier_init(&ready, NULL, readers + 1) == 0);
    for (int i = 0; i < readers; i++)
        CHECK(pthread_create(&threads[i], NULL, read_slot, NULL) == 0);
    for (int i = 0; i < epochs; i++) {
        if (i)
            CHECK(syscall(SYS_renameat2, dir, "data", dir, "other", 2) == 0);
        shared_fd = openat(dir, "child/link", O_RDONLY);
        CHECK(shared_fd == other);
        pthread_barrier_wait(&ready);
        pthread_barrier_wait(&ready);
        CHECK(close(shared_fd) == 0);
    }
    for (int i = 0; i < readers; i++)
        CHECK(pthread_join(threads[i], NULL) == 0);
    CHECK(pthread_barrier_destroy(&ready) == 0);
    CHECK(close(dir) == 0);
    puts("reuse-ok");
}

static void mounts(void) {
    CHECK(mkdir("/tmp/mnt", 0755) == 0);
    CHECK(mount("tmpfs", "/tmp/mnt", "tmpfs", 0, NULL) == 0);
    int dir = open("/tmp", O_DIRECTORY | O_RDONLY);
    CHECK(dir >= 0);
    CHECK(resolve(dir, "mnt", 1) == -1 && errno == EXDEV);
    int fd = openat(dir, "mnt/file", O_CREAT | O_RDWR, 0600);
    CHECK(fd >= 0 && write(fd, "X", 1) == 1);
    int up = openat(dir, "mnt/../vfs/data", O_RDONLY);
    char data[3];
    CHECK(up >= 0 && read(up, data, 3) == 3 && !memcmp(data, "new", 3));
    CHECK(close(up) == 0);
    char* map = mmap(NULL, 4096, PROT_READ, MAP_PRIVATE, fd, 0);
    CHECK(map != MAP_FAILED);
    CHECK(umount2("/tmp/mnt", 0) == -1 && errno == EBUSY);
    CHECK(umount2("/tmp/mnt", MNT_DETACH) == 0);
    CHECK(openat(dir, "mnt/file", O_RDONLY) == -1 && errno == ENOENT);
    CHECK(pread(fd, data, 1, 0) == 1 && data[0] == 'X');
    CHECK(close(fd) == 0);
    CHECK(map[0] == 'X' && munmap(map, 4096) == 0);
    CHECK(mount("tmpfs", "/tmp/mnt", "tmpfs", 0, NULL) == 0);
    CHECK(umount2("/tmp/mnt", 0) == 0);
    CHECK(close(dir) == 0);
    puts("mount-ok");
}

int main(void) {
    paths();
    mounts();
    reuse();
    return 0;
}
