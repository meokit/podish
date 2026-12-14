#define _GNU_SOURCE
#include <errno.h>
#include <pthread.h>
#include <sched.h>
#include <stdio.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <sys/time.h>
#include <time.h>
#include <unistd.h>

enum { Threads = 8, Iterations = 512 };
static pthread_barrier_t start;
static int fd;
static long cpus;
static struct timespec start_wall, start_mono;
static _Alignas(4096) long pages[Threads][1024];
static const int calls[] = {SYS_getpid, SYS_getppid, SYS_getuid, SYS_geteuid, SYS_getgid, SYS_getegid};
static long expected[sizeof calls / sizeof *calls];

struct result {
    long tid;
    long position;
    int completed;
    int failed;
};

static int queries(long tid, struct timespec* previous) {
    struct timespec now = {-1, -1}, wall = {-1, -1}, resolution = {-1, -1};
    struct timeval tv = {-1, -1};
    unsigned long affinity = 0;
    int priority = -1;
    if (syscall(SYS_clock_gettime, CLOCK_MONOTONIC, &now) || now.tv_nsec < 0 || now.tv_nsec >= 1000000000 ||
        now.tv_sec < previous->tv_sec || (now.tv_sec == previous->tv_sec && now.tv_nsec < previous->tv_nsec))
        return 10;
    *previous = now;
    if (syscall(SYS_clock_gettime, CLOCK_REALTIME, &wall) || wall.tv_sec < start_wall.tv_sec - 1 ||
        wall.tv_sec > start_wall.tv_sec + 60 || wall.tv_nsec < 0 || wall.tv_nsec >= 1000000000)
        return 11;
    if (syscall(SYS_gettimeofday, &tv, NULL) || tv.tv_sec < start_wall.tv_sec - 1 ||
        tv.tv_sec > start_wall.tv_sec + 60 || tv.tv_usec < 0 || tv.tv_usec >= 1000000)
        return 12;
    if (syscall(SYS_clock_getres, CLOCK_MONOTONIC, &resolution) || resolution.tv_sec || resolution.tv_nsec != 1000000)
        return 13;
    if (syscall(SYS_sched_getscheduler, tid) != SCHED_OTHER || syscall(SYS_sched_getparam, 0, &priority) || priority)
        return 14;
    if (syscall(SYS_sched_getaffinity, tid, sizeof affinity, &affinity) != sizeof affinity ||
        affinity != (1UL << cpus) - 1)
        return 15;
    return 0;
}

static int fallback(long* page) {
    // The two output words straddle adjacent pages in the ELF's BSS, away
    // from the admitted stack page. Check the complete copy and both guards.
    page[510] = page[511] = page[512] = page[513] = -1;
    if (syscall(SYS_clock_getres, CLOCK_REALTIME, &page[511]) || page[510] != -1 || page[511] || page[512] != 1000000 ||
        page[513] != -1)
        return 16;
    if (syscall(SYS_clock_gettime, CLOCK_MONOTONIC, (void*)1) != -1 || errno != EFAULT)
        return 17;
    return 0;
}

static struct result results[Threads];

static void* run(void* arg) {
    struct result* r = arg;
    struct timespec previous = start_mono;
    r->tid = syscall(SYS_gettid);
    pthread_barrier_wait(&start);
    for (int i = 0; i < Iterations; ++i) {
        for (unsigned j = 0; j < sizeof calls / sizeof *calls; ++j)
            if (syscall(calls[j]) != expected[j])
                return NULL;
        if (syscall(SYS_gettid) != r->tid)
            return NULL;
        if (i % 16 == 0 && (r->failed = queries(r->tid, &previous)))
            return NULL;
        if (i == Iterations / 4 && (r->failed = fallback(pages[r - results])))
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
    // Check both realtime calls against the single-task clock. The browser
    // harness imposes a 60-second deadline on this entire guest.
    if (syscall(SYS_clock_gettime, CLOCK_REALTIME, &start_wall) ||
        syscall(SYS_clock_gettime, CLOCK_MONOTONIC, &start_mono))
        return 9;
    cpus = sysconf(_SC_NPROCESSORS_ONLN);
    if (cpus != 2 && cpus != 4)
        return 8;
    fd = memfd_create("rust-svc", 0);
    if (fd < 0 || pthread_barrier_init(&start, NULL, Threads + 1))
        return 2;
    pthread_t workers[Threads];
    for (int i = 0; i < Threads; ++i)
        if (pthread_create(&workers[i], NULL, run, &results[i]))
            return 3;
    pthread_barrier_wait(&start);
    for (int i = 0; i < Threads; ++i) {
        if (pthread_join(workers[i], NULL))
            return 4;
        struct result r = results[i];
        if (r.failed)
            return r.failed;
        if (r.tid <= 0 || r.tid == expected[0] || r.completed != Iterations || r.position < 1 || r.position > Threads)
            return 5;
        for (int j = 0; j < i; ++j)
            if (r.tid == results[j].tid || r.position == results[j].position)
                return 6;
    }
    if (lseek(fd, 0, SEEK_CUR) != Threads || close(fd))
        return 7;
    printf("rust-svc-ok cpus=%ld threads=%d iterations=%d\n", cpus, Threads, Iterations);
    return 0;
}
