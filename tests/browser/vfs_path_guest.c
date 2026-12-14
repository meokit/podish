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
#include <sys/uio.h>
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

enum { page = 4096, writers = 3, records = 32, width = 97 };

// A hard link or a reopened memfd must see the same sparse pages and live mapping.
static void sparse(int fd, int alias) {
    enum { length = 4 * page, cut = page + 3 };
    char expected[length] = {0}, actual[length];
    // The byte offset must survive both 32-bit guests and the wasm32 host ABI.
    off_t far = ((off_t)1 << 32) + 7;
    CHECK(pwrite(fd, "X", 1, far) == 1);
    CHECK(pread(alias, actual, 2, far - 1) == 2 && actual[0] == 0 && actual[1] == 'X');
    CHECK(pread(alias, actual, 16, 0) == 16 && !memcmp(actual, expected, 16));
    off_t wrap = (off_t)1 << 44;
    CHECK(pwrite(fd, "Y", 1, wrap) == -1 && errno == EFBIG);
    CHECK(ftruncate(alias, wrap) == -1 && errno == EFBIG);
    CHECK(pread(fd, actual, 1, far) == 1 && actual[0] == 'X');
    CHECK(ftruncate(alias, 0) == 0);
    CHECK(pwrite(fd, "tail", 4, length - 4) == 4);
    memcpy(expected + length - 4, "tail", 4);
    CHECK(pread(alias, actual, length, 0) == length && !memcmp(actual, expected, length));
    char* map = mmap(NULL, length, PROT_READ | PROT_WRITE, MAP_SHARED, alias, 0);
    CHECK(map != MAP_FAILED && !memcmp(map, expected, length));
    memcpy(map + page - 2, "abcdefgh", 8);
    memcpy(expected + page - 2, "abcdefgh", 8);
    CHECK(pread(fd, actual, length, 0) == length && !memcmp(actual, expected, length));
    CHECK(pwrite(fd, "AB", 2, page - 1) == 2);
    memcpy(expected + page - 1, "AB", 2);
    CHECK(!memcmp(map, expected, length));
    CHECK(ftruncate(fd, cut) == 0);
    CHECK(pread(alias, actual, length, 0) == cut && !memcmp(actual, expected, cut));
    CHECK(ftruncate(alias, length) == 0);
    memset(expected + cut, 0, length - cut);
    CHECK(!memcmp(map, expected, length));
    CHECK(pread(fd, actual, length, 0) == length && !memcmp(actual, expected, length));
    CHECK(munmap(map, length) == 0);
}

static void seals(int fd, int alias) {
    char* map = mmap(NULL, page, PROT_READ | PROT_WRITE, MAP_SHARED, alias, 0);
    CHECK(map != MAP_FAILED);
    CHECK(fcntl(fd, F_ADD_SEALS, F_SEAL_WRITE | F_SEAL_GROW) == -1 && errno == EBUSY);
    CHECK(fcntl(fd, F_GET_SEALS) == 0);
    int limits = F_SEAL_GROW | F_SEAL_SHRINK;
    CHECK(fcntl(fd, F_ADD_SEALS, limits) == 0);
    CHECK(ftruncate(alias, 1) == -1 && errno == EPERM);
    CHECK(ftruncate(fd, 5 * page) == -1 && errno == EPERM);
    CHECK(pwrite(fd, "x", 1, 4 * page) == -1 && errno == EPERM);
    CHECK(pwrite(fd, "y", 1, 0) == 1 && map[0] == 'y');
    CHECK(fcntl(fd, F_ADD_SEALS, F_SEAL_FUTURE_WRITE) == 0);
    CHECK(pwrite(alias, "z", 1, 0) == -1 && errno == EPERM);
    CHECK(mmap(NULL, page, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0) == MAP_FAILED && errno == EPERM);
    map[0] = 'm';
    CHECK(msync(map, page, MS_SYNC) == 0);
    char value;
    CHECK(pread(fd, &value, 1, 0) == 1 && value == 'm');
    CHECK(munmap(map, page) == 0);
    CHECK(fcntl(fd, F_ADD_SEALS, F_SEAL_WRITE | F_SEAL_SEAL) == 0);
    CHECK(fcntl(alias, F_GET_SEALS) == (limits | F_SEAL_WRITE | F_SEAL_FUTURE_WRITE | F_SEAL_SEAL));
    CHECK(fcntl(fd, F_ADD_SEALS, F_SEAL_WRITE) == -1 && errno == EPERM);
}

struct writer {
    int fd;
    int id;
};

