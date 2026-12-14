#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "line %d: %s failed (errno %d)\n", __LINE__, #expr, errno);                                \
            _exit(1);                                                                                                  \
        }                                                                                                              \
    } while (0)

enum { PREFIX = 64 * 1024, PATCH = 4094 };
static char expected[PREFIX + 4];
static _Alignas(4096) char actual[PREFIX + 4];

static void check_contents(const char* path, const struct stat* lower) {
    struct stat st;
    int fd = open(path, O_RDONLY);
    CHECK(fd >= 0 && !fstat(fd, &st) && st.st_size == sizeof(expected));
    if (lower)
        CHECK(st.st_dev == lower->st_dev && st.st_ino == lower->st_ino);
    CHECK(pread(fd, actual, PREFIX, 0) == PREFIX);
    // Span the range boundary to fetch the final bytes independently of
    // the writer's held request. Verify the prefix too, including the overlap.
    CHECK(!memcmp(actual, expected, PREFIX));
    CHECK(pread(fd, actual, 8, PREFIX - 4) == 8);
    CHECK(!memcmp(actual, expected + PREFIX - 4, 8));
    CHECK(close(fd) == 0);
}

static void patch_file(int fail) {
    int fd = open("/slow", O_WRONLY);
    CHECK(fd >= 0);
    ssize_t n = pwrite(fd, "EDIT", 4, PATCH);
    if (fail)
        CHECK(n == -1 && errno == EIO);
    else
        CHECK(n == 4);
    CHECK(close(fd) == 0);
}

static void recreate(const char* path) {
    CHECK(open(path, O_RDONLY) == -1 && errno == ENOENT);
    int fd = open(path, O_EXCL | O_CREAT | O_RDWR, 0600);
    CHECK(fd >= 0 && write(fd, "new", 3) == 3 && close(fd) == 0);
    fd = open(path, O_RDONLY);
    CHECK(fd >= 0 && read(fd, actual, 4) == 3 && !memcmp(actual, "new", 3));
    CHECK(close(fd) == 0 && unlink(path) == 0);
    CHECK(open(path, O_RDONLY) == -1 && errno == ENOENT);
}

int main(void) {
    memset(expected, 'L', PREFIX);
    memcpy(expected + PREFIX, "SLOW", 4);
    // Warm only the spanning window. Chromium can serialize simultaneous
    // requests to the same URL even for different byte ranges.
    struct stat lower;
    int fd = open("/slow", O_RDONLY);
    CHECK(fd >= 0 && !fstat(fd, &lower) && pread(fd, actual, 8, PREFIX - 4) == 8);
    CHECK(!memcmp(actual, expected + PREFIX - 4, 8) && close(fd) == 0);

    pid_t pid = fork();
    CHECK(pid >= 0);
    if (!pid) {
#ifdef TEST_COPY_ERROR
        patch_file(1);
#else
        patch_file(0);
#endif
        _exit(0);
    }

    // The server has returned the first chunk and is holding the tail.
    char c;
    CHECK(read(STDIN_FILENO, &c, 1) == 1);
    check_contents("/slow", &lower);
    int status;
#ifdef TEST_COPY_CANCEL
    CHECK(!kill(pid, SIGKILL));
    CHECK(waitpid(pid, &status, 0) == pid && WIFSIGNALED(status) && WTERMSIG(status) == SIGKILL);
#endif
    CHECK(write(STDOUT_FILENO, "FAST completed\n", 15) == 15);
#ifndef TEST_COPY_CANCEL
    CHECK(waitpid(pid, &status, 0) == pid && WIFEXITED(status) && WEXITSTATUS(status) == 0);
#endif
#if defined(TEST_COPY_ERROR) || defined(TEST_COPY_CANCEL)
    check_contents("/slow", &lower);
    patch_file(0);
#endif

    memcpy(expected + PATCH, "EDIT", 4);
    check_contents("/slow", NULL);
    CHECK(rename("/slow", "/fast") == 0);
    check_contents("/fast", NULL);
    CHECK(unlink("/fast") == 0);
    recreate("/slow");
    recreate("/fast");
    puts("SLOW completed");
    return 0;
}
