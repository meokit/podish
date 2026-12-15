// Stress shared task scheduling with churn, pinned work, parked peers,
// task-directed signals, restart and thread exit. Runs without timing claims:
// every handoff waits for a registered futex waiter and parked tasks are
// observed as sleeping in /proc before progress or signals are applied.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <linux/futex.h>
#include <pthread.h>
#include <sched.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/syscall.h>
#include <time.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "worker progress check failed at line %d: %s (errno=%d)\n", __LINE__, #expr, errno);       \
            _Exit(1);                                                                                                  \
        }                                                                                                              \
    } while (0)

enum {
    Threads = 12,
    Waves = 3,
    Rounds = 8,
    DeterministicSteps = 256,
    MaxCpus = 4,
    WaitTimeoutMs = 20000,
    DeterministicPayload = 0x5a5a,
    StressPayload = 0x1234,
    FutexSignalPayload = 0x4321,
    PipeByte = 0x5a,
};

static pid_t leader;
static unsigned cpus;
static pthread_barrier_t wave_barrier;
static _Atomic uint64_t deterministic_progress;
static _Atomic int pipe_handler_seen;
static _Atomic int exit_armed;
static _Atomic int exit_stop;
static __thread volatile sig_atomic_t tls_signal;

static uint64_t monotonic_ms(void) {
    struct timespec now;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &now) == 0);
    return (uint64_t)now.tv_sec * 1000u + (uint64_t)now.tv_nsec / 1000000u;
}

static void on_signal(int sig) {
    tls_signal = sig;
    if (sig == SIGUSR2)
        atomic_store_explicit(&pipe_handler_seen, 1, memory_order_release);
    if (sig == SIGUSR1 && atomic_load_explicit(&exit_armed, memory_order_relaxed))
        atomic_store_explicit(&exit_stop, 1, memory_order_relaxed);
}

static void install_handler(int sig, int flags) {
    struct sigaction action = {.sa_handler = on_signal, .sa_flags = flags};
    CHECK(sigemptyset(&action.sa_mask) == 0);
    CHECK(sigaction(sig, &action, NULL) == 0);
}

static long futex_wait_timeout(_Atomic uint32_t* word, uint32_t expected, unsigned ms) {
    struct timespec timeout = {.tv_sec = ms / 1000, .tv_nsec = (long)(ms % 1000) * 1000000L};
    return syscall(SYS_futex, (uint32_t*)word, FUTEX_WAIT_PRIVATE, expected, &timeout, NULL, 0);
}

static unsigned wake_registered(_Atomic uint32_t* word, uint64_t deadline) {
    for (;;) {
        long woken = syscall(SYS_futex, (uint32_t*)word, FUTEX_WAKE_PRIVATE, 1, NULL, NULL, 0);
        if (woken == 1)
            return 1;
        CHECK(woken == 0);
        CHECK(monotonic_ms() < deadline);
        CHECK(sched_yield() == 0);
    }
}

static void spin_until(_Atomic int* flag, int expected, unsigned timeout_ms) {
    uint64_t deadline = monotonic_ms() + timeout_ms;
    while (atomic_load_explicit(flag, memory_order_acquire) != expected) {
        CHECK(monotonic_ms() < deadline);
        CHECK(sched_yield() == 0);
    }
}

static char task_state(pid_t pid, int tid) {
    char path[64];
    snprintf(path, sizeof(path), "/proc/%d/task/%d/stat", (int)pid, tid);
    int fd = open(path, O_RDONLY);
    if (fd < 0) {
        CHECK(errno == ENOENT);
        return 0;
    }
    char stat[256];
    ssize_t count = read(fd, stat, sizeof(stat) - 1);
    CHECK(count > 0);
    CHECK(close(fd) == 0);
    stat[count] = 0;
    char* end = strrchr(stat, ')');
    CHECK(end && end[1] == ' ' && end[2]);
    return end[2];
}

