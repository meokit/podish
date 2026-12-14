#define _GNU_SOURCE
#include <errno.h>
#include <inttypes.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <time.h>

enum { worker_count = 8 };
static pthread_barrier_t ready, start;

struct worker {
    unsigned index;
    unsigned long iterations;
    uint64_t result;
};

/* The dependent recurrence keeps each worker runnable without syscalls. */
static uint64_t compute(unsigned index, unsigned long iterations) {
    uint64_t value = UINT64_C(0x9e3779b97f4a7c15) ^ (index + 1);
    for (unsigned long i = 0; i < iterations; ++i) {
        value ^= value >> 12;
        value ^= value << 25;
        value ^= value >> 27;
        value *= UINT64_C(0x2545f4914f6cdd1d);
    }
    return value;
}

static void* run(void* arg) {
    struct worker* worker = arg;
    pthread_barrier_wait(&ready);
    pthread_barrier_wait(&start);
    worker->result = compute(worker->index, worker->iterations);
    return NULL;
}

static uint64_t nanoseconds(struct timespec value) {
    return (uint64_t)value.tv_sec * UINT64_C(1000000000) + (uint64_t)value.tv_nsec;
}

int main(int argc, char** argv) {
    if (argc != 2 || argv[1][0] == '-')
        return 2;
    char* end;
    errno = 0;
    unsigned long iterations = strtoul(argv[1], &end, 10);
    if (errno || end == argv[1] || *end || iterations == 0)
        return 2;

    pthread_t threads[worker_count];
    struct worker workers[worker_count];
    if (pthread_barrier_init(&ready, NULL, worker_count + 1) || pthread_barrier_init(&start, NULL, worker_count + 1))
        return 3;
    for (unsigned i = 0; i < worker_count; ++i) {
        workers[i] = (struct worker){.index = i, .iterations = iterations};
        if (pthread_create(&threads[i], NULL, run, &workers[i]))
            return 4;
    }
    struct timespec begin, end_time;
    pthread_barrier_wait(&ready);
    if (clock_gettime(CLOCK_MONOTONIC, &begin))
        return 5;
    pthread_barrier_wait(&start);
    for (unsigned i = 0; i < worker_count; ++i)
        if (pthread_join(threads[i], NULL))
            return 6;
    if (clock_gettime(CLOCK_MONOTONIC, &end_time))
        return 7;
    pthread_barrier_destroy(&start);
    pthread_barrier_destroy(&ready);

    uint64_t checksum = 0;
    for (unsigned i = 0; i < worker_count; ++i) {
        uint64_t expected = compute(i, iterations);
        if (workers[i].result != expected) {
            fprintf(stderr, "worker %u: got %" PRIx64 ", expected %" PRIx64 "\n", i, workers[i].result, expected);
            return 8;
        }
        checksum ^= workers[i].result;
    }
    printf("smp-ready-stress-ok iterations=%lu checksum=%016" PRIx64 " time=%.6f\n", iterations, checksum,
           (nanoseconds(end_time) - nanoseconds(begin)) / 1e9);
    return 0;
}
