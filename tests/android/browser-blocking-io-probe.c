// Small guest-only regression for asynchronous syscall completion. All reads
// and polls are normal blocking guest I/O; the peer deliberately writes later.
#define _GNU_SOURCE
#include <errno.h>
#include <poll.h>
#include <pthread.h>
#include <sched.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/epoll.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

static long long monotonic_ms(void) {
    struct timespec now;
    if (clock_gettime(CLOCK_MONOTONIC, &now) != 0) {
        perror("clock_gettime");
        exit(1);
    }
    return (long long)now.tv_sec * 1000 + now.tv_nsec / 1000000;
}

static void require(int condition, const char* description) {
    if (!condition) {
        fprintf(stderr, "FAIL %s (errno=%d)\n", description, errno);
        exit(1);
    }
}

static struct {
    int fd;
    atomic_int ready;
} peer;

static void* delayed_write(void* unused) {
    (void)unused;
    while (!atomic_load_explicit(&peer.ready, memory_order_acquire))
        sched_yield();
    // Keep the peer runnable so the test isolates readable-event delivery,
    // not a separate sleeping writer's timer completion.
    long long deadline = monotonic_ms() + 50;
    while (monotonic_ms() < deadline)
        sched_yield();
    require(write(peer.fd, "P", 1) == 1, "peer write");
    puts("peer wrote");
    fflush(stdout);
    return NULL;
}

enum wait_kind { WAIT_POLL, WAIT_READ, WAIT_EPOLL };

static void check_peer(enum wait_kind kind) {
    const char* name = kind == WAIT_POLL ? "poll" : kind == WAIT_READ ? "read" : "epoll";
    int sockets[2], epfd = -1;
    require(socketpair(AF_UNIX, SOCK_STREAM, 0, sockets) == 0, "socketpair");
    if (kind == WAIT_EPOLL) {
        epfd = epoll_create1(0);
        require(epfd >= 0, "epoll_create1");
        struct epoll_event ev = {.events = EPOLLIN, .data.fd = sockets[0]};
        require(epoll_ctl(epfd, EPOLL_CTL_ADD, sockets[0], &ev) == 0, "epoll_ctl");
    }
    peer.fd = sockets[1];
    atomic_store(&peer.ready, 0);
    pthread_t thread;
    require(pthread_create(&thread, NULL, delayed_write, NULL) == 0, "pthread_create");
    printf("waiting %s\n", name);
    fflush(stdout);
    long long start = monotonic_ms();
    atomic_store_explicit(&peer.ready, 1, memory_order_release);
    if (kind == WAIT_POLL) {
        struct pollfd pfd = {.fd = sockets[0], .events = POLLIN};
        require(poll(&pfd, 1, 1000) == 1 && pfd.revents == POLLIN, "poll readable");
    } else if (kind == WAIT_EPOLL) {
        struct epoll_event ev;
        require(epoll_wait(epfd, &ev, 1, 1000) == 1 && ev.events == EPOLLIN && ev.data.fd == sockets[0],
                "epoll readable");
    }
    char data;
    require(read(sockets[0], &data, 1) == 1 && data == 'P', "peer read");
    require(monotonic_ms() - start >= 30, "reader actually waited");
    require(pthread_join(thread, NULL) == 0, "pthread_join");
    if (epfd >= 0)
        close(epfd);
    close(sockets[0]);
    close(sockets[1]);
    printf("PASS blocking %s\n", name);
    fflush(stdout);
}

static void check_timeout(void) {
    int sockets[2];
    require(socketpair(AF_UNIX, SOCK_STREAM, 0, sockets) == 0, "timeout socketpair");
    struct pollfd pfd = {.fd = sockets[0], .events = POLLIN};
    long long start = monotonic_ms();
    puts("waiting poll timeout");
    fflush(stdout);
    require(poll(&pfd, 1, 50) == 0 && pfd.revents == 0, "poll timeout");
    require(monotonic_ms() - start >= 30, "poll actually timed out");
    close(sockets[0]);
    close(sockets[1]);
    puts("PASS poll timeout");
    fflush(stdout);
}

static void check_sleep(void) {
    long long start = monotonic_ms();
    struct timespec duration = {.tv_nsec = 50 * 1000000};
    puts("waiting nanosleep");
    fflush(stdout);
    require(nanosleep(&duration, NULL) == 0, "nanosleep");
    require(monotonic_ms() - start >= 30, "nanosleep actually waited");
    puts("PASS nanosleep");
    fflush(stdout);
}

int main(void) {
    setvbuf(stdout, NULL, _IONBF, 0);
#if defined(PROBE_ONLY_READ)
    check_peer(WAIT_READ);
#elif defined(PROBE_ONLY_SLEEP)
    check_sleep();
#else
    check_peer(WAIT_POLL);
    check_peer(WAIT_READ);
    check_peer(WAIT_EPOLL);
    check_timeout();
    check_sleep();
#endif
    puts("PASS blocking I/O probe");
    return 0;
}