static void wait_task_state(pid_t pid, int tid, char expected, unsigned timeout_ms) {
    uint64_t deadline = monotonic_ms() + timeout_ms;
    for (;;) {
        char state = task_state(pid, tid);
        if (state == expected)
            return;
        CHECK(state != 0);
        CHECK(monotonic_ms() < deadline);
        CHECK(sched_yield() == 0);
    }
}

static void wait_task_gone(pid_t pid, int tid, unsigned timeout_ms) {
    char path[64];
    snprintf(path, sizeof(path), "/proc/%d/task/%d/stat", (int)pid, tid);
    uint64_t deadline = monotonic_ms() + timeout_ms;
    for (;;) {
        int fd = open(path, O_RDONLY);
        if (fd < 0) {
            CHECK(errno == ENOENT);
            return;
        }
        CHECK(close(fd) == 0);
        CHECK(monotonic_ms() < deadline);
        CHECK(sched_yield() == 0);
    }
}

static void barrier_wait(void) {
    int result = pthread_barrier_wait(&wave_barrier);
    CHECK(result == 0 || result == PTHREAD_BARRIER_SERIAL_THREAD);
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
    CHECK(syscall(SYS_gettid) > 0 && getpid() == leader);
}

struct parked {
    pthread_t thread;
    int tid;
    unsigned affinity;
    _Atomic uint32_t word;
    uint32_t payload;
    _Atomic int ready;
    _Atomic int woke;
    uint64_t checksum;
};

static void* parked_main(void* argument) {
    struct parked* p = argument;
    p->tid = (int)syscall(SYS_gettid);
    CHECK(p->tid > 0 && p->tid != leader);
    pin_cpu(p->affinity);
    atomic_store_explicit(&p->ready, 1, memory_order_release);
    for (;;) {
        uint32_t value = atomic_load_explicit(&p->word, memory_order_acquire);
        if (value != 0) {
            CHECK(value == p->payload);
            p->checksum = value;
            atomic_store_explicit(&p->woke, 1, memory_order_release);
            return p;
        }
        long result = futex_wait_timeout(&p->word, 0, WaitTimeoutMs);
        if (result == 0)
            continue;
        CHECK(result == -1 && errno == EAGAIN);
    }
}

static void start_parked(struct parked* p, unsigned affinity, uint32_t payload) {
    memset(p, 0, sizeof(*p));
    atomic_init(&p->word, 0);
    atomic_init(&p->ready, 0);
    atomic_init(&p->woke, 0);
    p->affinity = affinity;
    p->payload = payload;
    CHECK(pthread_create(&p->thread, NULL, parked_main, p) == 0);
    spin_until(&p->ready, 1, WaitTimeoutMs);
    CHECK(p->tid > 0 && p->tid != leader);
    wait_task_state(leader, p->tid, 'S', WaitTimeoutMs);
}

static void wake_and_join(struct parked* p) {
    CHECK(task_state(leader, p->tid) == 'S');
    CHECK(atomic_load_explicit(&p->woke, memory_order_acquire) == 0);
    atomic_store_explicit(&p->word, p->payload, memory_order_release);
    wake_registered(&p->word, monotonic_ms() + WaitTimeoutMs);
    void* result = NULL;
    CHECK(pthread_join(p->thread, &result) == 0 && result == p);
    CHECK(atomic_load_explicit(&p->woke, memory_order_acquire) == 1);
    CHECK(p->checksum == p->payload);
}

struct deterministic_worker {
    pthread_t thread;
    unsigned index;
    int tid;
    uint64_t checksum;
};

static void* deterministic_task(void* argument) {
    struct deterministic_worker* w = argument;
    w->tid = (int)syscall(SYS_gettid);
    CHECK(w->tid > 0 && w->tid != leader);
    pin_cpu(w->index);
    uint64_t sum = 0;
    for (unsigned step = 1; step <= DeterministicSteps; ++step) {
        sum += (uint64_t)step * (w->index + 1);
        atomic_fetch_add_explicit(&deterministic_progress, 1, memory_order_relaxed);
        if ((step & 63u) == 0)
            CHECK(sched_yield() == 0);
    }
    pin_cpu(w->index);
    CHECK(syscall(SYS_gettid) == w->tid);
    w->checksum = sum;
    return w;
}

