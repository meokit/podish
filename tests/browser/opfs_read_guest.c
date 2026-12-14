// Boot twice on one persistent volume. The second boot has a cold page cache.
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "%s failed at %d, errno=%d\n", #expr, __LINE__, errno);                                    \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)

enum { count = 5120 };
static unsigned char payload[16384];

int main(void) {
    const char* path = "/data/external";
    for (size_t i = 0; i < sizeof(payload); i++)
        payload[i] = (unsigned char)(i * 47 + i / 251);

    int fd = open(path, O_RDONLY);
    if (fd < 0 && errno == ENOENT) {
        fd = open(path, O_CREAT | O_EXCL | O_WRONLY, 0600);
        CHECK(fd >= 0);
        CHECK(write(fd, payload, sizeof(payload)) == sizeof(payload));
        CHECK(fsync(fd) == 0);
        CHECK(close(fd) == 0);
        puts("SEEDED");
        return 0;
    }
    CHECK(fd >= 0);
    CHECK(lseek(fd, 11, SEEK_SET) == 11);
    pid_t child = fork();
    CHECK(child >= 0);
    if (!child) {
#ifdef TEST_MMAP
        const off_t offset = 8192;
        const void* bytes = mmap(NULL, count, PROT_READ, MAP_PRIVATE, fd, offset);
        CHECK(bytes != MAP_FAILED);
        CHECK(close(fd) == 0);
        CHECK(!memcmp(bytes, payload + offset, count));
        CHECK(munmap((void*)bytes, count) == 0);
#else
        unsigned char bytes[count];
#ifdef TEST_PREAD
        const off_t offset = 4117;
        CHECK(pread(fd, bytes, sizeof(bytes), offset) == sizeof(bytes));
#else
        const off_t offset = 11;
        CHECK(read(fd, bytes, sizeof(bytes)) == sizeof(bytes));
#endif
        CHECK(!memcmp(bytes, payload + offset, sizeof(bytes)));
        CHECK(close(fd) == 0);
#endif
        puts("PAYLOAD completed");
        return 0;
    }

    // The harness only sends stdin once the payload worker has the request.
    char key;
    CHECK(read(STDIN_FILENO, &key, 1) == 1);
    int fast = open("/tmp/other", O_CREAT | O_EXCL | O_WRONLY, 0600);
    CHECK(fast >= 0);
    CHECK(write(fast, "FAST", 4) == 4);
    CHECK(close(fast) == 0);
    puts("SIBLING completed");
    fflush(stdout);

    int status;
    CHECK(waitpid(child, &status, 0) == child);
    CHECK(WIFEXITED(status) && WEXITSTATUS(status) == 0);
#if defined(TEST_PREAD) || defined(TEST_MMAP)
    CHECK(lseek(fd, 0, SEEK_CUR) == 11);
#else
    CHECK(lseek(fd, 0, SEEK_CUR) == 11 + count);
#endif
    CHECK(close(fd) == 0);
    return 0;
}
