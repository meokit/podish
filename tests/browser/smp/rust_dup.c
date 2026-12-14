#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>

enum { Threads = 8, Iterations = 128, Burst = 65 };
static const char payload[] = "0123456789abcdefghijklmnopqrstuv";
static pthread_barrier_t gate;
static int source, held[Threads];
static char consumed[Threads];

static void check(int ok, int line) {
    if (!ok) {
        fprintf(stderr, "dup check failed at line %d (errno=%d)\n", line, errno);
        _Exit(1);
    }
}
#define CHECK(expr) check((expr), __LINE__)

static int flags(int fd) {
    return syscall(SYS_fcntl, fd, F_GETFD, 0);
}

static int slot(int id) {
    return 700 + id * 30;
}

static void* worker(void* arg) {
    int id = (int)(uintptr_t)arg;
    int sparse = slot(id);
    _Alignas(16) char buffer[16];
    pthread_barrier_wait(&gate);
    for (int i = 0; i < Iterations; ++i) {
        // Keep dup/close adjacent so both operations fit in one worker round.
        int copy = syscall(SYS_dup, source);
        CHECK(copy >= 0 && syscall(SYS_close, copy) == 0);

        int cloexec = (i + id) & 1;
        int cmd = cloexec ? F_DUPFD_CLOEXEC : F_DUPFD;
        int fd = syscall(SYS_fcntl, source, cmd, sparse);
        CHECK(fd == sparse && flags(fd) == cloexec);
        if (!i) {
            int next = syscall(SYS_fcntl, source, F_DUPFD, sparse);
            CHECK(next == sparse + 1 && flags(next) == 0);
            CHECK(syscall(SYS_close, next) == 0);
        }
        CHECK(flags(source) == FD_CLOEXEC);
        CHECK(syscall(SYS_close, fd) == 0);

        size_t offset = (i + id) % 16;
        memset(buffer, 0, sizeof(buffer));
        CHECK(syscall(SYS_pread64, source, buffer, sizeof(buffer), offset) == sizeof(buffer));
        CHECK(memcmp(buffer, payload + offset, sizeof(buffer)) == 0);
    }
    CHECK(syscall(SYS_close, sparse) == -1 && errno == EBADF);
    CHECK(syscall(SYS_dup, sparse) == -1 && errno == EBADF);
    CHECK(syscall(SYS_fcntl, sparse, F_DUPFD, 0) == -1 && errno == EBADF);
    CHECK(syscall(SYS_pread64, sparse, buffer, 1, 0) == -1 && errno == EBADF);
    size_t length = sizeof(payload) - 1;
    memset(buffer, '#', sizeof(buffer));
    CHECK(syscall(SYS_pread64, source, buffer, sizeof(buffer), length - 2) == 2);
    CHECK(memcmp(buffer, payload + length - 2, 2) == 0 && buffer[2] == '#');
    CHECK(syscall(SYS_pread64, source, buffer, sizeof(buffer), length) == 0);

    // Keep one duplicate per worker across a scheduler handoff. Consume from
    // a neighbor's duplicate to check both the table and shared file offset.
    held[id] = syscall(SYS_dup, source);
    CHECK(held[id] >= 0 && flags(held[id]) == 0);
    CHECK(lseek(held[id], 0, SEEK_CUR) == 0);
    pthread_barrier_wait(&gate);
    for (int j = 0; j < Threads; ++j)
        CHECK(j == id || held[id] != held[j]);
    int other = held[(id + 1) % Threads];
    CHECK(read(other, &consumed[id], 1) == 1);
    CHECK(close(other) == 0);

    // Exceed the 64 transient slots in a single table. All surviving copies
    // remain usable through an owner handoff even when the fast path fills.
    int copies[Burst];
    for (int i = 0; i < Burst; ++i) {
        copies[i] = syscall(SYS_dup, source);
        CHECK(copies[i] >= 0);
    }
    pthread_barrier_wait(&gate);
    CHECK(lseek(copies[0], 0, SEEK_CUR) == Threads);
    for (int i = 0; i < Burst; ++i) {
        CHECK(flags(copies[i]) == 0);
        CHECK(close(copies[i]) == 0);
    }

    // Keep an indexed duplicate alive past thread exit for the fork below.
    CHECK(syscall(SYS_fcntl, source, F_DUPFD_CLOEXEC, sparse) == sparse);
    pthread_barrier_wait(&gate);
    // Reuse the hot source number with a different cached page. Its old
    // offset and bytes must survive only on the existing sparse duplicates.
    if (!id) {
        int replacement = memfd_create("replacement", 0);
        CHECK(replacement >= 0 && write(replacement, "new", 3) == 3);
        CHECK(dup3(replacement, source, O_CLOEXEC) == source);
        CHECK(close(replacement) == 0);
    }
    pthread_barrier_wait(&gate);
    for (int i = 0; i < 32; ++i) {
        CHECK(syscall(SYS_pread64, source, buffer, 3, 0) == 3 && memcmp(buffer, "new", 3) == 0);
        CHECK(syscall(SYS_pread64, sparse, buffer, 3, 0) == 3 && memcmp(buffer, payload, 3) == 0);
    }
    return NULL;
}

int main(void) {
    source = memfd_create("shared", MFD_CLOEXEC);
    CHECK(source >= 0 && write(source, payload, sizeof(payload) - 1) == sizeof(payload) - 1);
    CHECK(lseek(source, 0, SEEK_SET) == 0);
    CHECK(pthread_barrier_init(&gate, NULL, Threads) == 0);
    pthread_t threads[Threads];
    for (int i = 0; i < Threads; ++i)
        CHECK(pthread_create(&threads[i], NULL, worker, (void*)(uintptr_t)i) == 0);
    unsigned seen = 0;
    for (int i = 0; i < Threads; ++i) {
        CHECK(pthread_join(threads[i], NULL) == 0);
        unsigned index = consumed[i] - '0';
        CHECK(index < Threads);
        seen |= 1u << index;
    }
    CHECK(seen == (1u << Threads) - 1 && lseek(slot(0), 0, SEEK_CUR) == Threads);
    for (int i = 0; i < Threads; ++i) {
        CHECK(flags(held[i]) == -1 && errno == EBADF);
        CHECK(flags(slot(i)) == FD_CLOEXEC);
    }
    pid_t child = fork();
    CHECK(child >= 0);
    if (!child) {
        char byte;
        CHECK(close(source) == 0 && flags(slot(0)) == FD_CLOEXEC);
        CHECK(read(slot(0), &byte, 1) == 1 && byte == payload[Threads]);
        CHECK(close(slot(0)) == 0 && flags(slot(0)) == -1 && errno == EBADF);
        _Exit(0);
    }
    int status;
    CHECK(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    CHECK(flags(source) == FD_CLOEXEC && flags(slot(0)) == FD_CLOEXEC);
    CHECK(lseek(source, 0, SEEK_CUR) == 3 && lseek(slot(1), 0, SEEK_CUR) == Threads + 1);
    CHECK(close(source) == 0);
    CHECK(write(slot(0), "!", 1) == 1);
    char byte;
    CHECK(pread(slot(1), &byte, 1, Threads + 1) == 1 && byte == '!');
    for (int i = 0; i < Threads; ++i)
        CHECK(close(slot(i)) == 0);
    printf("rust-dup-ok cpus=%ld threads=%d iterations=%d\n", sysconf(_SC_NPROCESSORS_ONLN), Threads, Iterations);
    return 0;
}