static uint64_t run_deterministic(void) {
    struct parked reader;
    start_parked(&reader, 0, DeterministicPayload);
    struct deterministic_worker workers[MaxCpus];
    atomic_store_explicit(&deterministic_progress, 0, memory_order_relaxed);
    for (unsigned i = 0; i < cpus; ++i) {
        memset(&workers[i], 0, sizeof(workers[i]));
        workers[i].index = i;
        CHECK(pthread_create(&workers[i].thread, NULL, deterministic_task, &workers[i]) == 0);
    }
    uint64_t expected = 0;
    for (unsigned i = 0; i < cpus; ++i) {
        void* result = NULL;
        CHECK(pthread_join(workers[i].thread, &result) == 0 && result == &workers[i]);
        CHECK(workers[i].tid > 0 && workers[i].tid != leader && workers[i].tid != reader.tid);
        uint64_t sum = (uint64_t)DeterministicSteps * (DeterministicSteps + 1) / 2 * (i + 1);
        CHECK(workers[i].checksum == sum);
        expected += sum;
        for (unsigned j = 0; j < i; ++j)
            CHECK(workers[i].tid != workers[j].tid);
    }
    uint64_t progress = atomic_load_explicit(&deterministic_progress, memory_order_relaxed);
    CHECK(progress == (uint64_t)cpus * DeterministicSteps);
    CHECK(task_state(leader, reader.tid) == 'S');
    CHECK(atomic_load_explicit(&reader.woke, memory_order_acquire) == 0);
    wake_and_join(&reader);
    printf("deterministic-ok cpus=%u pinned=%u progress=%llu checksum=%llu payload=%u\n", cpus, cpus,
           (unsigned long long)progress, (unsigned long long)expected, (unsigned)reader.checksum);
    return expected;
}

struct stress_worker {
    pthread_t thread;
    unsigned index;
    int tid;
    _Atomic uint32_t gate;
    _Atomic uint32_t issued;
    unsigned completed;
    uint64_t checksum;
};

static void* stress_task(void* argument) {
    struct stress_worker* w = argument;
    w->tid = (int)syscall(SYS_gettid);
    CHECK(w->tid > 0 && w->tid != leader);
    for (unsigned round = 1; round <= Rounds; ++round) {
        long waited = futex_wait_timeout(&w->gate, 0, WaitTimeoutMs);
        CHECK(waited == 0);
        CHECK(atomic_load_explicit(&w->issued, memory_order_acquire) == round);
        unsigned cpu = (w->index + round) % cpus;
        pin_cpu(cpu);
        CHECK(syscall(SYS_gettid) == w->tid && getpid() == leader);
        w->checksum += (uint64_t)round * 1000u + w->index;
        w->completed = round;
        barrier_wait();
    }
    pin_cpu((w->index + Rounds) % cpus);
    CHECK(syscall(SYS_gettid) == w->tid);
    return w;
}

