/*
 * Real guest POSIX I/O smoke. Compiled statically for Alpine's guest ABI.
 * Run write, exit the emulator/worker, then read in a new instance.
 */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <sys/xattr.h>
#include <unistd.h>

static void fail(const char* what) {
    fprintf(stderr, "POSIX_PROBE_FAIL %s errno=%d (%s)\n", what, errno, strerror(errno));
    exit(1);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x))                                                                                                      \
            fail(#x);                                                                                                  \
    } while (0)
#define FILE_PATH "/data/posix-probe"
#define XATTR "user.podish.probe"

static void write_phase(void) {
    const off_t length = 3 * 4096;
    int fd = open(FILE_PATH, O_CREAT | O_EXCL | O_RDWR, 0600);
    CHECK(fd >= 0);
    CHECK(ftruncate(fd, length) == 0);
    CHECK(pwrite(fd, "hello", 5, 7) == 5);
    unsigned char hole[16];
    memset(hole, 0xad, sizeof(hole));
    CHECK(pread(fd, hole, sizeof(hole), 4096) == (ssize_t)sizeof(hole));
    for (size_t i = 0; i < sizeof(hole); ++i)
        CHECK(hole[i] == 0);
    unsigned char* map = mmap(NULL, (size_t)length, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    CHECK(map != MAP_FAILED);
    memcpy(map + 8191, "mmap", 4);
    CHECK(msync(map, (size_t)length, MS_SYNC) == 0);
    CHECK(munmap(map, (size_t)length) == 0);
    struct flock lock = {.l_type = F_WRLCK, .l_whence = SEEK_SET, .l_len = 1};
    CHECK(fcntl(fd, F_SETLK, &lock) == 0);
    lock.l_type = F_UNLCK;
    CHECK(fcntl(fd, F_SETLK, &lock) == 0);
    CHECK(fsetxattr(fd, XATTR, "meta", 4, 0) == 0);
    CHECK(fsync(fd) == 0);
    CHECK(close(fd) == 0);
    errno = 0;
    CHECK(rename(FILE_PATH, "/tmp/posix-probe-cross-mount") == -1 && errno == EXDEV);
    int dir = open("/data", O_RDONLY | O_DIRECTORY);
    CHECK(dir >= 0);
    CHECK(fsync(dir) == 0);
    CHECK(close(dir) == 0);
    puts("ALPINE_POSIX_WRITE_PASS");
}

static void read_phase(void) {
    int fd = open(FILE_PATH, O_RDWR);
    CHECK(fd >= 0);
    struct stat st;
    CHECK(fstat(fd, &st) == 0 && st.st_size == 3 * 4096);
    char text[6] = {0};
    CHECK(pread(fd, text, 5, 7) == 5 && memcmp(text, "hello", 5) == 0);
    CHECK(pread(fd, text, 4, 8191) == 4 && memcmp(text, "mmap", 4) == 0);
    CHECK(fgetxattr(fd, XATTR, text, sizeof(text)) == 4 && memcmp(text, "meta", 4) == 0);
    CHECK(ftruncate(fd, 8) == 0);
    CHECK(ftruncate(fd, 64) == 0);
    memset(text, 0xad, sizeof(text));
    CHECK(pread(fd, text, sizeof(text), 8) == (ssize_t)sizeof(text));
    for (size_t i = 0; i < sizeof(text); ++i)
        CHECK(text[i] == 0);
    CHECK(unlink(FILE_PATH) == 0);
    CHECK(pread(fd, text, 1, 7) == 1 && text[0] == 'h');
    CHECK(close(fd) == 0);
    puts("ALPINE_POSIX_READ_PASS");
}

int main(int argc, char** argv) {
    if (argc != 2)
        return 2;
    if (strcmp(argv[1], "write") == 0)
        write_phase();
    else if (strcmp(argv[1], "read") == 0)
        read_phase();
    else
        return 2;
    return 0;
}
