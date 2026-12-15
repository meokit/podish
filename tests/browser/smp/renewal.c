// Fixed pure-CPU arithmetic on N threads (main plus N-1 child pthreads).
#include <inttypes.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <unistd.h>

enum { MaxThreads = 64, Iterations = 16000000, MainIterations = 24000000 };

#define AFFINE_MULT UINT64_C(0x5851f42d4c957f2d)
#define AFFINE_ADD UINT64_C(0x14057b7ef767814f)
#define SEED_MULT UINT64_C(0x9e3779b97f4a7c15)
#define SEED_XOR UINT64_C(0xd1b54a32d192ed03)
#define FINAL_MULT UINT64_C(0x94d049bb133111eb)
#define FINAL_ADD UINT64_C(0xbf58476d1ce4e5b9)
#define HASH_BASIS UINT64_C(0x6a09e667f3bcc909)

static uint64_t results[MaxThreads];

static inline uint64_t mix(uint64_t x) {
    x = (x ^ (x >> 30)) * UINT64_C(0xbf58476d1ce4e5b9);
    x = (x ^ (x >> 27)) * UINT64_C(0x94d049bb133111eb);
    return x ^ (x >> 31);
}

static __attribute__((noinline)) uint64_t compute(uint64_t id) {
    uint64_t state = ((id + 1) * SEED_MULT) ^ SEED_XOR;
    uint32_t iterations = id == 0 ? MainIterations : Iterations;
    for (uint32_t i = 0; i < iterations; ++i) {
        state = state * AFFINE_MULT + AFFINE_ADD;
        __asm__ volatile("" : "+r"(state));
    }
    return mix(state ^ (id * FINAL_MULT + FINAL_ADD));
}

static void* worker(void* arg) {
    uintptr_t id = (uintptr_t)arg;
    results[id] = compute((uint64_t)id);
    return NULL;
}

int main(void) {
    long n = sysconf(_SC_NPROCESSORS_ONLN);
    if (n < 1 || n > MaxThreads)
        return 10;
    pthread_t threads[MaxThreads];
    for (uintptr_t id = 1; id < (uintptr_t)n; ++id)
        if (pthread_create(&threads[id], NULL, worker, (void*)id))
            return 2;
    results[0] = compute(0);
    for (uintptr_t id = 1; id < (uintptr_t)n; ++id)
        if (pthread_join(threads[id], NULL))
            return 3;
    uint64_t total = HASH_BASIS;
    for (uint64_t id = 0; id < (uint64_t)n; ++id)
        total = mix(total ^ results[id] ^ (id + 1));
    printf("renewal-cpus=%ld\n", n);
    for (uint64_t id = 0; id < (uint64_t)n; ++id)
        printf("renewal-worker id=%" PRIu64 " checksum=%016" PRIx64 "\n", id, results[id]);
    printf("renewal-ok cpus=%ld checksum=%016" PRIx64 "\n", n, total);
    return 0;
}
