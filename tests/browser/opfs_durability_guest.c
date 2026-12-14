// Four boots share /data. The harness tears down the second worker while
// this process waits on stdin with the just-synced descriptor still open.
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "%s failed at %d, errno=%d\n", #expr, __LINE__, errno);                                    \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)

enum { INLINE = 4096, EXTERNAL = 8192 + 23, FINAL = 6144, QUOTA = 16 * 1024 * 1024 };
static unsigned char expected[EXTERNAL], actual[EXTERNAL];
static const char* path = "/data/durable";
static const char* orphan = "/data/orphan";

static void verify(int fd, size_t size) {
    struct stat st;
    CHECK(fstat(fd, &st) == 0 && st.st_size == (off_t)size);
    CHECK(pread(fd, actual, sizeof(actual), 0) == (ssize_t)size);
    CHECK(memcmp(actual, expected, size) == 0);
}

int main(void) {
    for (int i = 0; i < INLINE; ++i)
        expected[i] = (unsigned char)(i * 17 + i / 23);
    int fd = open(path, O_RDWR);
    if (fd < 0 && errno == ENOENT) {
        fd = open(path, O_RDWR | O_CREAT | O_EXCL, 0600);
        CHECK(fd >= 0);
        CHECK(write(fd, expected, INLINE) == INLINE);
        CHECK(fsync(fd) == 0);
        CHECK(close(fd) == 0);
        // Also carry an external inode across the optional old/new build
        // boundary. Its sparse hole must still be zero after mount.
        fd = open(orphan, O_RDWR | O_CREAT | O_EXCL, 0600);
        CHECK(fd >= 0 && pwrite(fd, "X", 1, INLINE) == 1);
        CHECK(fsync(fd) == 0 && close(fd) == 0);
        puts("INLINE synced");
        return 0;
    }
    CHECK(fd >= 0);
    struct stat st;
    CHECK(fstat(fd, &st) == 0);
    if (st.st_size == INLINE) {
        verify(fd, INLINE);
        int removed = open(orphan, O_RDWR);
        CHECK(removed >= 0);
        CHECK(pread(removed, actual, sizeof(actual), 0) == INLINE + 1);
        for (int i = 0; i < INLINE; ++i)
            CHECK(actual[i] == 0);
        CHECK(actual[INLINE] == 'X');
        CHECK(unlink(orphan) == 0);
        CHECK(fstat(removed, &st) == 0 && st.st_nlink == 0);
        CHECK(pread(removed, actual, 1, INLINE) == 1 && actual[0] == 'X');
        // Promote by extending across a whole sparse page, then overwrite
        // bytes spanning the last inline page and the start of the hole.
        CHECK(pwrite(fd, "END!", 4, EXTERNAL - 4) == 4);
        CHECK(pwrite(fd, "CHANGE", 6, INLINE - 3) == 6);
        CHECK(fsync(fd) == 0);
        puts("EXTERNAL synced");
        fflush(stdout);
        char key;
        CHECK(read(STDIN_FILENO, &key, 1) == 1);
        return 2; // The harness must terminate this session, never resume it.
    }

    memcpy(expected + INLINE - 3, "CHANGE", 6);
    if (st.st_size == EXTERNAL) {
        // The killed worker left a live unlinked inode. Mount must collect
        // both the external file and its quota charge before this write.
        CHECK(open(orphan, O_RDONLY) == -1 && errno == ENOENT);
        memcpy(expected + EXTERNAL - 4, "END!", 4);
        verify(fd, EXTERNAL);
        CHECK(ftruncate(fd, QUOTA + 1) == -1 && errno == ENOSPC);
        verify(fd, EXTERNAL);
        CHECK(pwrite(fd, "123456", 6, QUOTA - 3) == 3);
        CHECK(pwrite(fd, "X", 1, QUOTA) == -1 && errno == ENOSPC);
        CHECK(fstat(fd, &st) == 0 && st.st_size == QUOTA);
        CHECK(pread(fd, actual, 3, QUOTA - 3) == 3 && !memcmp(actual, "123", 3));
        CHECK(ftruncate(fd, INLINE + 1) == 0);
        CHECK(ftruncate(fd, FINAL) == 0);
        CHECK(fsync(fd) == 0);
        CHECK(close(fd) == 0);
        puts("QUOTA and resize synced");
        return 0;
    }

    memset(expected + INLINE + 1, 0, FINAL - INLINE - 1);
    verify(fd, FINAL);
    CHECK(close(fd) == 0);
    puts("RESIZE verified");
    return 0;
}
