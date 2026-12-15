// Deterministic B29 stop-baseline guest for AArch64 Native and Browser SMP.
// No timing claims: every wait is bounded, every phase is synchronized by a
// causal handshake, and all checksums and lseek return values are exact.
//
// Participants = one pinned pthread per guest CPU, including CPU 0.  CPU 0 is
// the owner-service lane in the service phase and runs lseek on a private
// memfd; every other lane performs deterministic checksum work and publishes a
// progress marker for each service round.  A pure calculation control phase
// runs first on all participants.  Native opt-in tracing compiles an additional
// sysinfo service phase on the same pinned workers to force owner-service
// rendezvous independently of the lseek fast path.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <limits.h>
#include <linux/futex.h>
#include <pthread.h>
#include <sched.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
#include <sys/sysinfo.h>
#endif
#include <time.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "stop-baseline check failed at line %d: %s (errno=%d)\n", __LINE__, #expr, errno);         \
            _Exit(1);                                                                                                  \
        }                                                                                                              \
    } while (0)

enum {
    MaxCpus = 4,
    MinCpus = 2,
    ControlRounds = 8,
    ControlSteps = 2048,
    ServiceRounds = 64,
    ServiceSteps = 2048,
    FileBytes = 4096,
    WaitTimeoutMs = 60000,
};

#define AFFINE_MULT UINT64_C(0x5851f42d4c957f2d)
#define AFFINE_ADD UINT64_C(0x14057b7ef767814f)
#define SEED_MULT UINT64_C(0x9e3779b97f4a7c15)
#define SEED_XOR UINT64_C(0xd1b54a32d192ed03)
#define PHASE_MULT UINT64_C(0x94d049bb133111eb)
#define ROUND_MULT UINT64_C(0xbf58476d1ce4e5b9)
#define ROUND_XOR UINT64_C(0x6a09e667f3bcc909)
#define HASH_BASIS UINT64_C(0x243f6a8885a308d3)
#define SEEK_BASIS UINT64_C(0x13198a2e03707344)
#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
#define SYSINFO_BASIS UINT64_C(0x8a5cd789635d2dff)
#endif

struct barrier {
    _Atomic unsigned count;
    _Atomic unsigned generation;
    unsigned parties;
};

struct participant {
    pthread_t thread;
    unsigned cpu;
    int tid;
    uint64_t control_checksum;
    uint64_t service_checksum;
#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
    uint64_t exercise_checksum;
#endif
};

static pid_t leader;
static unsigned cpus;
static int memfd = -1;
static uint32_t last_offset;
static struct barrier ready_barrier;
static struct barrier control_done_barrier;
static _Atomic uint32_t control_progress[MaxCpus];
static _Atomic uint32_t service_progress[MaxCpus];
static _Atomic uint32_t service_go;
static _Atomic uint32_t service_done;
#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
static _Atomic uint32_t exercise_progress[MaxCpus];
static _Atomic uint32_t exercise_go;
static _Atomic uint32_t exercise_done;
static uint32_t last_exercise_calls;
static uint32_t last_exercise_mem_unit;
static uint32_t last_exercise_progress;
#endif
static struct participant participants[MaxCpus];

static uint64_t mix(uint64_t value) {
    value ^= value >> 30;
    value *= UINT64_C(0xbf58476d1ce4e5b9);
    value ^= value >> 27;
    value *= UINT64_C(0x94d049bb133111eb);
    return value ^ (value >> 31);
}

static uint64_t phase_seed(unsigned cpu, unsigned phase) {
    return mix(((uint64_t)(cpu + 1) * SEED_MULT) ^ SEED_XOR ^ ((uint64_t)(phase + 1) * PHASE_MULT));
}

static uint64_t phase_round_tag(unsigned phase, unsigned round) {
    return ((uint64_t)(phase + 1) * ROUND_XOR) ^ ((uint64_t)round * ROUND_MULT);
}

static __attribute__((noinline)) uint64_t compute_round(uint64_t state, unsigned phase, unsigned round,
                                                        uint32_t steps) {
    uint64_t value = state ^ phase_round_tag(phase, round);
    for (uint32_t i = 0; i < steps; ++i) {
        value = value * AFFINE_MULT + AFFINE_ADD;
        __asm__ volatile("" : "+r"(value));
    }
    return mix(value);
}

