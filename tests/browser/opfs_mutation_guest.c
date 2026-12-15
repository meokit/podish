// Three boots share a volume. Only the second boot has a stalled flush.
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "%s failed at %d, errno=%d\n", #expr, __LINE__, errno);                                    \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)

enum { SIZE = 16384, START = 4059, PATCH = 8199, SHRINK = 13391, FINAL = 14449 };
static unsigned char expected[SIZE], actual[SIZE];
static const char* path = "/data/queued";

static void verify(int fd, size_t size) {
    struct stat st;
    CHECK(fstat(fd, &st) == 0 && st.st_size == (off_t)size);
    CHECK(pread(fd, actual, sizeof(actual), 0) == (ssize_t)size);
    CHECK(memcmp(actual, expected, size) == 0);
}

static void write_and_flush(int fd) {
    pid_t child = fork();
    CHECK(child >= 0);
    if (!child) {
        CHECK(lseek(fd, START, SEEK_SET) == START);
        size_t done = 0;
        while (done < PATCH) {
            ssize_t n = write(fd, expected + START + done, PATCH - done);
            CHECK(n > 0 && (size_t)n <= PATCH - done);
            done += n;
        }
        CHECK(fsync(fd) == 0);
        puts("FLUSH completed");
        fflush(stdout);
        CHECK(close(fd) == 0);
        _exit(0);
    }

    // The harness releases stdin only while the OPFS worker is stalled.
    char key;
    CHECK(read(STDIN_FILENO, &key, 1) == 1);
    int other = open("/tmp/other", O_RDWR | O_CREAT | O_EXCL, 0600);
    CHECK(other >= 0);
    CHECK(write(other, "FAST", 4) == 4);
    CHECK(pread(other, actual, 4, 0) == 4 && !memcmp(actual, "FAST", 4));
    CHECK(close(other) == 0);
    puts("SIBLING completed");
    fflush(stdout);

    int status;
    CHECK(waitpid(child, &status, 0) == child);
    CHECK(WIFEXITED(status) && WEXITSTATUS(status) == 0);
    CHECK(lseek(fd, 0, SEEK_CUR) == START + PATCH);
}

int main(void) {
    for (int i = 0; i < SIZE; ++i)
        expected[i] = (unsigned char)(i * 29 + i / 97);

    int fd = open(path, O_RDWR);
    if (fd < 0 && errno == ENOENT) {
        fd = open(path, O_RDWR | O_CREAT | O_EXCL, 0600);
        CHECK(fd >= 0);
        CHECK(write(fd, expected, SIZE) == SIZE);
        CHECK(fsync(fd) == 0 && close(fd) == 0);
        puts("SEEDED");
        return 0;
    }

    CHECK(fd >= 0);
    struct stat st;
    CHECK(fstat(fd, &st) == 0);
    for (int i = START; i < START + PATCH; ++i)
        expected[i] ^= 0xa5;
    if (st.st_size == SIZE) {
        write_and_flush(fd);
        CHECK(close(fd) == 0);
        fd = open(path, O_RDWR);
        CHECK(fd >= 0);
        verify(fd, SIZE);
        CHECK(ftruncate(fd, SHRINK) == 0);
        CHECK(ftruncate(fd, FINAL) == 0);
        CHECK(fdatasync(fd) == 0 && close(fd) == 0);
        puts("RESIZED");
        return 0;
    }

    memset(expected + SHRINK, 0, FINAL - SHRINK);
    verify(fd, FINAL);
    CHECK(close(fd) == 0);
    CHECK(unlink(path) == 0);
    CHECK(open(path, O_RDONLY) == -1 && errno == ENOENT);
    puts("REMOVED");
    return 0;
}
