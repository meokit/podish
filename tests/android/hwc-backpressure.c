// cc -std=gnu11 -Wall -Wextra -Werror -pthread -Itests/android/stubs tests/android/hwc-backpressure.c -o /tmp/hwc-test
#define _GNU_SOURCE
#include <assert.h>
#include <errno.h>
#include <pthread.h>
#include <sys/socket.h>
#include <time.h>
#ifdef __APPLE__
#define SOCK_CLOEXEC 0
#endif

static int waits;
static int force_timeout;
static int test_wait(pthread_cond_t* cond, pthread_mutex_t* mutex, clockid_t clock, const struct timespec* until) {
    assert(clock == CLOCK_MONOTONIC && until->tv_sec > 0);
    ++waits;
    if (force_timeout)
        return ETIMEDOUT;
    // Bound the test even if a release forgets to notify.
    struct timespec limit;
    clock_gettime(CLOCK_REALTIME, &limit);
    limit.tv_sec++;
    int rc = pthread_cond_timedwait(cond, mutex, &limit);
    assert(rc == 0);
    return rc;
}
#define pthread_cond_clockwait test_wait
#include "../../android/hwc/wayland.c"

enum scenario { RELEASE, FEEDBACK, DISCONNECT };
static void* reader(void* data) {
    pthread_mutex_lock(&connection.lock);
    switch (*(enum scenario*)data) {
    case RELEASE:
        assert(event(&(struct message){.object = 42, .size_opcode = (8u << 16) | 1}));
        break;
    case FEEDBACK:
        assert(event(&(struct message){.object = 43, .size_opcode = (8u << 16) | 2}));
        break;
    case DISCONNECT:
        reset_connection();
        break;
    }
    pthread_mutex_unlock(&connection.lock);
    return NULL;
}

static void check(enum scenario scenario) {
    pthread_mutex_lock(&connection.lock);
    reset_connection();
    int sockets[2];
    assert(!socketpair(AF_UNIX, SOCK_STREAM, 0, sockets));
    connection.fd = sockets[0];
    connection.configured = connection.monotonic_presentation_clock = true;
    connection.retirement = 10;
    connection.presentation = 11;
    struct feedback* feedback = NULL;
    waits = 0;
    assert(wait_for_hwc_frame(&feedback) == connection.frames && feedback == connection.feedbacks);
    assert(!waits);
    if (scenario == FEEDBACK) {
        for (unsigned i = 0; i < MAX_FEEDBACKS; ++i)
            connection.feedbacks[i].id = 43 + i;
    } else {
        for (unsigned i = 0; i < MAX_FRAMES; ++i)
            connection.frames[i] = (struct frame){.buffer = i + 100, .release = 42 + i, .signal_fd = -1};
    }
    pthread_t thread;
    if (!force_timeout)
        assert(!pthread_create(&thread, NULL, reader, &scenario));
    struct frame* frame = wait_for_hwc_frame(&feedback);
    assert(waits > 0);
    if (scenario == DISCONNECT || force_timeout)
        assert(!frame && !connection.configured);
    else
        assert(frame == connection.frames && feedback == connection.feedbacks);
    reset_connection();
    close(sockets[1]);
    pthread_mutex_unlock(&connection.lock);
    if (!force_timeout)
        assert(!pthread_join(thread, NULL));
}

int main(void) {
    check(RELEASE);
    check(FEEDBACK);
    check(DISCONNECT);
    force_timeout = 1;
    check(RELEASE);
    return 0;
}
