// Seed, race a MAP_SHARED writeback, then verify on a cold remount.
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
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

enum { PAGE = 4096, SIZE = 4 * PAGE, OTHER = PAGE, TARGET = 2 * PAGE };
static unsigned char expected[SIZE], actual[SIZE];

static void wait_for_input(void) {
    char key;
    CHECK(read(STDIN_FILENO, &key, 1) == 1);
}

static void race(int fd) {
    unsigned char* mapping = mmap(NULL, 2 * PAGE, PROT_READ | PROT_WRITE, MAP_SHARED, fd, OTHER);
    CHECK(mapping != MAP_FAILED);
    CHECK(close(fd) == 0);
    // Fault both pages through the mapping alone. The parent can now store
    // through its fork alias while the storage worker is unable to read.
    volatile unsigned char* target = mapping + PAGE;
    CHECK(mapping[0] == expected[OTHER] && target[0] == expected[TARGET]);
    pid_t child = fork();
    CHECK(child >= 0);
    if (!child) {
        mapping[0] = 'X';
        target[0] = 'A';
#ifdef FAIL_FIRST_FLUSH
        CHECK(msync(mapping + PAGE, PAGE - 7, MS_SYNC) == -1 && errno == EIO);
#else
        CHECK(msync(mapping + PAGE, PAGE - 7, MS_SYNC) == 0);
#endif
        puts("FIRST completed");
        fflush(stdout);
        CHECK(target[0] == 'B' && target[PAGE - 1] == 'C');
        CHECK(msync(mapping + PAGE, PAGE, MS_SYNC) == 0);
        puts("TARGET completed");
        fflush(stdout);
        // The harness checks the exact write offsets before permitting
        // writeback of the other dirty page or any unmap side effects.
        wait_for_input();
        CHECK(msync(mapping, PAGE, MS_SYNC) == 0);
        puts("OTHER completed");
        fflush(stdout);
        wait_for_input();
        CHECK(munmap(mapping, 2 * PAGE) == 0);
        _exit(0);
    }

    wait_for_input();
    int tmp = open("/tmp/sibling", O_CREAT | O_EXCL | O_RDWR, 0600);
    CHECK(tmp >= 0);
    CHECK(write(tmp, "FAST", 4) == 4);
    CHECK(pread(tmp, actual, 4, 0) == 4 && !memcmp(actual, "FAST", 4));
    CHECK(close(tmp) == 0);
    CHECK(target[0] == 'A');
    target[0] = 'B';
    target[PAGE - 1] = 'C';
    puts("SIBLING completed");
    fflush(stdout);

    int status;
    CHECK(waitpid(child, &status, 0) == child);
    CHECK(WIFEXITED(status) && WEXITSTATUS(status) == 0);
    CHECK(mapping[0] == 'X' && target[0] == 'B' && target[PAGE - 1] == 'C');
    CHECK(munmap(mapping, 2 * PAGE) == 0);
}

int main(void) {
    const char* path = "/data/mapped";
    for (size_t i = 0; i < SIZE; ++i)
        expected[i] = (unsigned char)(i * 47 + i / 251);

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
    CHECK(fstat(fd, &st) == 0 && st.st_size == SIZE);
    CHECK(pread(fd, actual, 1, OTHER) == 1);
    if (actual[0] == expected[OTHER]) {
        race(fd);
        puts("SYNCED");
        return 0;
    }

    expected[OTHER] = 'X';
    expected[TARGET] = 'B';
    expected[TARGET + PAGE - 1] = 'C';
    CHECK(pread(fd, actual, SIZE, 0) == SIZE);
    CHECK(memcmp(actual, expected, SIZE) == 0);
    CHECK(close(fd) == 0);
    puts("VERIFIED");
    return 0;
}