static uint64_t run_stress(void) {
    CHECK(pthread_barrier_init(&wave_barrier, NULL, Threads + 1) == 0);
    uint64_t total = 0;
    unsigned handoffs = 0, tids = 0;
    for (unsigned wave = 0; wave < Waves; ++wave) {
        struct parked reader;
        start_parked(&reader, 0, StressPayload);
        struct stress_worker workers[Threads];
        for (unsigned i = 0; i < Threads; ++i) {
            memset(&workers[i], 0, sizeof(workers[i]));
            atomic_init(&workers[i].gate, 0);
            atomic_init(&workers[i].issued, 0);
            workers[i].index = i;
            CHECK(pthread_create(&workers[i].thread, NULL, stress_task, &workers[i]) == 0);
        }
        for (unsigned round = 1; round <= Rounds; ++round) {
            unsigned round_handoffs = 0;
            for (unsigned i = 0; i < Threads; ++i) {
                struct stress_worker* w = &workers[(i + round) % Threads];
                atomic_store_explicit(&w->issued, round, memory_order_release);
                round_handoffs += wake_registered(&w->gate, monotonic_ms() + WaitTimeoutMs);
            }
            CHECK(round_handoffs == Threads);
            handoffs += round_handoffs;
            barrier_wait();
            for (unsigned i = 0; i < Threads; ++i) {
                CHECK(workers[i].completed == round);
                uint64_t partial = (uint64_t)round * (round + 1) / 2 * 1000u + (uint64_t)round * i;
                CHECK(workers[i].checksum == partial);
            }
        }
        for (unsigned i = 0; i < Threads; ++i) {
            void* result = NULL;
            CHECK(pthread_join(workers[i].thread, &result) == 0 && result == &workers[i]);
            CHECK(workers[i].tid > 0 && workers[i].tid != leader && workers[i].tid != reader.tid);
            for (unsigned j = 0; j < i; ++j)
                CHECK(workers[i].tid != workers[j].tid);
            uint64_t expected = (uint64_t)Rounds * (Rounds + 1) / 2 * 1000u + (uint64_t)Rounds * i;
            CHECK(workers[i].checksum == expected);
            total += workers[i].checksum;
        }
        CHECK(task_state(leader, reader.tid) == 'S');
        CHECK(atomic_load_explicit(&reader.woke, memory_order_acquire) == 0);
        wake_and_join(&reader);
        CHECK(reader.checksum == StressPayload);
        tids += Threads;
    }
    CHECK(pthread_barrier_destroy(&wave_barrier) == 0);
    uint64_t expected = (uint64_t)Waves * ((uint64_t)Threads * 1000u * Rounds * (Rounds + 1) / 2 +
                                           (uint64_t)Rounds * Threads * (Threads - 1) / 2);
    CHECK(total == expected);
    CHECK(handoffs == (unsigned)(Waves * Threads * Rounds));
    CHECK(tids == (unsigned)(Waves * Threads));
    printf("stress-ok cpus=%u waves=%u threads=%u rounds=%u handoffs=%u tids=%u checksum=%llu reader_payload=%u\n",
           cpus, Waves, Threads, Rounds, handoffs, tids, (unsigned long long)total, StressPayload);
    return total;
}

struct futex_signal {
    pthread_t thread;
    int tid;
    _Atomic uint32_t word;
    _Atomic uint32_t payload;
    _Atomic int ready;
    _Atomic int interrupted;
    uint64_t checksum;
};

static void* futex_signal_task(void* argument) {
    struct futex_signal* s = argument;
    s->tid = (int)syscall(SYS_gettid);
    CHECK(s->tid > 0 && s->tid != leader);
    pin_cpu(0);
    CHECK(tls_signal == 0);
    atomic_store_explicit(&s->ready, 1, memory_order_release);
    long result = futex_wait_timeout(&s->word, 0, WaitTimeoutMs);
    CHECK(result == -1 && errno == EINTR);
    CHECK(tls_signal == SIGUSR1);
    uint32_t initial = atomic_load_explicit(&s->payload, memory_order_acquire);
    CHECK(initial == 0);
    atomic_store_explicit(&s->interrupted, 1, memory_order_release);
    for (;;) {
        result = futex_wait_timeout(&s->word, 0, WaitTimeoutMs);
        if (result == 0)
            break;
        CHECK(result == -1 && errno == EINTR);
    }
    CHECK(tls_signal == SIGUSR1);
    CHECK(syscall(SYS_gettid) == s->tid);
    pin_cpu(0);
    uint32_t payload = atomic_load_explicit(&s->payload, memory_order_acquire);
    CHECK(payload == FutexSignalPayload);
    s->checksum = payload;
    return s;
}

struct pipe_signal {
    pthread_t thread;
    int tid;
    int fd;
    _Atomic int ready;
    int result;
    int error;
    unsigned char byte;
};

