// CPU-bound overcommitted AArch64 guest for the B23e ready-lease switch proof.
// No timing claims: deterministic recurrence, bounded synchronization waits,
// independent per-thread checksums, pinned placement and unique TIDs only.
#define _GNU_SOURCE
#include <errno.h>
#include <limits.h>
#include <linux/futex.h>
#include <pthread.h>
#include <sched.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/syscall.h>
#include <time.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "lease-switch check failed at line %d: %s (errno=%d)\n", __LINE__, #expr, errno);          \
            _Exit(1);                                                                                                  \
        }                                                                                                              \
    } while (0)

enum {
    MaxCpus = 4,
    ThreadsPerCpu = 3,
    MaxThreads = MaxCpus * ThreadsPerCpu,
    Rounds = 8,
    Passes = 16,
    Iterations = 160000,
    WaitTimeoutMs = 60000,
};

struct worker {
    pthread_t thread;
    unsigned index;
    unsigned cpu;
    int tid;
    uint64_t checksum;
};

struct barrier {
    _Atomic unsigned count;
    _Atomic unsigned generation;
    unsigned parties;
};

static pid_t leader;
static unsigned cpus;
static struct barrier ready_barrier;
static struct barrier start_barrier;
static struct barrier done_barrier;

static uint64_t monotonic_ms(void) {
    struct timespec now;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &now) == 0);
    return (uint64_t)now.tv_sec * 1000u + (uint64_t)now.tv_nsec / 1000000u;
}

static void barrier_init(struct barrier* barrier, unsigned parties) {
    atomic_init(&barrier->count, 0);
    atomic_init(&barrier->generation, 0);
    barrier->parties = parties;
}

static void barrier_wait(struct barrier* barrier, unsigned timeout_ms) {
    uint64_t deadline = monotonic_ms() + timeout_ms;
    unsigned generation = atomic_load_explicit(&barrier->generation, memory_order_acquire);
    if (atomic_fetch_add_explicit(&barrier->count, 1, memory_order_acq_rel) + 1 == barrier->parties) {
        atomic_store_explicit(&barrier->count, 0, memory_order_relaxed);
        atomic_fetch_add_explicit(&barrier->generation, 1, memory_order_release);
        syscall(SYS_futex, (uint32_t*)&barrier->generation, FUTEX_WAKE, INT_MAX, NULL, NULL, 0);
        return;
    }
    for (;;) {
        if (atomic_load_explicit(&barrier->generation, memory_order_acquire) != generation)
            return;
        uint64_t now = monotonic_ms();
        CHECK(now < deadline);
        uint64_t remaining = deadline - now;
        struct timespec timeout = {
            .tv_sec = (time_t)(remaining / 1000u),
            .tv_nsec = (long)(remaining % 1000u) * 1000000L,
        };
        long result = syscall(SYS_futex, (uint32_t*)&barrier->generation, FUTEX_WAIT, generation, &timeout, NULL, 0);
        CHECK(result == 0 || (result == -1 && (errno == EAGAIN || errno == EINTR)));
    }
}

static void pin_cpu(unsigned cpu) {
    CHECK(cpu < cpus);
    unsigned long mask = 1ul << cpu;
    CHECK(syscall(SYS_sched_setaffinity, 0, sizeof(mask), &mask) == 0);
    CHECK(sched_yield() == 0);
    unsigned long actual = 0;
    CHECK(syscall(SYS_sched_getaffinity, 0, sizeof(actual), &actual) == sizeof(actual));
    CHECK(actual == mask);
    unsigned got = ~0u;
    CHECK(syscall(SYS_getcpu, &got, NULL, NULL) == 0 && got == cpu);
}

static __attribute__((noinline)) uint64_t compute(uint64_t seed, unsigned pass) {
    uint64_t value = UINT64_C(0x243f6a8885a308d3) ^ seed;
    __asm__ volatile("" : "+r"(value) : "r"((uint64_t)pass));
    for (unsigned long i = 0; i < Iterations; ++i) {
        value ^= value >> 12;
        value ^= value << 25;
        value ^= value >> 27;
        value *= UINT64_C(0x2545f4914f6cdd1d);
        __asm__ volatile("" : "+r"(value));
    }
    return value;
}

static uint64_t thread_seed(unsigned index) {
    return (uint64_t)(index + 1) * UINT64_C(0x9e3779b97f4a7c15);
}

static void* worker_main(void* argument) {
    struct worker* worker = argument;
    worker->tid = (int)syscall(SYS_gettid);
    CHECK(worker->tid > 0 && worker->tid != leader);
    pin_cpu(worker->cpu);
    barrier_wait(&ready_barrier, WaitTimeoutMs);
    uint64_t seed = thread_seed(worker->index);
    for (unsigned round = 1; round <= Rounds; ++round) {
        barrier_wait(&start_barrier, WaitTimeoutMs);
        for (unsigned pass = 1; pass <= Passes; ++pass)
            worker->checksum += compute(seed, pass);
        CHECK(syscall(SYS_gettid) == worker->tid && getpid() == leader);
        pin_cpu(worker->cpu);
        barrier_wait(&done_barrier, WaitTimeoutMs);
    }
    return worker;
}

int main(void) {
    leader = getpid();
    CHECK(leader == (pid_t)syscall(SYS_gettid));
    long detected = sysconf(_SC_NPROCESSORS_ONLN);
    CHECK(detected >= 1 && detected <= MaxCpus);
    cpus = (unsigned)detected;
    unsigned threads = cpus * ThreadsPerCpu;
    CHECK(threads >= 1 && threads <= MaxThreads);

    unsigned parties = threads;
    barrier_init(&ready_barrier, parties);
    barrier_init(&start_barrier, parties);
    barrier_init(&done_barrier, parties);

    struct worker workers[MaxThreads];
    for (unsigned index = 0; index < threads; ++index) {
        workers[index] = (struct worker){
            .thread = 0,
            .index = index,
            .cpu = index % cpus,
            .tid = 0,
            .checksum = 0,
        };
        CHECK(pthread_create(&workers[index].thread, NULL, worker_main, &workers[index]) == 0);
    }

    uint64_t total = 0;
    for (unsigned index = 0; index < threads; ++index) {
        void* joined = NULL;
        CHECK(pthread_join(workers[index].thread, &joined) == 0 && joined == &workers[index]);
        CHECK(workers[index].tid > 0 && workers[index].tid != leader);
        for (unsigned peer = 0; peer < index; ++peer)
            CHECK(workers[index].tid != workers[peer].tid);
        uint64_t expected = compute(thread_seed(index), 0) * (uint64_t)(Rounds * Passes);
        CHECK(workers[index].checksum == expected);
        CHECK(workers[index].cpu == index % cpus);
        total += workers[index].checksum;
    }

    for (unsigned index = 0; index < threads; ++index) {
        printf("lease-switch-thread index=%u cpu=%u tid=%d checksum=%llu\n", workers[index].index, workers[index].cpu,
               workers[index].tid, (unsigned long long)workers[index].checksum);
    }
    printf("lease-switch-ok cpus=%u threads=%u rounds=%u passes=%u iterations=%u checksum=%llu owner_tid=%d\n", cpus,
           threads, Rounds, Passes, Iterations, (unsigned long long)total, (int)leader);
    return 0;
}
