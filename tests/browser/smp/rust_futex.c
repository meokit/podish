#define _GNU_SOURCE
#include <errno.h>
#include <linux/futex.h>
#include <pthread.h>
#include <sched.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <time.h>
#include <unistd.h>

enum { Pairs = 4, Rounds = 40 };
enum mode { Plain, Masked, Timed, Shared, Requeue, Modes };
struct pair {
    uint32_t request, moved, ack;
    _Atomic unsigned sent, received;
    unsigned checksum;
};
static struct pair pairs[Pairs];
static uint32_t* shared;
static pthread_barrier_t start;

static void check(int ok, int line) {
    if (!ok) {
        fprintf(stderr, "futex check failed at line %d (errno=%d)\n", line, errno);
        _Exit(1);
    }
}
#define CHECK(expr) check((expr), __LINE__)

static uint32_t* word(struct pair* p, enum mode mode) {
    return mode == Shared ? &shared[p - pairs] : &p->request;
}

// The words stay at zero. A successful transfer requires a registered
// waiter, not just observing a changed value and returning EAGAIN.
static void wait_one(uint32_t* address, enum mode mode) {
    struct timespec timeout = {.tv_sec = 10};
    int op = mode == Shared ? FUTEX_WAIT : FUTEX_WAIT_PRIVATE;
    if (mode == Masked || mode == Requeue)
        op = FUTEX_WAIT_BITSET_PRIVATE;
    CHECK(syscall(SYS_futex, address, op, 0, mode == Timed ? &timeout : NULL, NULL, 2) == 0);
}

static void wake_one(uint32_t* address, enum mode mode, uint32_t* moved) {
    if (mode == Requeue) {
        // Move a private waiter on the owner and wake its ticket on the new key.
        long n;
        while ((n = syscall(SYS_futex, address, FUTEX_CMP_REQUEUE_PRIVATE, 0, 1, moved, 0)) == 0)
            sched_yield();
        CHECK(n == 1);
        address = moved;
        mode = Masked;
    }
    for (;;) {
        int op = mode == Shared ? FUTEX_WAKE : FUTEX_WAKE_PRIVATE;
        if (mode == Masked) {
            op = FUTEX_WAKE_BITSET_PRIVATE;
            CHECK(syscall(SYS_futex, address, op, 1, NULL, NULL, 1) == 0);
        }
        long n = syscall(SYS_futex, address, op, 1, NULL, NULL, 2);
        if (n == 1)
            return;
        CHECK(n == 0);
        sched_yield();
    }
}

static void* send(void* data) {
    struct pair* p = data;
    pthread_barrier_wait(&start);
    for (unsigned i = 1; i <= Rounds; ++i) {
        enum mode mode = i % Modes;
        atomic_store_explicit(&p->sent, i, memory_order_release);
        wake_one(word(p, mode), mode, &p->moved);
        wait_one(&p->ack, Plain);
        CHECK(atomic_load_explicit(&p->received, memory_order_acquire) == i);
    }
    return NULL;
}

static void* receive(void* data) {
    struct pair* p = data;
    uint32_t empty = 0;
    pthread_barrier_wait(&start);
    for (unsigned i = 1; i <= Rounds; ++i) {
        enum mode mode = i % Modes;
        CHECK(syscall(SYS_futex, &empty, FUTEX_WAIT_PRIVATE, 1, NULL, NULL, 0) == -1 && errno == EAGAIN);
        CHECK(syscall(SYS_futex, &empty, FUTEX_WAKE_PRIVATE, 1, NULL, NULL, 0) == 0);
        wait_one(word(p, mode), mode);
        unsigned payload = atomic_load_explicit(&p->sent, memory_order_acquire);
        CHECK(payload == i);
        p->checksum += payload;
        atomic_store_explicit(&p->received, i, memory_order_release);
        wake_one(&p->ack, Plain, NULL);
    }
    struct timespec deadline = {.tv_nsec = 1000000};
    CHECK(syscall(SYS_futex, &empty, FUTEX_WAIT_PRIVATE, 0, &deadline, NULL, 0) == -1 && errno == ETIMEDOUT);
    CHECK(syscall(SYS_futex, &empty, FUTEX_WAKE_PRIVATE, 1, NULL, NULL, 0) == 0);
    return NULL;
}

int main(void) {
    shared = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    CHECK(shared != MAP_FAILED);
    pthread_t senders[Pairs], receivers[Pairs];
    CHECK(pthread_barrier_init(&start, NULL, 2 * Pairs + 1) == 0);
    for (int i = 0; i < Pairs; ++i) {
        CHECK(pthread_create(&receivers[i], NULL, receive, &pairs[i]) == 0);
        CHECK(pthread_create(&senders[i], NULL, send, &pairs[i]) == 0);
    }
    pthread_barrier_wait(&start);
    unsigned total = 0;
    for (int i = 0; i < Pairs; ++i) {
        CHECK(pthread_join(receivers[i], NULL) == 0);
        CHECK(pthread_join(senders[i], NULL) == 0);
        CHECK(pairs[i].checksum == Rounds * (Rounds + 1) / 2);
        total += pairs[i].checksum;
    }
    CHECK(munmap(shared, 4096) == 0);
    printf("rust-futex-ok cpus=%ld handoffs=%d checksum=%u\n", sysconf(_SC_NPROCESSORS_ONLN), 2 * Pairs * Rounds,
           total);
    return 0;
}
