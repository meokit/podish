// Real ARM64 Linux guest: timer wake latency while CPU-bound peers are runnable.
// This is a bounded scheduler test, not an Android boot substitute.
#include <errno.h>
#include <inttypes.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

static uint64_t monotonic_us(void) {
    struct timespec now;
    if (clock_gettime(CLOCK_MONOTONIC, &now) != 0)
        exit(1);
    return (uint64_t)now.tv_sec * 1000000 + (uint64_t)now.tv_nsec / 1000;
}

int main(void) {
    enum { peers = 2, samples = 12 };
    int ready[2];
    if (pipe(ready) != 0)
        return 1;
    pid_t children[peers];
    for (int i = 0; i < peers; i++) {
        children[i] = fork();
        if (children[i] < 0)
            return 2;
        if (children[i] == 0) {
            close(ready[0]);
            if (write(ready[1], "r", 1) != 1)
                _exit(3);
            close(ready[1]);
            // Deliberately runnable without a host call, sleep or yield.
            volatile uint64_t value = (uint64_t)i + 1;
            for (;;)
                value = value * UINT64_C(6364136223846793005) + 1;
        }
    }
    close(ready[1]);
    for (int i = 0; i < peers; i++) {
        char byte;
        if (read(ready[0], &byte, 1) != 1)
            return 4;
    }
    close(ready[0]);

    uint64_t sum = 0, max = 0;
    for (int i = 0; i < samples; i++) {
        struct timespec delay = {.tv_sec = 0, .tv_nsec = 20000000};
        uint64_t start = monotonic_us();
        while (nanosleep(&delay, &delay) != 0) {
            if (errno != EINTR)
                return 5;
        }
        uint64_t duration = monotonic_us() - start;
        if (duration < 19000)
            return 6; // Must still honor the requested sleep.
        sum += duration;
        if (duration > max)
            max = duration;
        printf("timer sample %d: requested_us=20000 actual_us=%" PRIu64 "\n", i, duration);
    }
    for (int i = 0; i < peers; i++) {
        if (kill(children[i], SIGKILL) != 0)
            return 7;
        int status;
        if (waitpid(children[i], &status, 0) != children[i] || !WIFSIGNALED(status))
            return 8;
    }
    printf("PASS scheduler latency probe: samples=%d mean_us=%" PRIu64 " max_us=%" PRIu64 "\n", samples, sum / samples,
           max);
    return 0;
}
