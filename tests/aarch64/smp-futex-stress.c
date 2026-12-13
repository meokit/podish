#define _GNU_SOURCE
#include <errno.h>
#include <linux/futex.h>
#include <pthread.h>
#include <sched.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/syscall.h>
#include <time.h>
#include <unistd.h>

static _Atomic uint32_t request;
static _Atomic uint32_t acknowledged;
static _Atomic uint32_t queued_payload;
static _Atomic int finished;
static pthread_barrier_t start;

struct producer {
    uint32_t handoffs;
    uint64_t woken;
    int require_waiter;
    int bidirectional;
    int parked;
    uint64_t wake_time_ns;
};

static void fail(const char* operation) {
    perror(operation);
    _Exit(1);
}

static void await_value(_Atomic uint32_t* word, uint32_t expected) {
    for (;;) {
        uint32_t value = atomic_load_explicit(word, memory_order_acquire);
        if (value == expected)
            return;
        if (syscall(SYS_futex, word, FUTEX_WAIT_PRIVATE, value, NULL, NULL, 0) < 0 && errno != EAGAIN && errno != EINTR)
            fail("futex wait");
    }
}

static unsigned wake(_Atomic uint32_t* word) {
    long woken = syscall(SYS_futex, word, FUTEX_WAKE_BITSET_PRIVATE, 1, NULL, NULL, 1);
    if (woken < 0)
        fail("futex wake");
    return (unsigned)woken;
}

static unsigned publish(_Atomic uint32_t* word, uint32_t value) {
    atomic_store_explicit(word, value, memory_order_release);
    return wake(word);
}

static void await_registered_wake(_Atomic uint32_t* word) {
    while (syscall(SYS_futex, word, FUTEX_WAIT_PRIVATE, 0, NULL, NULL, 0) < 0)
        if (errno != EINTR)
            fail("queued futex wait");
}

// Give a concurrent peer a chance to register without forcing an owner
// syscall after every miss. Yield periodically for single-vCPU guests.
static void wake_registered(_Atomic uint32_t* word, int retry) {
    for (unsigned misses = 1; wake(word) == 0; ++misses)
        if (!retry || misses % 16 == 0)
            sched_yield();
}

static uint64_t monotonic_ns(void) {
    struct timespec t;
    if (clock_gettime(CLOCK_MONOTONIC, &t) != 0)
        fail("monotonic clock");
    return (uint64_t)t.tv_sec * 1000000000 + t.tv_nsec;
}

static void* produce(void* argument) {
    struct producer* producer = argument;
    pthread_barrier_wait(&start);
    for (uint32_t count = 1; count <= producer->handoffs; ++count) {
        uint64_t before = 0;
        if (producer->parked) {
            // Let the receiver remain asleep across several scheduler ticks.
            // A slow receiver still has to register before the wake succeeds.
            if (usleep(4000) != 0)
                fail("producer sleep");
            before = monotonic_ns();
        }
        if (producer->require_waiter) {
            // Leave the futex word at zero so its waiter cannot complete via
            // EAGAIN. The return of one verifies the transfer reached the queue.
            atomic_store_explicit(&queued_payload, count, memory_order_release);
            wake_registered(&request, producer->bidirectional);
            ++producer->woken;
        } else {
            producer->woken += publish(&request, count);
        }
        if (producer->bidirectional)
            await_registered_wake(&acknowledged);
        else
            await_value(&acknowledged, count);
        if (producer->parked)
            producer->wake_time_ns += monotonic_ns() - before;
    }
    return NULL;
}

static void* keep_peer_runnable(void* unused) {
    (void)unused;
    pthread_barrier_wait(&start);
    while (!atomic_load_explicit(&finished, memory_order_acquire))
        atomic_signal_fence(memory_order_acq_rel);
    return NULL;
}

int main(int argc, char** argv) {
    int bidirectional = argc == 3 && strcmp(argv[2], "handoff") == 0;
    int parked = argc == 3 && strcmp(argv[2], "parked") == 0;
    if (argc != 2 && (argc != 3 || (!bidirectional && !parked && strcmp(argv[2], "queued") != 0)))
        return 2;
    char* end;
    unsigned long count = strtoul(argv[1], &end, 10);
    if (end == argv[1] || *end || count == 0 || count >= UINT32_MAX)
        return 2;

    struct producer producer = {
        .handoffs = (uint32_t)count, .require_waiter = argc == 3, .bidirectional = bidirectional, .parked = parked};
    pthread_t sending, peer;
    if (pthread_barrier_init(&start, NULL, 3) != 0 || pthread_create(&sending, NULL, produce, &producer) != 0 ||
        pthread_create(&peer, NULL, keep_peer_runnable, NULL) != 0)
        return 3;

    struct timespec begin, finish;
    uint64_t checksum = 0, woken = 0;
    if (clock_gettime(CLOCK_MONOTONIC, &begin) != 0)
        fail("clock start");
    pthread_barrier_wait(&start);
    for (uint32_t expected = 1; expected <= producer.handoffs; ++expected) {
        if (producer.require_waiter) {
            await_registered_wake(&request);
            uint32_t payload = atomic_load_explicit(&queued_payload, memory_order_acquire);
            if (payload != expected)
                return 5;
            checksum += payload;
        } else {
            await_value(&request, expected);
            checksum += atomic_load_explicit(&request, memory_order_relaxed);
        }
        if (bidirectional) {
            wake_registered(&acknowledged, 1);
            ++woken;
        } else {
            woken += publish(&acknowledged, expected);
        }
    }
    if (pthread_join(sending, NULL) != 0)
        return 4;
    if (clock_gettime(CLOCK_MONOTONIC, &finish) != 0)
        fail("clock finish");
    atomic_store_explicit(&finished, 1, memory_order_release);
    if (pthread_join(peer, NULL) != 0)
        return 4;

    double elapsed = (finish.tv_sec - begin.tv_sec) + (finish.tv_nsec - begin.tv_nsec) / 1e9;
    printf("futex-check=%llu woken=%llu time=%.6f\n", (unsigned long long)checksum,
           (unsigned long long)(woken + producer.woken), elapsed);
    if (parked)
        printf("wake-ack-ns=%llu\n", (unsigned long long)(producer.wake_time_ns / count));
    return checksum == (uint64_t)count * (count + 1) / 2 ? 0 : 5;
}
