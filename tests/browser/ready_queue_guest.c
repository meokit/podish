// More runnable tasks than lanes, with a new set of threads in each wave.
#define _GNU_SOURCE
#include <errno.h>
#include <linux/futex.h>
#include <pthread.h>
#include <sched.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "ready queue check failed at line %d: %s (errno=%d)\n", __LINE__, #expr, errno);           \
            _Exit(1);                                                                                                  \
        }                                                                                                              \
    } while (0)

enum { Threads = 12, Waves = 3, Rounds = 12 };
struct worker {
    unsigned index;
    int tid, gate;
    atomic_uint issued;
    unsigned completed;
};
static struct worker workers[Threads];
static pthread_barrier_t barrier;
static unsigned cpus;
static pid_t leader;

static void verify_limits(struct rlimit expected) {
    struct rlimit current;
    CHECK(getrlimit(RLIMIT_NOFILE, &current) == 0);
    CHECK(current.rlim_cur == expected.rlim_cur && current.rlim_max == expected.rlim_max);
}

static void process_state(void) {
    struct rlimit original;
    CHECK(getrlimit(RLIMIT_NOFILE, &original) == 0 && original.rlim_cur > 2);
    struct rlimit lowered = original;
    --lowered.rlim_cur;
    CHECK(setrlimit(RLIMIT_NOFILE, &lowered) == 0);
    verify_limits(lowered);
    mode_t previous = umask(0027);
    uid_t uid = getuid(), euid = geteuid();
    gid_t gid = getgid(), egid = getegid();
    int count = getgroups(0, NULL);
    CHECK(count >= 0);
    gid_t* groups = calloc(count + 1, sizeof(gid_t));
    CHECK(groups && getgroups(count + 1, groups) == count);

    pid_t child = fork();
    CHECK(child >= 0);
    if (!child) {
        CHECK(getppid() == leader && getpid() != leader && syscall(SYS_gettid) == getpid());
        CHECK(getuid() == uid && geteuid() == euid && getgid() == gid && getegid() == egid);
        gid_t* inherited = calloc(count + 1, sizeof(gid_t));
        CHECK(inherited && getgroups(count + 1, inherited) == count);
        for (int i = 0; i < count; ++i)
            CHECK(inherited[i] == groups[i]);
        CHECK(umask(0063) == 0027);
        verify_limits(lowered);
        --lowered.rlim_cur;
        CHECK(setrlimit(RLIMIT_NOFILE, &lowered) == 0);
        verify_limits(lowered);
        _exit(42);
    }
    int status;
    CHECK(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 42);
    CHECK(umask(previous) == 0027);
    verify_limits(lowered);
    CHECK(setrlimit(RLIMIT_NOFILE, &original) == 0);
    verify_limits(original);
    free(groups);
    puts("process-state-ok");
}

static void check_cpu(unsigned expected) {
    unsigned long mask = 0;
    unsigned cpu = ~0u;
    CHECK(syscall(SYS_sched_getaffinity, 0, sizeof(mask), &mask) == sizeof(mask));
    CHECK(mask == 1ul << expected);
    CHECK(syscall(SYS_getcpu, &cpu, NULL, NULL) == 0 && cpu == expected);
}

static void* run(void* arg) {
    struct worker* w = arg;
    w->tid = syscall(SYS_gettid);
    CHECK(w->tid > 0 && w->tid != leader && getpid() == leader);
    for (unsigned round = 1; round <= Rounds; ++round) {
        unsigned cpu = (w->index + round) % cpus;
        unsigned long mask = 1ul << cpu;
        CHECK(syscall(SYS_sched_setaffinity, 0, sizeof(mask), &mask) == 0);
        CHECK(sched_yield() == 0);
        check_cpu(cpu);
        // The gate stays zero. Every completed round requires a real park
        // and wake, including when the parent runs before the waiter.
        CHECK(syscall(SYS_futex, &w->gate, FUTEX_WAIT_PRIVATE, 0, NULL, NULL, 0) == 0);
        CHECK(atomic_load(&w->issued) == round);
        CHECK(syscall(SYS_gettid) == w->tid);
        check_cpu(cpu);
        ++w->completed;
        pthread_barrier_wait(&barrier);
    }
    int priority = w->index % 4;
    CHECK(setpriority(PRIO_PROCESS, 0, priority) == 0);
    CHECK(sched_yield() == 0);
    CHECK(getpriority(PRIO_PROCESS, 0) == priority);
    return w;
}

int main(void) {
    leader = getpid();
    CHECK(syscall(SYS_gettid) == leader);
    process_state();
    cpus = sysconf(_SC_NPROCESSORS_ONLN);
    CHECK(cpus >= 1 && cpus <= 4);
    pthread_t threads[Threads];
    CHECK(pthread_barrier_init(&barrier, NULL, Threads + 1) == 0);
    unsigned total = 0;
    for (unsigned wave = 0; wave < Waves; ++wave) {
        for (unsigned i = 0; i < Threads; ++i) {
            workers[i] = (struct worker){.index = i};
            CHECK(pthread_create(&threads[i], NULL, run, &workers[i]) == 0);
        }
        for (unsigned round = 1; round <= Rounds; ++round) {
            // Rotate the first waiter to exercise different CPU assignments.
            for (unsigned i = 0; i < Threads; ++i) {
                struct worker* w = &workers[(i + round) % Threads];
                atomic_store(&w->issued, round);
                long n;
                while ((n = syscall(SYS_futex, &w->gate, FUTEX_WAKE_PRIVATE, 1, NULL, NULL, 0)) == 0)
                    CHECK(sched_yield() == 0);
                CHECK(n == 1);
            }
            pthread_barrier_wait(&barrier);
            for (unsigned i = 0; i < Threads; ++i)
                CHECK(workers[i].completed == round);
        }
        for (unsigned i = 0; i < Threads; ++i) {
            void* result;
            CHECK(pthread_join(threads[i], &result) == 0 && result == &workers[i]);
            for (unsigned j = 0; j < i; ++j)
                CHECK(workers[i].tid != workers[j].tid);
            total += workers[i].completed;
        }
    }
    CHECK(pthread_barrier_destroy(&barrier) == 0);
    printf("ready-queue-ok cpus=%u handoffs=%u\n", cpus, total);
    return 0;
}