static void* append_records(void* arg) {
    struct writer* w = arg;
    unsigned char record[width];
    pthread_barrier_wait(&ready);
    for (int i = 0; i < records; i++) {
        memset(record, 1 + records * w->id + i, width);
        CHECK(write(w->fd, record, width) == width);
    }
    return NULL;
}

// Separate opens make the inode the only shared authority for append positions.
static void append(int fd, const char* path) {
    CHECK(ftruncate(fd, 0) == 0);
    pthread_t threads[writers];
    struct writer args[writers];
    CHECK(pthread_barrier_init(&ready, NULL, writers) == 0);
    for (int i = 0; i < writers; i++) {
        args[i] = (struct writer){open(path, O_WRONLY | O_APPEND), i};
        CHECK(args[i].fd >= 0 && pthread_create(&threads[i], NULL, append_records, &args[i]) == 0);
    }
    for (int i = 0; i < writers; i++) {
        CHECK(pthread_join(threads[i], NULL) == 0);
        CHECK(close(args[i].fd) == 0);
    }
    CHECK(pthread_barrier_destroy(&ready) == 0);
    unsigned char data[writers * records][width];
    CHECK(lseek(fd, 0, SEEK_CUR) == 0);
    CHECK(lseek(fd, 0, SEEK_END) == sizeof(data));
    CHECK(pread(fd, data, sizeof(data), 0) == sizeof(data));
    int next[writers] = {0};
    for (int i = 0; i < writers * records; i++) {
        int id = data[i][0] - 1;
        CHECK(id >= 0 && id < writers * records && id % records == next[id / records]++);
        for (int j = 1; j < width; j++)
            CHECK(data[i][j] == data[i][0]);
    }
}

static void shmem(void) {
    const char* path = "/tmp/mnt/sparse";
    const char* link_path = "/tmp/mnt/hard";
    int fd = open(path, O_CREAT | O_EXCL | O_RDWR, 0600);
    CHECK(fd >= 0 && link(path, link_path) == 0);
    int alias = open(link_path, O_RDWR);
    CHECK(alias >= 0 && unlink(path) == 0);
    sparse(fd, alias);
    append(fd, link_path);
    CHECK(close(alias) == 0 && close(fd) == 0 && unlink(link_path) == 0);
    puts("tmpfs-ok");

    fd = memfd_create("sparse", MFD_ALLOW_SEALING);
    CHECK(fd >= 0);
    char proc[64];
    snprintf(proc, sizeof(proc), "/proc/self/fd/%d", fd);
    alias = open(proc, O_RDWR);
    CHECK(alias >= 0);
    append(fd, proc);
    CHECK(ftruncate(fd, 0) == 0);
    sparse(fd, alias);
    seals(fd, alias);
    CHECK(close(alias) == 0 && close(fd) == 0);
    puts("memfd-ok");
}

// Use two one-byte iovecs per record so torn vector transfers are detectable.
enum { record_start = page - 1, record_end = record_start + 2 * writers * records };
struct lane {
    int fd;
    unsigned char id;
    unsigned char seen[records];
};

static void* transfer(void* arg) {
    struct lane* lane = arg;
    _Alignas(16) unsigned char pair[2];
    struct iovec vec[] = {{pair, 1}, {pair + 1, 1}};
    pthread_barrier_wait(&ready);
    for (int i = 0; i < records; i++) {
        pair[0] = 1 + lane->id * records + i;
        pair[1] = pair[0] ^ 0xff;
        CHECK((i % 2 ? writev(lane->fd, vec, 2) : write(lane->fd, pair, 2)) == 2);
    }
    pthread_barrier_wait(&ready);
    if (!lane->id)
        CHECK(lseek(lane->fd, 0, SEEK_CUR) == record_end);
    // Positioned reads on resident pages leave the shared cursor at EOF.
    for (int i = 0; i < records * 4; i++) {
        memset(pair, 0, sizeof(pair));
        CHECK(pread(lane->fd, pair, 2, record_start + 2 * (i % (writers * records))) == 2);
        CHECK((pair[0] ^ pair[1]) == 0xff);
    }
    pthread_barrier_wait(&ready);
    if (!lane->id) {
        CHECK(lseek(lane->fd, 0, SEEK_CUR) == record_end);
        CHECK(lseek(lane->fd, record_start, SEEK_SET) == record_start);
    }
    pthread_barrier_wait(&ready);
    for (int i = 0; i < records; i++) {
        CHECK((i % 2 ? readv(lane->fd, vec, 2) : read(lane->fd, pair, 2)) == 2);
        CHECK((pair[0] ^ pair[1]) == 0xff);
        lane->seen[i] = pair[0];
    }
    return NULL;
}

