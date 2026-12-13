// Fixed work: four pthreads, independent buffers, same ELF at every vCPU count.
#include <inttypes.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <time.h>
#include <unistd.h>

#ifndef SCALE
#define SCALE 1
#endif

enum { Threads = 4, Samples = 7, Words = 4096 };
static pthread_barrier_t gate;
static _Atomic unsigned completed;
static _Alignas(4096) uint64_t buffers[Threads][Words];
static uint64_t result[Threads];

static uint64_t now_ns(void) {
    struct timespec t;
    if (clock_gettime(CLOCK_MONOTONIC, &t))
        abort();
    return t.tv_sec * UINT64_C(1000000000) + t.tv_nsec;
}

// SplitMix64 finalizer.
static inline uint64_t mix(uint64_t x) {
    x = (x ^ (x >> 30)) * UINT64_C(0xbf58476d1ce4e5b9);
    x = (x ^ (x >> 27)) * UINT64_C(0x94d049bb133111eb);
    return x ^ (x >> 31);
}

static void* worker(void* arg) {
    uintptr_t id = (uintptr_t)arg;
    uint64_t* buf = buffers[id];
    for (int mode = 0; mode < 2; ++mode) {
        for (int trial = -2; trial < Samples; ++trial) {
            uint64_t seed = id + (trial + 3) * 17;
            for (int i = 0; i < Words; i++)
                buf[i] = seed + i;
            pthread_barrier_wait(&gate);
            if (!mode) {
                for (int i = 0; i < 2000000 * SCALE; i++)
                    seed = mix(seed + i);
            } else {
                for (int pass = 0; pass < 256 * SCALE; pass++) {
                    for (int i = 0; i < Words; i++) {
                        seed = mix(seed + buf[i]);
                        buf[i] = seed;
                    }
                }
            }
            result[id] = seed;
            atomic_fetch_add(&completed, 1);
            pthread_barrier_wait(&gate);
        }
    }
    return NULL;
}

int main(void) {
    pthread_t threads[Threads];
    printf("cpus=%ld\n", sysconf(_SC_NPROCESSORS_ONLN));
    if (pthread_barrier_init(&gate, NULL, Threads + 1))
        return 1;
    for (uintptr_t i = 0; i < Threads; ++i)
        if (pthread_create(&threads[i], NULL, worker, (void*)i))
            return 2;
    for (int mode = 0; mode < 2; ++mode) {
        for (int trial = -2; trial < Samples; ++trial) {
            uint64_t start = now_ns();
            pthread_barrier_wait(&gate);
            pthread_barrier_wait(&gate);
            uint64_t elapsed = now_ns() - start;
            if (atomic_exchange(&completed, 0) != Threads)
                return 3;
            uint64_t sum = 0;
            for (int i = 0; i < Threads; i++)
                sum = sum * 37 + result[i];
            if (trial >= 0)
                printf("sample %s %d %" PRIu64 " %016" PRIx64 "\n", mode ? "buffer" : "compute", trial, elapsed, sum);
        }
    }
    for (int i = 0; i < Threads; ++i)
        if (pthread_join(threads[i], NULL))
            return 4;
    return 0;
}