static uint32_t service_offset(unsigned round) {
    return (uint32_t)(((uint64_t)round * 4093u + 17u) % (uint64_t)(FileBytes - 1)) + 1u;
}

static uint64_t seek_checksum(unsigned rounds) {
    uint64_t state = SEEK_BASIS;
    for (unsigned round = 1; round <= rounds; ++round) {
        uint32_t offset = service_offset(round);
        state = mix(state ^ ((uint64_t)offset << 32) ^ (uint64_t)round);
    }
    return state;
}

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

static void wait_atomic_at_least(const _Atomic uint32_t* value, uint32_t target, unsigned timeout_ms) {
    uint64_t deadline = monotonic_ms() + timeout_ms;
    uint64_t spins = 0;
    while (atomic_load_explicit(value, memory_order_acquire) < target) {
        if ((++spins & 1023u) == 0)
            CHECK(monotonic_ms() < deadline);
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

static uint64_t run_control(unsigned cpu) {
    uint64_t state = phase_seed(cpu, 0);
    for (unsigned round = 1; round <= ControlRounds; ++round) {
        state = compute_round(state, 0, round, ControlSteps);
        atomic_store_explicit(&control_progress[cpu], round, memory_order_release);
        if (cpu == 0) {
            for (unsigned peer = 1; peer < cpus; ++peer)
                wait_atomic_at_least(&control_progress[peer], round, WaitTimeoutMs);
        }
    }
    return state;
}

static uint64_t run_service_worker(unsigned cpu) {
    uint64_t state = phase_seed(cpu, 1);
    for (unsigned round = 1; round <= ServiceRounds; ++round) {
        wait_atomic_at_least(&service_go, round, WaitTimeoutMs);
        state = compute_round(state, 1, round, ServiceSteps);
        atomic_store_explicit(&service_progress[cpu], round, memory_order_release);
    }
    wait_atomic_at_least(&service_done, 1, WaitTimeoutMs);
    return state;
}

static uint64_t run_service_owner(void) {
    uint64_t hash = SEEK_BASIS;
    uint32_t position = 0;
    for (unsigned round = 1; round <= ServiceRounds; ++round) {
        atomic_store_explicit(&service_go, round, memory_order_release);
        uint32_t offset = service_offset(round);
        long result = syscall(SYS_lseek, memfd, (off_t)offset, SEEK_SET);
        CHECK(result == (long)offset);
        position = offset;
        hash = mix(hash ^ ((uint64_t)offset << 32) ^ (uint64_t)round);
        for (unsigned peer = 1; peer < cpus; ++peer)
            wait_atomic_at_least(&service_progress[peer], round, WaitTimeoutMs);
    }
    last_offset = position;
    atomic_store_explicit(&service_done, 1, memory_order_release);
    CHECK(hash == seek_checksum(ServiceRounds));
    return hash;
}

#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
static uint64_t expected_sysinfo_checksum(unsigned rounds) {
    uint64_t state = SYSINFO_BASIS;
    for (unsigned round = 1; round <= rounds; ++round)
        state = mix(state ^ (UINT64_C(1) << 32) ^ (uint64_t)round);
    return state;
}

static uint64_t run_native_exercise_worker(unsigned cpu) {
    uint64_t state = phase_seed(cpu, 2);
    for (unsigned round = 1; round <= ServiceRounds; ++round) {
        wait_atomic_at_least(&exercise_go, round, WaitTimeoutMs);
        state = compute_round(state, 2, round, ServiceSteps);
        atomic_store_explicit(&exercise_progress[cpu], round, memory_order_release);
    }
    wait_atomic_at_least(&exercise_done, 1, WaitTimeoutMs);
    return state;
}

static uint64_t run_native_exercise_owner(void) {
    uint64_t hash = SYSINFO_BASIS;
    uint32_t calls = 0;
    uint32_t last_mem_unit = 0;
    for (unsigned round = 1; round <= ServiceRounds; ++round) {
        atomic_store_explicit(&exercise_go, round, memory_order_release);
        struct sysinfo info = {0};
        long result = syscall(SYS_sysinfo, &info);
        CHECK(result == 0);
        CHECK(info.mem_unit == 1);
        CHECK(info.totalram > 0);
        CHECK(info.freeram <= info.totalram);
        CHECK(info.procs >= 1);
        ++calls;
        last_mem_unit = (uint32_t)info.mem_unit;
        hash = mix(hash ^ ((uint64_t)last_mem_unit << 32) ^ (uint64_t)round);
        for (unsigned peer = 1; peer < cpus; ++peer)
            wait_atomic_at_least(&exercise_progress[peer], round, WaitTimeoutMs);
    }
    CHECK(calls == ServiceRounds);
    CHECK(hash == expected_sysinfo_checksum(ServiceRounds));
    last_exercise_calls = calls;
    last_exercise_mem_unit = last_mem_unit;
    last_exercise_progress = calls;
    atomic_store_explicit(&exercise_done, 1, memory_order_release);
    return hash;
}
#endif

static void* worker_main(void* argument) {
    struct participant* participant = argument;
    participant->tid = (int)syscall(SYS_gettid);
    CHECK(participant->tid > 0 && participant->tid != leader);
    pin_cpu(participant->cpu);
    barrier_wait(&ready_barrier, WaitTimeoutMs);
    participant->control_checksum = run_control(participant->cpu);
    barrier_wait(&control_done_barrier, WaitTimeoutMs);
    participant->service_checksum = run_service_worker(participant->cpu);
#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
    participant->exercise_checksum = run_native_exercise_worker(participant->cpu);
#endif
    return participant;
}

int main(void) {
    leader = getpid();
    CHECK(leader == (pid_t)syscall(SYS_gettid));
    long detected = sysconf(_SC_NPROCESSORS_ONLN);
    CHECK(detected == MinCpus || detected == MaxCpus);
    cpus = (unsigned)detected;
    pin_cpu(0);

    memfd = memfd_create("stop-baseline", 0);
    CHECK(memfd >= 0);
    static unsigned char data[FileBytes];
    for (unsigned i = 0; i < FileBytes; ++i)
        data[i] = (unsigned char)(i * 17u + 3u);
    CHECK(write(memfd, data, sizeof(data)) == (ssize_t)sizeof(data));
    // Initial seek has no guest peers and must be accounted as solo.
    CHECK(syscall(SYS_lseek, memfd, 0, SEEK_SET) == 0);

    barrier_init(&ready_barrier, cpus);
    barrier_init(&control_done_barrier, cpus);
    for (unsigned cpu = 0; cpu < cpus; ++cpu) {
        atomic_init(&control_progress[cpu], 0);
        atomic_init(&service_progress[cpu], 0);
#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
        atomic_init(&exercise_progress[cpu], 0);
#endif
        participants[cpu] = (struct participant){
            .thread = 0,
            .cpu = cpu,
            .tid = 0,
            .control_checksum = 0,
            .service_checksum = 0,
        };
    }
    atomic_init(&service_go, 0);
    atomic_init(&service_done, 0);
#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
    atomic_init(&exercise_go, 0);
    atomic_init(&exercise_done, 0);
#endif

    participants[0].tid = (int)syscall(SYS_gettid);
    CHECK(participants[0].tid == leader);
    for (unsigned cpu = 1; cpu < cpus; ++cpu)
        CHECK(pthread_create(&participants[cpu].thread, NULL, worker_main, &participants[cpu]) == 0);

    barrier_wait(&ready_barrier, WaitTimeoutMs);
    participants[0].control_checksum = run_control(0);
    barrier_wait(&control_done_barrier, WaitTimeoutMs);
    for (unsigned cpu = 0; cpu < cpus; ++cpu)
        CHECK(atomic_load_explicit(&control_progress[cpu], memory_order_acquire) == ControlRounds);

    uint64_t seek_hash = run_service_owner();
#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
    uint64_t exercise_hash = run_native_exercise_owner();
    participants[0].exercise_checksum = exercise_hash;
#endif
    for (unsigned cpu = 1; cpu < cpus; ++cpu) {
        void* joined = NULL;
        CHECK(pthread_join(participants[cpu].thread, &joined) == 0 && joined == &participants[cpu]);
        CHECK(participants[cpu].tid > 0 && participants[cpu].tid != leader);
        for (unsigned peer = 0; peer < cpu; ++peer)
            CHECK(participants[cpu].tid != participants[peer].tid);
        CHECK(atomic_load_explicit(&service_progress[cpu], memory_order_acquire) == ServiceRounds);
#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
        CHECK(atomic_load_explicit(&exercise_progress[cpu], memory_order_acquire) == ServiceRounds);
#endif
    }
    // Final seek runs only after all guest peers have exited, so it is solo.
    CHECK(syscall(SYS_lseek, memfd, 0, SEEK_CUR) == (long)last_offset);
    CHECK(last_offset == service_offset(ServiceRounds));
    CHECK(close(memfd) == 0);

    uint64_t control_total = HASH_BASIS;
    for (unsigned cpu = 0; cpu < cpus; ++cpu)
        control_total = mix(control_total ^ participants[cpu].control_checksum ^ (uint64_t)(cpu + 1));
    uint64_t service_total = HASH_BASIS;
    for (unsigned cpu = 0; cpu < cpus; ++cpu) {
        uint64_t value = cpu == 0 ? seek_hash : participants[cpu].service_checksum;
        service_total = mix(service_total ^ value ^ (uint64_t)(cpu + 1));
    }

    printf("stop-baseline-hello cpus=%u control_rounds=%u control_steps=%u service_rounds=%u service_steps=%u "
           "file_bytes=%u\n",
           cpus, ControlRounds, ControlSteps, ServiceRounds, ServiceSteps, FileBytes);
    for (unsigned cpu = 0; cpu < cpus; ++cpu)
        printf("stop-baseline-participant cpu=%u tid=%d\n", cpu, participants[cpu].tid);
    for (unsigned cpu = 0; cpu < cpus; ++cpu)
        printf("stop-baseline-control cpu=%u rounds=%u progress=%u checksum=%016" PRIx64 "\n", cpu, ControlRounds,
               atomic_load_explicit(&control_progress[cpu], memory_order_acquire), participants[cpu].control_checksum);
    for (unsigned cpu = 1; cpu < cpus; ++cpu)
        printf("stop-baseline-service-worker cpu=%u rounds=%u progress=%u checksum=%016" PRIx64 "\n", cpu,
               ServiceRounds, atomic_load_explicit(&service_progress[cpu], memory_order_acquire),
               participants[cpu].service_checksum);
    printf("stop-baseline-service-owner cpu=0 service_calls=%u final_offset=%u seek_checksum=%016" PRIx64 "\n",
           ServiceRounds, last_offset, seek_hash);
    printf("stop-baseline-ok cpus=%u participants=%u control_rounds=%u service_rounds=%u lseek_calls=%u "
           "lseek_final=%u lseek_checksum=%016" PRIx64 " control_checksum=%016" PRIx64 " service_checksum=%016" PRIx64
           "\n",
           cpus, cpus, ControlRounds, ServiceRounds, ServiceRounds + 2, last_offset, seek_hash, control_total,
           service_total);
#ifdef STOP_BASELINE_NATIVE_SYSINFO_EXERCISE
    printf("stop-baseline-native-exercise-owner cpu=0 calls=%u rounds=%u progress=%u mem_unit=%u "
           "sysinfo_checksum=%016" PRIx64 "\n",
           last_exercise_calls, ServiceRounds, last_exercise_progress, last_exercise_mem_unit,
           participants[0].exercise_checksum);
    for (unsigned cpu = 1; cpu < cpus; ++cpu)
        printf("stop-baseline-native-exercise-worker cpu=%u rounds=%u progress=%u checksum=%016" PRIx64 "\n", cpu,
               ServiceRounds, atomic_load_explicit(&exercise_progress[cpu], memory_order_acquire),
               participants[cpu].exercise_checksum);
#endif
    return 0;
}
