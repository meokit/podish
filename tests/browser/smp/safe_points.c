// B26/B27 safe-point acceptance guest: masked targeted/process signals and
// parked restart, timerfd expiry ordering, exit_group with a sleeping sibling,
// same-address MM reuse with mprotect/unmap/remap and code reuse, and fork+COW
// while a peer remains active. All cross-thread handshakes are pinned and
// causal; no direct dereference occurs while a page is unmapped or PROT_NONE.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <linux/futex.h>
#include <poll.h>
#include <pthread.h>
#include <sched.h>
#include <signal.h>
#include <stdarg.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/epoll.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <sys/timerfd.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "safe-points check failed at line %d: %s (errno=%d)\n", __LINE__, #expr, errno);           \
            _Exit(1);                                                                                                  \
        }                                                                                                              \
    } while (0)

enum {
    MaxCpus = 4,
    Page = 4096,
    CaseTimeoutMs = 20000,
    WaitTimeoutMs = 10000,
    DataRounds = 24,
    DataWords = Page / (int)sizeof(uint32_t),
    CodeRounds = 12,
    ForkPages = 2,
    ForkWords = Page / (int)sizeof(uint32_t),
    UnsupportedExit = 77,
};

static pid_t leader;
static unsigned cpus;

static uint64_t monotonic_ms(void) {
    struct timespec now;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &now) == 0);
    return (uint64_t)now.tv_sec * 1000u + (uint64_t)now.tv_nsec / 1000000u;
}