static void shared_offset(int fd) {
    CHECK(lseek(fd, record_start, SEEK_SET) == record_start);
    pthread_t threads[writers];
    struct lane lanes[writers];
    CHECK(pthread_barrier_init(&ready, NULL, writers) == 0);
    for (int i = 0; i < writers; i++) {
        lanes[i] = (struct lane){.fd = dup(fd), .id = i};
        CHECK(lanes[i].fd >= 0 && pthread_create(&threads[i], NULL, transfer, &lanes[i]) == 0);
    }
    int seen[writers * records] = {0};
    for (int i = 0; i < writers; i++) {
        CHECK(pthread_join(threads[i], NULL) == 0);
        CHECK(close(lanes[i].fd) == 0);
        for (int j = 0; j < records; j++) {
            int id = lanes[i].seen[j] - 1;
            CHECK(id >= 0 && id < writers * records && !seen[id]++);
        }
    }
    CHECK(pthread_barrier_destroy(&ready) == 0);
    CHECK(lseek(fd, 0, SEEK_CUR) == record_end);
    CHECK(lseek(fd, 0, SEEK_END) == record_end);
}

static void vectors(void) {
    int fd = memfd_create("vectors", 0);
    CHECK(fd >= 0);
    shared_offset(fd);
    CHECK(ftruncate(fd, 0) == 0);
    int copy = dup(fd);
    CHECK(copy >= 0 && lseek(copy, 7, SEEK_SET) == 7);
    struct iovec src[] = {{"abc", 3}, {NULL, 0}, {"de", 2}};
    char bytes[] = "??????";
    struct iovec dst[] = {{bytes, 2}, {bytes + 2, 4}};
    off_t far = ((off_t)1 << 32) + 7;
    CHECK(pwritev(fd, src, 3, far) == 5 && lseek(copy, 0, SEEK_CUR) == 7);
    CHECK(preadv(copy, dst, 2, far) == 5 && !memcmp(bytes, "abcde?", 6));
    CHECK(lseek(fd, 0, SEEK_CUR) == 7);
    struct stat info;
    CHECK(fstat(fd, &info) == 0 && info.st_size == far + 5);
    CHECK(ftruncate(fd, 0) == 0);
    CHECK(pwritev(fd, src, 3, page - 2) == 5 && lseek(copy, 0, SEEK_CUR) == 7);
    char* map = mmap(NULL, 2 * page, PROT_READ | PROT_WRITE, MAP_SHARED, copy, 0);
    CHECK(map != MAP_FAILED && !memcmp(map + page - 2, "abcde", 5));
    map[page] = 'C';
    memset(bytes, '?', 6);
    CHECK(preadv(copy, dst, 2, page - 2) == 5 && !memcmp(bytes, "abCde?", 6));
    CHECK(lseek(fd, 0, SEEK_CUR) == 7);
    CHECK(lseek(fd, page, SEEK_SET) == page);
    memset(bytes, '?', 6);
    CHECK(readv(copy, dst, 2) == 3 && !memcmp(bytes, "Cde???", 6));
    CHECK(readv(fd, dst, 2) == 0 && lseek(copy, 0, SEEK_CUR) == page + 3);

    // An in-range inaccessible page passes iovec import, then faults on use.
    void* guard = mmap(NULL, page, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(guard != MAP_FAILED);
    struct iovec partial[] = {{bytes, 2}, {guard, 1}};
    CHECK(lseek(copy, page - 1, SEEK_SET) == page - 1);
    CHECK(readv(fd, partial, 2) == 2 && !memcmp(bytes, "bC", 2));
    CHECK(lseek(copy, 0, SEEK_CUR) == page + 1);
    CHECK(readv(copy, partial + 1, 1) == -1 && errno == EFAULT);
    CHECK(writev(fd, partial + 1, 1) == -1 && errno == EFAULT);
    CHECK(writev(copy, partial, 2) == 2 && !memcmp(map + page - 2, "abCbC", 5));
    CHECK(lseek(fd, 0, SEEK_CUR) == page + 3 && lseek(copy, 0, SEEK_END) == page + 3);
    CHECK(munmap(guard, page) == 0 && munmap(map, 2 * page) == 0);
    CHECK(close(copy) == 0 && close(fd) == 0);
    puts("vectors-ok");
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
    shmem();
    CHECK(umount2("/tmp/mnt", 0) == 0);
    CHECK(close(dir) == 0);
    puts("mount-ok");
}

int main(void) {
    paths();
    mounts();
    reuse();
    vectors();
    return 0;
}
