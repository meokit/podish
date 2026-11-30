#define _GNU_SOURCE
#include <errno.h>
#include <inttypes.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/wait.h>
#include <termios.h>
#include <time.h>
#include <unistd.h>

enum { MaxWorkers = 16, SpinBatch = 128 };

struct lane {
    _Alignas(64) atomic_uint_fast64_t progress;
    uint64_t checksum;
};

struct shared_state {
    atomic_int stop;
    struct lane lanes[MaxWorkers];
};

static struct shared_state *state;

static void fail(const char *what)
{
    perror(what);
    _Exit(1);
}

static void print_marker(const char *text)
{
    size_t pending = strlen(text);
    while (pending) {
        ssize_t done = write(STDOUT_FILENO, text, pending);
        if (done <= 0) fail("write marker");
        text += done;
        pending -= (size_t)done;
    }
}

static void *spin(void *argument)
{
    struct lane *lane = argument;
    uint64_t progress = 0;
    uint64_t checksum = UINT64_C(0x274bcfa199e91cd5);
    while (!atomic_load_explicit(&state->stop, memory_order_acquire)) {
        for (unsigned i = 0; i < SpinBatch; ++i) {
            checksum ^= checksum >> 13;
            checksum *= UINT64_C(0x9e3779b97f4a7c15);
            checksum += progress + i;
        }
        progress += SpinBatch;
        atomic_store_explicit(&lane->progress, progress, memory_order_relaxed);
    }
    lane->checksum = checksum;
    return NULL;
}

static void start_background(unsigned workers)
{
    if (setpgid(0, 0) != 0) fail("setpgid background");
    pthread_t threads[MaxWorkers - 1];
    for (unsigned i = 1; i < workers; ++i) {
        errno = pthread_create(&threads[i - 1], NULL, spin, &state->lanes[i]);
        if (errno) fail("pthread_create");
    }
    spin(&state->lanes[0]);
    for (unsigned i = 1; i < workers; ++i) {
        errno = pthread_join(threads[i - 1], NULL);
        if (errno) fail("pthread_join");
    }
    _Exit(0);
}

static uint64_t progress(unsigned workers)
{
    uint64_t total = 0;
    for (unsigned i = 0; i < workers; ++i)
        total += atomic_load_explicit(&state->lanes[i].progress, memory_order_relaxed);
    return total;
}

static void wait_for_background(unsigned workers)
{
    const struct timespec settle = { .tv_nsec = 1000000 };
    for (unsigned i = 0; i < workers; ++i) {
        while (!atomic_load_explicit(&state->lanes[i].progress, memory_order_relaxed)) {
            if (nanosleep(&settle, NULL) != 0) fail("nanosleep");
        }
    }
}

static unsigned number(const char *text, unsigned min, unsigned max)
{
    char *end;
    unsigned long value = strtoul(text, &end, 10);
    if (!*text || *end || value < min || value > max) {
        errno = EINVAL;
        fail("argument");
    }
    return (unsigned)value;
}

int main(int argc, char **argv)
{
    if (argc != 3) {
        errno = EINVAL;
        fail("usage: smp-urgent-tty WORKERS REQUESTS");
    }
    const unsigned workers = number(argv[1], 0, MaxWorkers);
    const unsigned requests = number(argv[2], 1, 100000);
    const pid_t foreground = tcgetpgrp(STDIN_FILENO);
    if (foreground <= 0 || foreground != getpgrp()) {
        errno = ENOTTY;
        fail("expected the controlling tty foreground group");
    }
    struct termios settings;
    if (tcgetattr(STDIN_FILENO, &settings) != 0) fail("tcgetattr");
    settings.c_lflag = (settings.c_lflag | ICANON) & ~ECHO;
    if (tcsetattr(STDIN_FILENO, TCSANOW, &settings) != 0) fail("tcsetattr");

    state = mmap(NULL, sizeof(*state), PROT_READ | PROT_WRITE, MAP_ANONYMOUS | MAP_SHARED, -1, 0);
    if (state == MAP_FAILED) fail("mmap");
    atomic_init(&state->stop, 0);
    for (unsigned i = 0; i < workers; ++i) atomic_init(&state->lanes[i].progress, 0);
    pid_t child = -1;
    if (workers) {
        child = fork();
        if (child < 0) fail("fork");
        if (child == 0) start_background(workers);
    }
    wait_for_background(workers);

    char marker[128];
    snprintf(marker, sizeof(marker), "urgent-start workers=%u foreground=%jd background=%jd\n",
             workers, (intmax_t)foreground, (intmax_t)child);
    print_marker(marker);
    for (unsigned i = 0; i < requests; ++i) {
        char expected[32], input[32];
        snprintf(expected, sizeof(expected), "wake-%u\n", i);
        const uint64_t before = progress(workers);
        snprintf(marker, sizeof(marker), "urgent-read %u\n", i);
        print_marker(marker);
        const ssize_t count = read(STDIN_FILENO, input, sizeof(input));
        if (count != (ssize_t)strlen(expected) || memcmp(input, expected, (size_t)count) != 0) {
            errno = EIO;
            fail("unexpected tty read");
        }
        const uint64_t advanced = progress(workers) - before;
        if (workers && !advanced) {
            errno = EIO;
            fail("background made no progress");
        }
        snprintf(marker, sizeof(marker), "urgent-ack %u %" PRIu64 "\n", i, advanced);
        print_marker(marker);
    }
    atomic_store_explicit(&state->stop, 1, memory_order_release);
    if (workers) {
        int status;
        if (waitpid(child, &status, 0) != child || !WIFEXITED(status) || WEXITSTATUS(status) != 0)
            fail("background exit");
        for (unsigned i = 0; i < workers; ++i) {
            if (!atomic_load_explicit(&state->lanes[i].progress, memory_order_relaxed) ||
                !state->lanes[i].checksum) {
                errno = EIO;
                fail("background result");
            }
        }
    }
    snprintf(marker, sizeof(marker), "urgent-check requests=%u workers=%u\n", requests, workers);
    print_marker(marker);
    return 0;
}
