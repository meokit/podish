#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <sched.h>
#include <signal.h>
#include <stdio.h>
#include <string.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "line %d: %s failed (errno %d)\n", __LINE__, #expr, errno);                                \
            _exit(1);                                                                                                  \
        }                                                                                                              \
    } while (0)

static pid_t reader(int offset) {
    int fd = open("/slow", O_RDONLY);
    CHECK(fd >= 0);
    pid_t pid = fork();
    CHECK(pid >= 0);
    if (pid == 0) {
        // The only blocking operation in this child is the cold read. Each
        // child has its own open file and checks a different slice.
        char bytes[3];
        ssize_t n = pread(fd, bytes, sizeof(bytes), offset);
#ifdef TEST_RETRY
        CHECK(n == -1 && errno == EIO);
#else
        CHECK(n == sizeof(bytes) && !memcmp(bytes, &"SLOW"[offset], sizeof(bytes)));
#endif
        _exit(0);
    }
    CHECK(close(fd) == 0);
    return pid;
}

static void wait_for_read(pid_t pid) {
    char path[64], stat[128];
    snprintf(path, sizeof(path), "/proc/%d/stat", pid);
    for (;;) {
        int fd = open(path, O_RDONLY);
        CHECK(fd >= 0);
        ssize_t n = read(fd, stat, sizeof(stat) - 1);
        CHECK(n > 0 && close(fd) == 0);
        stat[n] = 0;
        char* end = strrchr(stat, ')');
        CHECK(end && stat + n - end >= 3);
        if (end[2] == 'S')
            return;
        CHECK(end[2] == 'R');
        sched_yield();
    }
}

static void reap(pid_t pid, int signal) {
    int status;
    CHECK(waitpid(pid, &status, 0) == pid);
    if (signal) {
        CHECK(WIFSIGNALED(status) && WTERMSIG(status) == signal);
    } else {
        CHECK(WIFEXITED(status) && WEXITSTATUS(status) == 0);
    }
}

static void check_file(const char* path, const char* expected) {
    char bytes[4];
    int fd = open(path, O_RDONLY);
    CHECK(fd >= 0 && read(fd, bytes, sizeof(bytes)) == sizeof(bytes));
    CHECK(!memcmp(bytes, expected, sizeof(bytes)) && close(fd) == 0);
}

int main(void) {
    pid_t first = reader(0);
    // The harness sends stdin only once the HTTP request is held.
    char c;
    CHECK(read(STDIN_FILENO, &c, 1) == 1);
    pid_t second = reader(1);
    wait_for_read(second);
    wait_for_read(first);
#if defined(TEST_CANCEL) || defined(TEST_RESTART)
    CHECK(kill(first, SIGKILL) == 0);
    reap(first, SIGKILL);
    wait_for_read(second);
#endif
#ifdef TEST_RESTART
    CHECK(kill(second, SIGKILL) == 0);
    reap(second, SIGKILL);
#endif
    check_file("/fast", "FAST");
    // Let the server release the held response only after both reads have
    // parked and any requested cancellation has finished.
    CHECK(write(STDOUT_FILENO, "FAST completed\n", 15) == 15);
#if !defined(TEST_CANCEL) && !defined(TEST_RESTART)
    reap(first, 0);
#endif
#ifndef TEST_RESTART
    reap(second, 0);
#endif
    // After a 503 this must fetch again. After success even a cancelled
    // initiator must leave a reusable window for a fresh open.
    check_file("/slow", "SLOW");
    puts("SLOW completed");
    return 0;
}
