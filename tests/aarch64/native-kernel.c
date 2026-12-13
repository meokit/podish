// Exercise multiple kernel components in the same Linux process and its child.
#define _GNU_SOURCE
#undef NDEBUG
#include <assert.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/epoll.h>
#include <sys/eventfd.h>
#include <sys/mman.h>
#include <sys/resource.h>
#include <sys/syscall.h>
#include <sys/timerfd.h>
#include <sys/wait.h>
#include <unistd.h>

static int channel[2], notify;
static pid_t leader;
static volatile sig_atomic_t received;

static void on_signal(int signo) {
    received = signo;
}

static void* produce(void* unused) {
    assert(getpid() == leader && syscall(SYS_gettid) != leader);
    int duplicate = dup(channel[1]);
    assert(duplicate >= 0);
    uint64_t value = 73;
    assert(write(duplicate, &value, sizeof value) == sizeof value);
    assert(close(duplicate) == 0);
    assert(eventfd_write(notify, 3) == 0);
    return unused;
}

int main(void) {
    leader = getpid();
    assert(leader == syscall(SYS_gettid));
    assert(signal(SIGUSR1, on_signal) != SIG_ERR);
    assert(raise(SIGUSR1) == 0 && received == SIGUSR1);
    assert(pipe2(channel, O_CLOEXEC) == 0);
    notify = eventfd(0, EFD_CLOEXEC);
    int timer = timerfd_create(CLOCK_MONOTONIC, TFD_CLOEXEC);
    int ep = epoll_create1(EPOLL_CLOEXEC);
    assert(timer >= 0 && notify >= 0 && ep >= 0);
    int descriptors[] = {channel[0], notify, timer};
    for (int i = 0; i < 3; ++i) {
        struct epoll_event ev = {.events = EPOLLIN | EPOLLONESHOT, .data.u32 = i};
        assert(epoll_ctl(ep, EPOLL_CTL_ADD, descriptors[i], &ev) == 0);
    }
    struct itimerspec alarm = {.it_value.tv_nsec = 5000000};
    assert(timerfd_settime(timer, 0, &alarm, NULL) == 0);
    pthread_t thread;
    assert(pthread_create(&thread, NULL, produce, NULL) == 0);
    int seen = 0;
    while (seen != 7) {
        struct epoll_event ev;
        assert(epoll_wait(ep, &ev, 1, 3000) == 1);
        unsigned i = ev.data.u32;
        assert(i < 3 && !(seen & (1 << i)));
        seen |= 1 << i;
        uint64_t value;
        assert(read(descriptors[i], &value, sizeof value) == sizeof value);
        assert(value == (i == 0 ? 73 : i == 1 ? 3 : 1));
    }
    assert(pthread_join(thread, NULL) == 0);
    assert(close(ep) == 0 && close(timer) == 0 && close(notify) == 0);
    assert(close(channel[0]) == 0 && close(channel[1]) == 0);
    char* mapping = mmap(NULL, 12288, PROT_READ | PROT_WRITE, MAP_ANONYMOUS | MAP_PRIVATE, -1, 0);
    assert(mapping != MAP_FAILED);
    mapping[8192] = 42;
    assert(mprotect(mapping + 4096, 4096, PROT_NONE) == 0);
    struct rlimit limits;
    assert(getrlimit(RLIMIT_NOFILE, &limits) == 0 && limits.rlim_cur > 1);
    pid_t child = fork();
    assert(child >= 0);
    if (!child) {
        assert(getppid() == leader && mapping[8192] == 42);
        mapping[8192] = 7;
        limits.rlim_cur--;
        assert(setrlimit(RLIMIT_NOFILE, &limits) == 0);
        _exit(0);
    }
    int status;
    assert(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    struct rlimit after;
    assert(getrlimit(RLIMIT_NOFILE, &after) == 0 && after.rlim_cur == limits.rlim_cur);
    assert(mapping[8192] == 42 && munmap(mapping, 12288) == 0);
    puts("native-kernel-ok");
    return 0;
}
