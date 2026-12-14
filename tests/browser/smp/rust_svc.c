#define _GNU_SOURCE
#include <pthread.h>
#include <stdio.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <unistd.h>

enum { Threads = 8, Iterations = 512 };
static pthread_barrier_t start;
static int fd;
static const int calls[] = {SYS_getpid, SYS_getppid, SYS_getuid, SYS_geteuid, SYS_getgid, SYS_getegid};
static long expected[sizeof calls / sizeof *calls];

struct result {
    long tid;
    long position;
    int completed;
};

static void* run(void* arg) {
    struct result* r = arg;
    r->tid = syscall(SYS_gettid);
    pthread_barrier_wait(&start);
    for (int i = 0; i < Iterations; ++i) {
        for (unsigned j = 0; j < sizeof calls / sizeof *calls; ++j)
            if (syscall(calls[j]) != expected[j])
                return NULL;
        if (syscall(SYS_gettid) != r->tid)
            return NULL;
        // The owner must execute this non-idempotent fallback exactly once.
        if (i == Iterations / 2)
            r->position = syscall(SYS_lseek, fd, 1, SEEK_CUR);
        ++r->completed;
    }
    return NULL;
}

int main(void) {
    // Take the reference values before any parallel round is possible.
    for (unsigned j = 0; j < sizeof calls / sizeof *calls; ++j)
        if ((expected[j] = syscall(calls[j])) < 0)
            return 1;
    fd = memfd_create("rust-svc", 0);
    if (fd < 0 || pthread_barrier_init(&start, NULL, Threads + 1))
        return 2;
    pthread_t workers[Threads];
    struct result results[Threads] = {0};
    for (int i = 0; i < Threads; ++i)
        if (pthread_create(&workers[i], NULL, run, &results[i]))
            return 3;
    pthread_barrier_wait(&start);
    for (int i = 0; i < Threads; ++i) {
        if (pthread_join(workers[i], NULL))
            return 4;
        struct result r = results[i];
        if (r.tid <= 0 || r.tid == expected[0] || r.completed != Iterations || r.position < 1 || r.position > Threads)
            return 5;
        for (int j = 0; j < i; ++j)
            if (r.tid == results[j].tid || r.position == results[j].position)
                return 6;
    }
    if (lseek(fd, 0, SEEK_CUR) != Threads || close(fd))
        return 7;
    printf("rust-svc-ok cpus=%ld threads=%d iterations=%d\n", sysconf(_SC_NPROCESSORS_ONLN), Threads, Iterations);
    return 0;
}