static void* pipe_signal_task(void* argument) {
    struct pipe_signal* s = argument;
    s->tid = (int)syscall(SYS_gettid);
    CHECK(s->tid > 0 && s->tid != leader);
    CHECK(tls_signal == 0);
    atomic_store_explicit(&s->ready, 1, memory_order_release);
    unsigned char byte = 0;
    errno = 0;
    ssize_t count = read(s->fd, &byte, 1);
    s->error = count < 0 ? errno : 0;
    s->result = (int)count;
    s->byte = byte;
    CHECK(tls_signal == SIGUSR2);
    CHECK(syscall(SYS_gettid) == s->tid);
    return s;
}

struct exit_task {
    pthread_t thread;
    int tid;
    _Atomic uint32_t word;
    _Atomic int ready;
    int result;
};

static void* exiting_task(void* argument) {
    struct exit_task* t = argument;
    t->tid = (int)syscall(SYS_gettid);
    CHECK(t->tid > 0 && t->tid != leader);
    pin_cpu(0);
    CHECK(tls_signal == 0);
    atomic_store_explicit(&t->ready, 1, memory_order_release);
    long result = futex_wait_timeout(&t->word, 0, WaitTimeoutMs);
    CHECK(result == -1 && errno == EINTR);
    CHECK(tls_signal == SIGUSR1);
    CHECK(atomic_load_explicit(&exit_stop, memory_order_acquire) == 1);
    CHECK(syscall(SYS_gettid) == t->tid);
    pin_cpu(0);
    t->result = 77;
    return t;
}

struct replacement_task {
    pthread_t thread;
    int tid;
    uint64_t checksum;
};

static void* replacement_main(void* argument) {
    struct replacement_task* t = argument;
    t->tid = (int)syscall(SYS_gettid);
    CHECK(t->tid > 0 && t->tid != leader);
    pin_cpu(cpus - 1);
    t->checksum = 0xbeef;
    return t;
}

