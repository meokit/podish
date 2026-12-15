// Boot twice on one persistent volume. The second boot has a cold page cache.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <linux/futex.h>
#include <netinet/in.h>
#include <pthread.h>
#include <sched.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "%s failed at %d, errno=%d\n", #expr, __LINE__, errno);                                    \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)

enum { count = 5120, resident = 16384 };
static unsigned char payload[resident + 4096];

static int word;

static void* park(void* unused) {
    (void)unused;
    CHECK(syscall(SYS_futex, &word, FUTEX_WAIT_PRIVATE, 0, NULL, NULL, 0) == 0);
    return NULL;
}

static void check_sibling_progress(int fd) {
    // This page is warm. A second OPFS read would wait behind the gate.
    unsigned char bytes[4096];
    CHECK(pread(fd, bytes, sizeof(bytes), resident) == sizeof(bytes));
    CHECK(!memcmp(bytes, payload + resident, sizeof(bytes)));

    pthread_t thread;
    CHECK(pthread_create(&thread, NULL, park, NULL) == 0);
    for (;;) {
        long n = syscall(SYS_futex, &word, FUTEX_WAKE_PRIVATE, 1, NULL, NULL, 0);
        if (n == 1)
            break;
        CHECK(n == 0);
        sched_yield();
    }
    CHECK(pthread_join(thread, NULL) == 0);

    int sock = socket(AF_INET, SOCK_DGRAM, 0);
    CHECK(sock >= 0);
    // 10.88.0.1 is the isolated JavaScript peer in this fixture.
    struct sockaddr_in addr = {.sin_family = AF_INET, .sin_port = htons(26054), .sin_addr.s_addr = htonl(0x0a580001)};
    CHECK(sendto(sock, "PING", 4, 0, (struct sockaddr*)&addr, sizeof(addr)) == 4);
    CHECK(recv(sock, bytes, sizeof(bytes), 0) == 4);
    CHECK(!memcmp(bytes, "PING", 4));
    CHECK(close(sock) == 0);
}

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
    unsigned char warm;
    CHECK(pread(fd, &warm, 1, resident) == 1 && warm == payload[resident]);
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
    check_sibling_progress(fd);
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
