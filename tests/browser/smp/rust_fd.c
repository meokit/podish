#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>

enum { Threads = 8, Iterations = 256 };
static pthread_barrier_t gate;
static int original, replacement, raced;
static const unsigned long high = 0x1234567800000000UL;

static void check(int ok, int line) {
    if (!ok) {
        fprintf(stderr, "fd check failed at line %d (errno=%d)\n", line, errno);
        _Exit(1);
    }
}
#define CHECK(expr) check((expr), __LINE__)

static int sparse(int i) {
    return 700 + 37 * i;
}

// Linux narrows fd and command to 32 bits. Only bit 0 selects CLOEXEC.
static long get(int fd) {
    return syscall(SYS_fcntl, high | (unsigned)fd, high | F_GETFD, 0);
}

static long set(int fd, unsigned cloexec) {
    return syscall(SYS_fcntl, high | (unsigned)fd, high | F_SETFD, high | 0xfffffffeU | cloexec);
}

static void invalid(int fd) {
    CHECK(get(fd) == -1 && errno == EBADF);
    CHECK(set(fd, 1) == -1 && errno == EBADF);
}

static void* worker(void* arg) {
    int id = (int)(uintptr_t)arg;
    int fd = sparse(id);
    pthread_barrier_wait(&gate);
    CHECK(get(fd) == FD_CLOEXEC);
    for (int i = 0; i < Iterations; ++i) {
        int flag = (i + id) & 1;
        CHECK(set(fd, flag) == 0);
        CHECK(get(fd) == flag);
        CHECK(get(original) == FD_CLOEXEC);
        // Other lanes may have changed this shared bit by the next syscall.
        CHECK(set(raced, flag) == 0);
        long observed = get(raced);
        CHECK(observed == 0 || observed == FD_CLOEXEC);
        if (i == Iterations / 2) {
            int copy = dup(fd);
            CHECK(copy >= 0 && get(copy) == 0);
            CHECK(set(copy, !flag) == 0 && get(fd) == flag);
            CHECK(close(copy) == 0);
            invalid(-1);
        }
    }

    // Read another thread's updates through the same table before any close.
    CHECK(set(fd, id & 1) == 0);
    CHECK(set(raced, 1) == 0);
    pthread_barrier_wait(&gate);
    int neighbor = (id + 1) % Threads;
    CHECK(get(sparse(neighbor)) == (neighbor & 1) && get(raced) == FD_CLOEXEC);
    pthread_barrier_wait(&gate);

    // Replace the file, reusing exactly the old descriptor number.
    CHECK(close(fd) == 0);
    invalid(fd);
    CHECK(dup3(replacement, fd, O_CLOEXEC) == fd);
    CHECK(get(fd) == FD_CLOEXEC);
    char byte;
    CHECK(pread(fd, &byte, 1, 0) == 1 && byte == 'B');
    return NULL;
}

int main(void) {
    original = memfd_create("original", MFD_CLOEXEC);
    replacement = memfd_create("replacement", 0);
    CHECK(original >= 0 && replacement >= 0);
    CHECK(write(original, "A", 1) == 1 && write(replacement, "B", 1) == 1);
    raced = dup(original);
    CHECK(raced >= 0 && get(raced) == 0);
    CHECK(pthread_barrier_init(&gate, NULL, Threads) == 0);
    pthread_t threads[Threads];
    for (int i = 0; i < Threads; ++i) {
        CHECK(fcntl(original, F_DUPFD_CLOEXEC, sparse(i)) == sparse(i));
        CHECK(pthread_create(&threads[i], NULL, worker, (void*)(uintptr_t)i) == 0);
    }
    for (int i = 0; i < Threads; ++i)
        CHECK(pthread_join(threads[i], NULL) == 0);

    pid_t child = fork();
    CHECK(child >= 0);
    if (!child) {
        CHECK(get(original) == FD_CLOEXEC && get(sparse(0)) == FD_CLOEXEC);
        CHECK(set(original, 0) == 0 && get(original) == 0);
        CHECK(close(sparse(0)) == 0);
        invalid(sparse(0));
        _Exit(0);
    }
    int status;
    CHECK(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    CHECK(get(original) == FD_CLOEXEC && get(replacement) == 0);
    for (int i = 0; i < Threads; ++i) {
        CHECK(get(sparse(i)) == FD_CLOEXEC);
        CHECK(close(sparse(i)) == 0);
    }
    CHECK(close(original) == 0 && close(replacement) == 0 && close(raced) == 0);
    printf("rust-fd-ok cpus=%ld threads=%d iterations=%d\n", sysconf(_SC_NPROCESSORS_ONLN), Threads, Iterations);
    return 0;
}