static struct timespec timespec_add_ms(struct timespec value, long ms) {
    value.tv_sec += ms / 1000;
    value.tv_nsec += (ms % 1000) * 1000000L;
    if (value.tv_nsec >= 1000000000L) {
        value.tv_sec += 1;
        value.tv_nsec -= 1000000000L;
    }
    return value;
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

static unsigned worker_cpu(unsigned index) {
    if (cpus <= 1)
        return 0;
    return 1 + (index % (cpus - 1));
}

static void futex_wake_address(const void* address) {
    syscall(SYS_futex, (uint32_t*)address, FUTEX_WAKE_PRIVATE, 0x7fffffff, NULL, NULL, 0);
}

static void set_int(_Atomic int* flag, int value) {
    atomic_store_explicit(flag, value, memory_order_release);
    futex_wake_address(flag);
}

static void set_uint(_Atomic uint32_t* flag, uint32_t value) {
    atomic_store_explicit(flag, value, memory_order_release);
    futex_wake_address(flag);
}

static long futex_wait_private(_Atomic uint32_t* word, uint32_t expected, uint64_t deadline) {
    uint64_t now = monotonic_ms();
    CHECK(now < deadline);
    uint64_t remaining = deadline - now;
    struct timespec timeout = {
        .tv_sec = (time_t)(remaining / 1000u),
        .tv_nsec = (long)(remaining % 1000u) * 1000000L,
    };
    long result = syscall(SYS_futex, (uint32_t*)word, FUTEX_WAIT_PRIVATE, expected, &timeout, NULL, 0);
    CHECK(result == 0 || (result == -1 && (errno == EAGAIN || errno == EINTR || errno == ETIMEDOUT)));
    return result;
}

static void wait_atomic_eq(_Atomic int* flag, int expected, unsigned timeout_ms, const char* what) {
    uint64_t deadline = monotonic_ms() + timeout_ms;
    for (;;) {
        int value = atomic_load_explicit(flag, memory_order_acquire);
        if (value == expected)
            return;
        if (monotonic_ms() >= deadline) {
            fprintf(stderr, "safe-points timeout waiting for %s\n", what);
            _Exit(1);
        }
        futex_wait_private((_Atomic uint32_t*)flag, (uint32_t)value, deadline);
    }
}

static void wait_atomic_gt(_Atomic int* flag, int previous, unsigned timeout_ms, const char* what) {
    uint64_t deadline = monotonic_ms() + timeout_ms;
    for (;;) {
        int value = atomic_load_explicit(flag, memory_order_acquire);
        if (value > previous)
            return;
        if (monotonic_ms() >= deadline) {
            fprintf(stderr, "safe-points timeout waiting for progress in %s\n", what);
            _Exit(1);
        }
        futex_wait_private((_Atomic uint32_t*)flag, (uint32_t)value, deadline);
    }
}

static void wait_uint_ge(_Atomic uint32_t* flag, uint32_t target, unsigned timeout_ms, const char* what) {
    uint64_t deadline = monotonic_ms() + timeout_ms;
    for (;;) {
        uint32_t value = atomic_load_explicit(flag, memory_order_acquire);
        if (value >= target)
            return;
        if (monotonic_ms() >= deadline) {
            fprintf(stderr, "safe-points timeout waiting for %s (%u < %u)\n", what, value, target);
            _Exit(1);
        }
        futex_wait_private(flag, value, deadline);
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

static int wait_child_bounded(pid_t child, int* status, unsigned timeout_ms) {
    uint64_t deadline = monotonic_ms() + timeout_ms;
    for (;;) {
        pid_t done = waitpid(child, status, WNOHANG);
        if (done == child)
            return 1;
        CHECK(done == 0);
        if (monotonic_ms() >= deadline)
            return 0;
        struct timespec pause = {.tv_nsec = 1000000L};
        nanosleep(&pause, NULL);
    }
}

/* ---- signals: targeted, process-directed, parked restart ---- */

struct sig_slot {
    volatile sig_atomic_t count;
};

struct signal_shared {
    _Atomic int targeted_ready;
    _Atomic int observer_ready;
    _Atomic int targeted_go;
    _Atomic int observer_go;
    _Atomic int targeted_done;
    _Atomic int observer_done;
    _Atomic int targeted_unblock;
    _Atomic int targeted_unblocked;
    _Atomic int targeted_release;
    _Atomic int observer_release;
    _Atomic int proc_a_ready;
    _Atomic int proc_b_ready;
    _Atomic int proc_a_go;
    _Atomic int proc_b_go;
    _Atomic int proc_a_done;
    _Atomic int proc_b_done;
    _Atomic int proc_b_unblock;
    _Atomic int proc_b_unblocked;
    _Atomic int proc_a_release;
    _Atomic int proc_b_release;
    _Atomic int restart_ready;
    _Atomic int restart_done;
    _Atomic int restart_payload;
    int targeted_tid;
    int observer_tid;
    int proc_a_tid;
    int proc_b_tid;
    int restart_tid;
    struct sig_slot targeted_slot1;
    struct sig_slot observer_slot1;
    struct sig_slot proc_a_slot2;
    struct sig_slot proc_b_slot2;
    struct sig_slot restart_slot1;
    int targeted_pending;
    int observer_pending;
    int proc_a_pending;
    int proc_b_pending;
    int targeted_delivered;
    int proc_b_delivered;
    int restart_result;
    int restart_error;
    unsigned char restart_byte;
};

static __thread struct sig_slot* tls_sig1;
static __thread struct sig_slot* tls_sig2;
static int sig_notify_fd = -1;

static void sig1_handler(int signo) {
    (void)signo;
    if (tls_sig1)
        tls_sig1->count++;
    if (sig_notify_fd >= 0) {
        char byte = '1';
        ssize_t ignored = write(sig_notify_fd, &byte, 1);
        (void)ignored;
    }
}

static void sig2_handler(int signo) {
    (void)signo;
    if (tls_sig2)
        tls_sig2->count++;
}

struct targeted_arg {
    struct signal_shared* shared;
    struct sig_slot slot1;
    struct sig_slot slot2;
    int tid;
};

static void* targeted_main(void* argument) {
    struct targeted_arg* self = argument;
    self->tid = (int)syscall(SYS_gettid);
    pin_cpu(worker_cpu(0));
    tls_sig1 = &self->slot1;
    tls_sig2 = &self->slot2;
    set_int(&self->shared->targeted_ready, 1);
    wait_atomic_eq(&self->shared->targeted_go, 1, WaitTimeoutMs, "targeted pending");
    sigset_t pending;
    CHECK(sigpending(&pending) == 0);
    self->shared->targeted_pending = sigismember(&pending, SIGUSR1);
    set_int(&self->shared->targeted_done, 1);
    wait_atomic_eq(&self->shared->targeted_unblock, 1, WaitTimeoutMs, "targeted unblock");
    sigset_t mask;
    CHECK(pthread_sigmask(SIG_SETMASK, NULL, &mask) == 0);
    sigdelset(&mask, SIGUSR1);
    int result = sigsuspend(&mask);
    CHECK(result == -1 && errno == EINTR);
    CHECK(self->slot1.count == 1 && self->slot2.count == 0);
    self->shared->targeted_delivered = 1;
    set_int(&self->shared->targeted_unblocked, 1);
    wait_atomic_eq(&self->shared->targeted_release, 1, WaitTimeoutMs, "targeted release");
    return self;
}

static void* observer_main(void* argument) {
    struct targeted_arg* self = argument;
    self->tid = (int)syscall(SYS_gettid);
    pin_cpu(worker_cpu(1));
    tls_sig1 = &self->slot1;
    tls_sig2 = &self->slot2;
    set_int(&self->shared->observer_ready, 1);
    wait_atomic_eq(&self->shared->observer_go, 1, WaitTimeoutMs, "observer pending");
    sigset_t pending;
    CHECK(sigpending(&pending) == 0);
    self->shared->observer_pending = sigismember(&pending, SIGUSR1);
    set_int(&self->shared->observer_done, 1);
    wait_atomic_eq(&self->shared->observer_release, 1, WaitTimeoutMs, "observer release");
    return self;
}

struct proc_arg {
    struct signal_shared* shared;
    struct sig_slot slot1;
    struct sig_slot slot2;
    int tid;
    int side;
    int pending;
    int delivered;
};

static void* proc_main(void* argument) {
    struct proc_arg* self = argument;
    self->tid = (int)syscall(SYS_gettid);
    pin_cpu(worker_cpu((unsigned)self->side));
    tls_sig1 = &self->slot1;
    tls_sig2 = &self->slot2;
    set_int(self->side == 0 ? &self->shared->proc_a_ready : &self->shared->proc_b_ready, 1);
    wait_atomic_eq(self->side == 0 ? &self->shared->proc_a_go : &self->shared->proc_b_go, 1, WaitTimeoutMs,
                   "process pending");
    sigset_t pending;
    CHECK(sigpending(&pending) == 0);
    self->pending = sigismember(&pending, SIGUSR2);
    if (self->side == 0)
        self->shared->proc_a_pending = self->pending;
    else
        self->shared->proc_b_pending = self->pending;
    set_int(self->side == 0 ? &self->shared->proc_a_done : &self->shared->proc_b_done, 1);
    if (self->side == 1) {
        wait_atomic_eq(&self->shared->proc_b_unblock, 1, WaitTimeoutMs, "process unblock");
        sigset_t mask;
        CHECK(pthread_sigmask(SIG_SETMASK, NULL, &mask) == 0);
        sigdelset(&mask, SIGUSR2);
        int result = sigsuspend(&mask);
        CHECK(result == -1 && errno == EINTR);
        CHECK(self->slot2.count == 1 && self->slot1.count == 0);
        self->delivered = 1;
        self->shared->proc_b_delivered = 1;
        set_int(&self->shared->proc_b_unblocked, 1);
        wait_atomic_eq(&self->shared->proc_b_release, 1, WaitTimeoutMs, "proc b release");
    } else {
        wait_atomic_eq(&self->shared->proc_a_release, 1, WaitTimeoutMs, "proc a release");
    }
    return self;
}

struct restart_arg {
    struct signal_shared* shared;
    struct sig_slot slot1;
    struct sig_slot slot2;
    int fd;
    int tid;
};

static void* restart_main(void* argument) {
    struct restart_arg* self = argument;
    self->tid = (int)syscall(SYS_gettid);
    pin_cpu(worker_cpu(0));
    tls_sig1 = &self->slot1;
    tls_sig2 = &self->slot2;
    sigset_t unblock;
    sigemptyset(&unblock);
    sigaddset(&unblock, SIGUSR1);
    CHECK(pthread_sigmask(SIG_UNBLOCK, &unblock, NULL) == 0);
    set_int(&self->shared->restart_ready, 1);
    unsigned char byte = 0;
    errno = 0;
    ssize_t count = read(self->fd, &byte, 1);
    self->shared->restart_result = (int)count;
    self->shared->restart_error = count < 0 ? errno : 0;
    self->shared->restart_byte = byte;
    if (self->slot1.count != 1)
        self->shared->restart_result = -2;
    set_int(&self->shared->restart_done, 1);
    return self;
}

static void case_signals(void) {
    struct signal_shared* shared =
        mmap(NULL, sizeof(*shared), PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    CHECK(shared != MAP_FAILED);
    memset(shared, 0, sizeof(*shared));
    struct sigaction action;
    memset(&action, 0, sizeof(action));
    action.sa_handler = sig1_handler;
    action.sa_flags = SA_RESTART;
    CHECK(sigemptyset(&action.sa_mask) == 0);
    CHECK(sigaction(SIGUSR1, &action, NULL) == 0);
    memset(&action, 0, sizeof(action));
    action.sa_handler = sig2_handler;
    CHECK(sigemptyset(&action.sa_mask) == 0);
    CHECK(sigaction(SIGUSR2, &action, NULL) == 0);
    sigset_t blocked;
    sigemptyset(&blocked);
    sigaddset(&blocked, SIGUSR1);
    sigaddset(&blocked, SIGUSR2);
    CHECK(pthread_sigmask(SIG_BLOCK, &blocked, NULL) == 0);
    struct sig_slot main_slot1 = {0}, main_slot2 = {0};
    tls_sig1 = &main_slot1;
    tls_sig2 = &main_slot2;

    struct targeted_arg target = {.shared = shared};
    struct targeted_arg observer = {.shared = shared};
    pthread_t target_thread, observer_thread;
    CHECK(pthread_create(&target_thread, NULL, targeted_main, &target) == 0);
    CHECK(pthread_create(&observer_thread, NULL, observer_main, &observer) == 0);
    wait_atomic_eq(&shared->targeted_ready, 1, WaitTimeoutMs, "targeted ready");
    wait_atomic_eq(&shared->observer_ready, 1, WaitTimeoutMs, "observer ready");
    CHECK(pthread_kill(target_thread, SIGUSR1) == 0);
    set_int(&shared->targeted_go, 1);
    set_int(&shared->observer_go, 1);
    wait_atomic_eq(&shared->targeted_done, 1, WaitTimeoutMs, "targeted pending result");
    wait_atomic_eq(&shared->observer_done, 1, WaitTimeoutMs, "observer pending result");
    CHECK(shared->targeted_pending == 1 && shared->observer_pending == 0);
    CHECK(target.slot1.count == 0 && observer.slot1.count == 0 && main_slot1.count == 0);
    set_int(&shared->targeted_unblock, 1);
    wait_atomic_eq(&shared->targeted_unblocked, 1, WaitTimeoutMs, "targeted delivery");
    CHECK(shared->targeted_delivered == 1 && main_slot1.count == 0 && observer.slot1.count == 0);
    set_int(&shared->targeted_release, 1);
    set_int(&shared->observer_release, 1);
    CHECK(pthread_join(target_thread, NULL) == 0 && pthread_join(observer_thread, NULL) == 0);

    struct proc_arg proc_a = {.shared = shared, .side = 0};
    struct proc_arg proc_b = {.shared = shared, .side = 1};
    pthread_t proc_a_thread, proc_b_thread;
    CHECK(pthread_create(&proc_a_thread, NULL, proc_main, &proc_a) == 0);
    CHECK(pthread_create(&proc_b_thread, NULL, proc_main, &proc_b) == 0);
    wait_atomic_eq(&shared->proc_a_ready, 1, WaitTimeoutMs, "proc a ready");
    wait_atomic_eq(&shared->proc_b_ready, 1, WaitTimeoutMs, "proc b ready");
    CHECK(kill(getpid(), SIGUSR2) == 0);
    sigset_t pending;
    CHECK(sigpending(&pending) == 0);
    CHECK(sigismember(&pending, SIGUSR2) == 1);
    set_int(&shared->proc_a_go, 1);
    set_int(&shared->proc_b_go, 1);
    wait_atomic_eq(&shared->proc_a_done, 1, WaitTimeoutMs, "proc a pending");
    wait_atomic_eq(&shared->proc_b_done, 1, WaitTimeoutMs, "proc b pending");
    CHECK(shared->proc_a_pending == 1 && shared->proc_b_pending == 1);
    CHECK(proc_a.slot2.count == 0 && proc_b.slot2.count == 0 && main_slot2.count == 0);
    set_int(&shared->proc_b_unblock, 1);
    wait_atomic_eq(&shared->proc_b_unblocked, 1, WaitTimeoutMs, "proc b delivery");
    CHECK(shared->proc_b_delivered == 1 && proc_b.slot2.count == 1);
    CHECK(proc_a.slot2.count == 0 && main_slot2.count == 0);
    set_int(&shared->proc_a_release, 1);
    set_int(&shared->proc_b_release, 1);
    CHECK(pthread_join(proc_a_thread, NULL) == 0 && pthread_join(proc_b_thread, NULL) == 0);
    CHECK(proc_a.slot2.count == 0 && main_slot2.count == 0);

    int data_pipe[2], notify_pipe[2];
    CHECK(pipe2(data_pipe, O_CLOEXEC) == 0);
    CHECK(pipe2(notify_pipe, O_NONBLOCK | O_CLOEXEC) == 0);
    struct restart_arg restart = {.shared = shared, .fd = data_pipe[0]};
    pthread_t restart_thread;
    sig_notify_fd = notify_pipe[1];
    CHECK(pthread_create(&restart_thread, NULL, restart_main, &restart) == 0);
    wait_atomic_eq(&shared->restart_ready, 1, WaitTimeoutMs, "restart ready");
    wait_task_state(leader, restart.tid, 'S', WaitTimeoutMs);
    CHECK(pthread_kill(restart_thread, SIGUSR1) == 0);
    struct pollfd pollfd = {.fd = notify_pipe[0], .events = POLLIN};
    int ready = poll(&pollfd, 1, WaitTimeoutMs);
    CHECK(ready == 1 && (pollfd.revents & POLLIN) != 0);
    char notify_byte = 0;
    CHECK(read(notify_pipe[0], &notify_byte, 1) == 1 && notify_byte == '1');
    unsigned char payload = 0x5a;
    CHECK(write(data_pipe[1], &payload, 1) == 1);
    wait_atomic_eq(&shared->restart_done, 1, WaitTimeoutMs, "restart read");
    CHECK(pthread_join(restart_thread, NULL) == 0);
    CHECK(shared->restart_result == 1 && shared->restart_error == 0 && shared->restart_byte == payload);
    CHECK(restart.slot1.count == 1 && main_slot1.count == 0);
    sig_notify_fd = -1;
    CHECK(close(data_pipe[0]) == 0 && close(data_pipe[1]) == 0);
    CHECK(close(notify_pipe[0]) == 0 && close(notify_pipe[1]) == 0);
    printf("safe-points-signals-ok owner_tid=%d targeted_tid=%d process_tid=%d targeted_count=%d "
           "process_count=%d restart_payload=%u\n",
           (int)leader, target.tid, proc_b.tid, (int)target.slot1.count, (int)proc_b.slot2.count, (unsigned)payload);
    fflush(stdout);
    CHECK(munmap(shared, sizeof(*shared)) == 0);
}

/* ---- timerfd expiry ordering ---- */

struct timer_arg {
    int epoll;
    int timer_a;
    int timer_b;
    int tid;
    _Atomic int ready;
    _Atomic int done;
    int first;
    int second;
    uint64_t count_a;
    uint64_t count_b;
};

static void* timer_waiter(void* argument) {
    struct timer_arg* self = argument;
    self->tid = (int)syscall(SYS_gettid);
    pin_cpu(worker_cpu(0));
    set_int(&self->ready, 1);
    struct epoll_event event;
    memset(&event, 0, sizeof(event));
    int ready = epoll_wait(self->epoll, &event, 1, WaitTimeoutMs);
    CHECK(ready == 1);
    self->first = (int)event.data.u32;
    int fd = self->first == 1 ? self->timer_a : self->timer_b;
    uint64_t value = 0;
    CHECK(read(fd, &value, sizeof(value)) == (ssize_t)sizeof(value));
    if (self->first == 1)
        self->count_a = value;
    else
        self->count_b = value;
    memset(&event, 0, sizeof(event));
    ready = epoll_wait(self->epoll, &event, 1, WaitTimeoutMs);
    CHECK(ready == 1);
    self->second = (int)event.data.u32;
    fd = self->second == 1 ? self->timer_a : self->timer_b;
    value = 0;
    CHECK(read(fd, &value, sizeof(value)) == (ssize_t)sizeof(value));
    if (self->second == 1)
        self->count_a = value;
    else
        self->count_b = value;
    set_int(&self->done, 1);
    return self;
}

static void case_timerfd(void) {
    int epoll = epoll_create1(EPOLL_CLOEXEC);
    if (epoll < 0 && errno == ENOSYS) {
        puts("safe-points-timerfd-unsupported reason=epoll");
        fflush(stdout);
        _Exit(UnsupportedExit);
    }
    CHECK(epoll >= 0);
    int timer_a = timerfd_create(CLOCK_MONOTONIC, TFD_CLOEXEC);
    int timer_b = timerfd_create(CLOCK_MONOTONIC, TFD_CLOEXEC);
    if ((timer_a < 0 || timer_b < 0) && errno == ENOSYS) {
        puts("safe-points-timerfd-unsupported reason=timerfd");
        fflush(stdout);
        _Exit(UnsupportedExit);
    }
    CHECK(timer_a >= 0 && timer_b >= 0);
    struct epoll_event event = {.events = EPOLLIN, .data.u32 = 1};
    CHECK(epoll_ctl(epoll, EPOLL_CTL_ADD, timer_a, &event) == 0);
    event.data.u32 = 2;
    CHECK(epoll_ctl(epoll, EPOLL_CTL_ADD, timer_b, &event) == 0);
    struct timer_arg waiter = {.epoll = epoll, .timer_a = timer_a, .timer_b = timer_b};
    pthread_t thread;
    CHECK(pthread_create(&thread, NULL, timer_waiter, &waiter) == 0);
    wait_atomic_eq(&waiter.ready, 1, WaitTimeoutMs, "timer waiter ready");
    wait_task_state(leader, waiter.tid, 'S', WaitTimeoutMs);
    struct timespec now;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &now) == 0);
    struct itimerspec later = {.it_value = timespec_add_ms(now, 500)};
    struct itimerspec earlier = {.it_value = timespec_add_ms(now, 200)};
    // Arm the later timer first; deadlines, not arming order, must determine order.
    CHECK(timerfd_settime(timer_b, TFD_TIMER_ABSTIME, &later, NULL) == 0);
    CHECK(timerfd_settime(timer_a, TFD_TIMER_ABSTIME, &earlier, NULL) == 0);
    wait_atomic_eq(&waiter.done, 1, WaitTimeoutMs, "timer waiter done");
    CHECK(pthread_join(thread, NULL) == 0);
    CHECK(waiter.first == 1 && waiter.second == 2 && waiter.count_a == 1 && waiter.count_b == 1);
    int order = waiter.first * 10 + waiter.second;
    int payload = (waiter.first << 8) | waiter.second;
    CHECK(close(epoll) == 0 && close(timer_a) == 0 && close(timer_b) == 0);
    printf("safe-points-timerfd-ok owner_tid=%d order=%d count_a=%" PRIu64 " count_b=%" PRIu64 " payload=%d\n",
           (int)leader, order, waiter.count_a, waiter.count_b, payload);
    fflush(stdout);
}

/* ---- exit_group with sleeping sibling ---- */

struct exit_shared {
    _Atomic int sibling_ready;
    _Atomic int sibling_slept;
    _Atomic int sibling_survived;
    _Atomic uint32_t word;
    int sibling_tid;
};

static void* sleeping_sibling(void* argument) {
    struct exit_shared* shared = argument;
    int tid = (int)syscall(SYS_gettid);
    CHECK(tid > 0 && tid != leader);
    pin_cpu(worker_cpu(0));
    shared->sibling_tid = tid;
    set_int(&shared->sibling_ready, 1);
    struct timespec timeout = {.tv_sec = 15};
    long result = syscall(SYS_futex, (uint32_t*)&shared->word, FUTEX_WAIT_PRIVATE, 0, &timeout, NULL, 0);
    CHECK(result == 0 || (result == -1 && errno == ETIMEDOUT));
    atomic_store_explicit(&shared->sibling_survived, 1, memory_order_release);
    return shared;
}

static void case_group_exit(void) {
    struct exit_shared* shared = mmap(NULL, sizeof(*shared), PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    CHECK(shared != MAP_FAILED);
    memset(shared, 0, sizeof(*shared));
    pid_t child = fork();
    if (child < 0 && errno == ENOSYS) {
        puts("safe-points-group-exit-unsupported reason=fork");
        fflush(stdout);
        _Exit(UnsupportedExit);
    }
    CHECK(child >= 0);
    if (child == 0) {
        leader = getpid();
        pin_cpu(0);
        pthread_t thread;
        CHECK(pthread_create(&thread, NULL, sleeping_sibling, shared) == 0);
        wait_atomic_eq(&shared->sibling_ready, 1, WaitTimeoutMs, "sleeping sibling ready");
        wait_task_state(leader, shared->sibling_tid, 'S', WaitTimeoutMs);
        atomic_store_explicit(&shared->sibling_slept, 1, memory_order_release);
        syscall(SYS_exit_group, 42);
        _Exit(43);
    }
    int status = 0;
    CHECK(wait_child_bounded(child, &status, WaitTimeoutMs));
    CHECK(WIFEXITED(status) && WEXITSTATUS(status) == 42);
    CHECK(shared->sibling_slept == 1 && shared->sibling_survived == 0);
    CHECK(munmap(shared, sizeof(*shared)) == 0);
    printf("safe-points-exit-ok owner_tid=%d child_status=42 sleeping=1 payload=42\n", (int)leader);
    fflush(stdout);
}

/* ---- shared-MM same-address reuse with mprotect/unmap/remap ---- */

struct mm_control {
    _Atomic uint32_t command;
    _Atomic uint32_t done;
    _Atomic uint32_t seed;
    _Atomic uint32_t code_payload;
    _Atomic uint32_t worker_data_checksum;
    _Atomic uint32_t worker_code_checksum;
};

struct mm_worker_arg {
    struct mm_control* control;
    void* data;
    void* code;
    int tid;
    unsigned cpu;
    _Atomic int ready;
};

static uint32_t mm_word(uint32_t seed, uint32_t index) {
    return seed ^ (index * UINT32_C(2654435761));
}

static uint32_t mm_seed(uint32_t round) {
    return UINT32_C(0x9e3779b9) * round + UINT32_C(0x12345678);
}

static void fill_mm_page(void* address, uint32_t seed) {
    volatile uint32_t* words = address;
    for (uint32_t i = 0; i < (uint32_t)DataWords; ++i)
        words[i] = mm_word(seed, i);
}

static uint32_t mm_expected_sum(uint32_t seed) {
    uint32_t sum = 0;
    for (uint32_t i = 0; i < (uint32_t)DataWords; ++i)
        sum += mm_word(seed, i);
    return sum;
}

static void mm_wake_command(struct mm_control* control, uint32_t command, uint32_t value) {
    (void)command;
    set_uint(&control->command, value);
}

static void* mm_worker_main(void* argument) {
    struct mm_worker_arg* self = argument;
    self->tid = (int)syscall(SYS_gettid);
    pin_cpu(self->cpu);
    set_int(&self->ready, 1);
    uint32_t total = 0;
    for (uint32_t round = 1; round <= DataRounds; ++round) {
        wait_uint_ge(&self->control->command, round, WaitTimeoutMs, "mm data command");
        uint32_t seed = atomic_load_explicit(&self->control->seed, memory_order_acquire);
        volatile uint32_t* words = self->data;
        uint32_t round_sum = 0;
        for (uint32_t i = 0; i < (uint32_t)DataWords; ++i) {
            uint32_t expected = mm_word(seed, i);
            CHECK(words[i] == expected);
            round_sum += expected;
        }
        total += round_sum;
        set_uint(&self->control->done, round);
    }
    uint32_t code_total = 0;
    for (uint32_t round = 1; round <= CodeRounds; ++round) {
        uint32_t command = DataRounds + round;
        wait_uint_ge(&self->control->command, command, WaitTimeoutMs, "mm code command");
        uint32_t payload = atomic_load_explicit(&self->control->code_payload, memory_order_acquire);
        typedef uint32_t (*code_fn)(void);
        code_fn function = (code_fn)self->code;
        uint32_t value = function();
        CHECK(value == payload);
        code_total += value;
        set_uint(&self->control->done, command);
    }
    atomic_store_explicit(&self->control->worker_data_checksum, total, memory_order_release);
    atomic_store_explicit(&self->control->worker_code_checksum, code_total, memory_order_release);
    set_uint(&self->control->done, (uint32_t)(DataRounds + CodeRounds + 1));
    return self;
}

static void mm_peer_wait(struct mm_control* control, uint32_t target) {
    wait_uint_ge(&control->done, target, WaitTimeoutMs, "mm worker done");
}

static void case_mm_reuse(void) {
    struct mm_control* control =
        mmap(NULL, sizeof(*control), PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    CHECK(control != MAP_FAILED);
    memset(control, 0, sizeof(*control));
    void* data = mmap(NULL, Page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    void* code = mmap(NULL, Page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(data != MAP_FAILED && code != MAP_FAILED);
    struct mm_worker_arg worker = {.control = control, .data = data, .code = code, .cpu = worker_cpu(0)};
    pthread_t thread;
    CHECK(pthread_create(&thread, NULL, mm_worker_main, &worker) == 0);
    wait_atomic_eq(&worker.ready, 1, WaitTimeoutMs, "mm worker ready");
    uint32_t expected_total = 0;
    for (uint32_t round = 1; round <= DataRounds; ++round) {
        uint32_t seed = mm_seed(round);
        void* mapped = data;
        switch (round % 4u) {
        case 0:
            CHECK(mprotect(data, Page, PROT_READ | PROT_WRITE) == 0);
            fill_mm_page(data, seed);
            CHECK(mprotect(data, Page, PROT_NONE) == 0);
            CHECK(mprotect(data, Page, PROT_READ) == 0);
            break;
        case 1:
            CHECK(munmap(data, Page) == 0);
            mapped = mmap(data, Page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0);
            CHECK(mapped == data);
            fill_mm_page(mapped, seed);
            CHECK(mprotect(mapped, Page, PROT_READ) == 0);
            break;
        case 2:
            CHECK(mprotect(data, Page, PROT_READ | PROT_WRITE) == 0);
            fill_mm_page(data, seed);
            CHECK(mprotect(data, Page, PROT_READ) == 0);
            break;
        default:
            mapped = mmap(data, Page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0);
            CHECK(mapped == data);
            fill_mm_page(mapped, seed);
            CHECK(mprotect(mapped, Page, PROT_READ) == 0);
            break;
        }
        expected_total += mm_expected_sum(seed);
        atomic_store_explicit(&control->seed, seed, memory_order_release);
        mm_wake_command(control, round, round);
        mm_peer_wait(control, round);
    }
    uint32_t expected_code = 0;
    for (uint32_t round = 1; round <= CodeRounds; ++round) {
        uint32_t payload = 0x100u + round;
        void* mapped = mmap(code, Page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0);
        CHECK(mapped == code);
        uint32_t* instructions = mapped;
        instructions[0] = UINT32_C(0x52800000) | ((payload & 0xffffu) << 5); // movz w0, #payload
        instructions[1] = UINT32_C(0xd65f03c0);                              // ret
        CHECK(mprotect(mapped, Page, PROT_READ | PROT_EXEC) == 0);
        expected_code += payload;
        atomic_store_explicit(&control->code_payload, payload, memory_order_release);
        uint32_t command = DataRounds + round;
        mm_wake_command(control, command, command);
        mm_peer_wait(control, command);
    }
    mm_peer_wait(control, (uint32_t)(DataRounds + CodeRounds + 1));
    CHECK(pthread_join(thread, NULL) == 0);
    uint32_t observed_data = atomic_load_explicit(&control->worker_data_checksum, memory_order_acquire);
    uint32_t observed_code = atomic_load_explicit(&control->worker_code_checksum, memory_order_acquire);
    CHECK(observed_data == expected_total && observed_code == expected_code);
    CHECK(munmap(data, Page) == 0);
    CHECK(munmap(code, Page) == 0);
    CHECK(munmap(control, sizeof(*control)) == 0);
    printf("safe-points-mm-ok owner_tid=%d data_rounds=%d code_rounds=%d data_checksum=%" PRIu32
           " code_checksum=%" PRIu32 "\n",
           (int)leader, DataRounds, CodeRounds, observed_data, observed_code);
    fflush(stdout);
}

/* ---- fork+COW while a peer thread remains active ---- */

static uint32_t fork_word(uint32_t index) {
    return UINT32_C(0x13579bdf) ^ (index * UINT32_C(0x9e3779b1));
}

static uint64_t fork_checksum(const volatile uint32_t* words, size_t count) {
    uint64_t sum = 0;
    for (size_t i = 0; i < count; ++i)
        sum += words[i];
    return sum;
}

struct fork_peer {
    volatile uint32_t* mapping;
    int tid;
    unsigned cpu;
    _Atomic int ready;
    _Atomic int stop;
    _Atomic int bad;
    _Atomic int progress;
};

static void* fork_peer_main(void* argument) {
    struct fork_peer* self = argument;
    self->tid = (int)syscall(SYS_gettid);
    pin_cpu(self->cpu);
    set_int(&self->ready, 1);
    int checks = 0;
    while (!atomic_load_explicit(&self->stop, memory_order_acquire)) {
        uint64_t sum = 0;
        for (size_t i = 0; i < (size_t)(ForkPages * ForkWords); ++i) {
            uint32_t value = self->mapping[i];
            if (value != fork_word((uint32_t)i)) {
                atomic_store_explicit(&self->bad, 1, memory_order_release);
                return self;
            }
            sum += value;
        }
        if (sum != fork_checksum(self->mapping, (size_t)(ForkPages * ForkWords))) {
            atomic_store_explicit(&self->bad, 1, memory_order_release);
            return self;
        }
        ++checks;
        set_int(&self->progress, checks);
        if (sched_yield() != 0)
            break;
    }
    return self;
}

static void case_fork_cow(void) {
    size_t words_count = (size_t)(ForkPages * ForkWords);
    uint32_t* mapping =
        mmap(NULL, (size_t)ForkPages * Page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(mapping != MAP_FAILED);
    for (size_t i = 0; i < words_count; ++i)
        mapping[i] = fork_word((uint32_t)i);
    uint64_t expected = fork_checksum(mapping, words_count);
    struct fork_peer peer = {.mapping = mapping, .cpu = worker_cpu(0)};
    pthread_t thread;
    CHECK(pthread_create(&thread, NULL, fork_peer_main, &peer) == 0);
    wait_atomic_eq(&peer.ready, 1, WaitTimeoutMs, "fork peer ready");
    wait_atomic_gt(&peer.progress, 1, WaitTimeoutMs, "fork peer active");
    int before = atomic_load_explicit(&peer.progress, memory_order_acquire);
    pid_t child = fork();
    if (child < 0 && errno == ENOSYS) {
        atomic_store_explicit(&peer.stop, 1, memory_order_release);
        pthread_join(thread, NULL);
        puts("safe-points-fork-cow-unsupported reason=fork");
        fflush(stdout);
        _Exit(UnsupportedExit);
    }
    CHECK(child >= 0);
    if (child == 0) {
        uint64_t child_sum = 0;
        for (size_t i = 0; i < words_count; ++i) {
            CHECK(mapping[i] == fork_word((uint32_t)i));
            child_sum += mapping[i];
        }
        CHECK(child_sum == expected);
        for (unsigned page = 0; page < ForkPages; ++page) {
            volatile uint32_t* slot = mapping + (size_t)page * ForkWords;
            uint32_t replacement = fork_word(0x1000u + page);
            slot[0] = replacement;
            CHECK(slot[0] == replacement);
        }
        _exit(42);
    }
    int status = 0;
    CHECK(wait_child_bounded(child, &status, WaitTimeoutMs));
    CHECK(WIFEXITED(status) && WEXITSTATUS(status) == 42);
    CHECK(fork_checksum(mapping, words_count) == expected);
    wait_atomic_gt(&peer.progress, before, WaitTimeoutMs, "fork peer after child");
    atomic_store_explicit(&peer.stop, 1, memory_order_release);
    CHECK(pthread_join(thread, NULL) == 0);
    CHECK(atomic_load_explicit(&peer.bad, memory_order_acquire) == 0);
    int peer_checks = atomic_load_explicit(&peer.progress, memory_order_acquire);
    CHECK(peer_checks > 0);
    CHECK(fork_checksum(mapping, words_count) == expected);
    CHECK(munmap(mapping, (size_t)ForkPages * Page) == 0);
    printf("safe-points-fork-cow-ok owner_tid=%d child_status=42 payload_checksum=%" PRIu64
           " peer_checks=%d peer_bad=0\n",
           (int)leader, expected, peer_checks);
    fflush(stdout);
}

/* ---- isolated case runner ---- */

struct case_entry {
    const char* name;
    void (*run)(void);
};

static int run_case(const struct case_entry* entry) {
    pid_t child = fork();
    if (child < 0 && errno == ENOSYS) {
        printf("safe-points-case name=%s status=unsupported\n", entry->name);
        fflush(stdout);
        return UnsupportedExit;
    }
    CHECK(child >= 0);
    if (child == 0) {
        leader = getpid();
        CHECK(syscall(SYS_gettid) == leader);
        long detected = sysconf(_SC_NPROCESSORS_ONLN);
        CHECK(detected >= 1 && detected <= MaxCpus);
        cpus = (unsigned)detected;
        pin_cpu(0);
        entry->run();
        _exit(0);
    }
    int status = 0;
    if (!wait_child_bounded(child, &status, CaseTimeoutMs)) {
        CHECK(kill(child, SIGKILL) == 0);
        CHECK(waitpid(child, &status, 0) == child);
        printf("safe-points-case name=%s status=timeout\n", entry->name);
        fflush(stdout);
        return 1;
    }
    if (WIFEXITED(status) && WEXITSTATUS(status) == 0) {
        printf("safe-points-case name=%s status=ok\n", entry->name);
        fflush(stdout);
        return 0;
    }
    if (WIFEXITED(status) && WEXITSTATUS(status) == UnsupportedExit) {
        printf("safe-points-case name=%s status=unsupported\n", entry->name);
        fflush(stdout);
        return UnsupportedExit;
    }
    if (WIFSIGNALED(status)) {
        printf("safe-points-case name=%s status=failed signal=%d\n", entry->name, WTERMSIG(status));
    } else {
        int code = WIFEXITED(status) ? WEXITSTATUS(status) : -1;
        printf("safe-points-case name=%s status=failed exit=%d\n", entry->name, code);
    }
    fflush(stdout);
    return 1;
}

int main(void) {
    setvbuf(stdout, NULL, _IONBF, 0);
    setvbuf(stderr, NULL, _IONBF, 0);
    leader = getpid();
    CHECK(leader == (pid_t)syscall(SYS_gettid));
    long detected = sysconf(_SC_NPROCESSORS_ONLN);
    CHECK(detected >= 1 && detected <= MaxCpus);
    cpus = (unsigned)detected;
    pin_cpu(0);
    static const struct case_entry cases[] = {
        {"signals", case_signals},   {"timerfd", case_timerfd},   {"group_exit", case_group_exit},
        {"mm_reuse", case_mm_reuse}, {"fork_cow", case_fork_cow},
    };
    int ok = 0, failed = 0, unsupported = 0;
    for (size_t i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        int status = run_case(&cases[i]);
        if (status == 0)
            ++ok;
        else if (status == UnsupportedExit)
            ++unsupported;
        else
            ++failed;
    }
    printf("safe-points-summary cases=%zu ok=%d failed=%d unsupported=%d\n", sizeof(cases) / sizeof(cases[0]), ok,
           failed, unsupported);
    fflush(stdout);
    return (failed || unsupported) ? 1 : 0;
}