static uint64_t run_signals_and_exit(void) {
    struct futex_signal futex;
    memset(&futex, 0, sizeof(futex));
    atomic_init(&futex.word, 0);
    atomic_init(&futex.payload, 0);
    atomic_init(&futex.ready, 0);
    atomic_init(&futex.interrupted, 0);
    CHECK(pthread_create(&futex.thread, NULL, futex_signal_task, &futex) == 0);
    spin_until(&futex.ready, 1, WaitTimeoutMs);
    wait_task_state(leader, futex.tid, 'S', WaitTimeoutMs);
    CHECK(pthread_kill(futex.thread, SIGUSR1) == 0);
    spin_until(&futex.interrupted, 1, WaitTimeoutMs);
    CHECK(tls_signal == 0);
    wait_task_state(leader, futex.tid, 'S', WaitTimeoutMs);
    atomic_store_explicit(&futex.payload, FutexSignalPayload, memory_order_release);
    wake_registered(&futex.word, monotonic_ms() + WaitTimeoutMs);
    void* joined = NULL;
    CHECK(pthread_join(futex.thread, &joined) == 0 && joined == &futex);
    CHECK(futex.checksum == FutexSignalPayload);
    CHECK(atomic_load_explicit(&futex.interrupted, memory_order_acquire) == 1);
    CHECK(tls_signal == 0);

    int pipe_fds[2];
    CHECK(pipe(pipe_fds) == 0);
    struct pipe_signal pipe_test;
    memset(&pipe_test, 0, sizeof(pipe_test));
    pipe_test.fd = pipe_fds[0];
    atomic_init(&pipe_test.ready, 0);
    atomic_store_explicit(&pipe_handler_seen, 0, memory_order_relaxed);
    CHECK(pthread_create(&pipe_test.thread, NULL, pipe_signal_task, &pipe_test) == 0);
    spin_until(&pipe_test.ready, 1, WaitTimeoutMs);
    wait_task_state(leader, pipe_test.tid, 'S', WaitTimeoutMs);
    CHECK(pthread_kill(pipe_test.thread, SIGUSR2) == 0);
    uint64_t deadline = monotonic_ms() + WaitTimeoutMs;
    while (atomic_load_explicit(&pipe_handler_seen, memory_order_acquire) == 0) {
        CHECK(monotonic_ms() < deadline);
        CHECK(sched_yield() == 0);
    }
    unsigned char byte = PipeByte;
    CHECK(write(pipe_fds[1], &byte, 1) == 1);
    CHECK(close(pipe_fds[1]) == 0);
    joined = NULL;
    CHECK(pthread_join(pipe_test.thread, &joined) == 0 && joined == &pipe_test);
    CHECK(pipe_test.result == 1);
    CHECK(pipe_test.byte == PipeByte);
    CHECK(pipe_test.error == 0);
    CHECK(close(pipe_fds[0]) == 0);
    CHECK(tls_signal == 0);
    printf("signal-ok futex_payload=%u interrupted=1 restarted=1 pipe_byte=%u pipe_reads=%d main_signals=%d\n",
           FutexSignalPayload, (unsigned)pipe_test.byte, pipe_test.result, (int)tls_signal);

    struct exit_task exit_test;
    memset(&exit_test, 0, sizeof(exit_test));
    atomic_init(&exit_test.word, 0);
    atomic_init(&exit_test.ready, 0);
    atomic_store_explicit(&exit_armed, 0, memory_order_relaxed);
    atomic_store_explicit(&exit_stop, 0, memory_order_relaxed);
    CHECK(pthread_create(&exit_test.thread, NULL, exiting_task, &exit_test) == 0);
    spin_until(&exit_test.ready, 1, WaitTimeoutMs);
    wait_task_state(leader, exit_test.tid, 'S', WaitTimeoutMs);
    atomic_store_explicit(&exit_armed, 1, memory_order_release);
    CHECK(pthread_kill(exit_test.thread, SIGUSR1) == 0);
    joined = NULL;
    CHECK(pthread_join(exit_test.thread, &joined) == 0 && joined == &exit_test);
    CHECK(exit_test.result == 77);
    CHECK(atomic_load_explicit(&exit_stop, memory_order_acquire) == 1);
    atomic_store_explicit(&exit_armed, 0, memory_order_release);
    wait_task_gone(leader, exit_test.tid, WaitTimeoutMs);
    long woken = syscall(SYS_futex, (uint32_t*)&exit_test.word, FUTEX_WAKE_PRIVATE, 1, NULL, NULL, 0);
    CHECK(woken == 0);
    CHECK(tls_signal == 0);

    struct replacement_task replacement;
    memset(&replacement, 0, sizeof(replacement));
    CHECK(pthread_create(&replacement.thread, NULL, replacement_main, &replacement) == 0);
    joined = NULL;
    CHECK(pthread_join(replacement.thread, &joined) == 0 && joined == &replacement);
    CHECK(replacement.tid > 0 && replacement.tid != leader);
    CHECK(replacement.checksum == 0xbeef);
    wait_task_gone(leader, replacement.tid, WaitTimeoutMs);
    CHECK(tls_signal == 0);
    printf("exit-ok signal_exit=1 retired=1 replacement=1 main_signals=%d\n", (int)tls_signal);
    return FutexSignalPayload + PipeByte;
}

int main(void) {
    leader = getpid();
    CHECK(leader == (pid_t)syscall(SYS_gettid));
    long detected = sysconf(_SC_NPROCESSORS_ONLN);
    CHECK(detected >= 1 && detected <= MaxCpus);
    cpus = (unsigned)detected;
    install_handler(SIGUSR1, 0);
    install_handler(SIGUSR2, SA_RESTART);
    uint64_t deterministic = run_deterministic();
    uint64_t stress = run_stress();
    uint64_t signal = run_signals_and_exit();
    uint64_t total = deterministic + stress + signal;
    printf("worker-progress-ok cpus=%u deterministic=%llu stress=%llu signal=%llu checksum=%llu main_signals=%d\n",
           cpus, (unsigned long long)deterministic, (unsigned long long)stress, (unsigned long long)signal,
           (unsigned long long)total, (int)tls_signal);
    return 0;
}
