// One shared descriptor table, one in-flight descriptor replacement, and
// independent cold page requests on the surviving open description.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <sched.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "%s failed at %d, errno=%d\n", #expr, __LINE__, errno);                                    \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)

enum { REUSE, RESTART, KILL_READER, PROTECT };
#ifndef MODE
#define MODE REUSE
#endif

enum { PAGE = 4096, READERS = 4, WARM = READERS * PAGE };
static unsigned char expected[WARM + PAGE];
static _Alignas(PAGE) unsigned char actual[READERS][PAGE];
static atomic_int stop;
static pthread_barrier_t ready;
static int original, alias;

// A single runnable task takes the owner's solo slice. Keep a peer runnable
// even when the other readers are parked on the payload worker.
static void* peer(void* unused) {
    (void)unused;
    while (!atomic_load(&stop))
        sched_yield();
    return NULL;
}

static void* reader(void* arg) {
    int index = *(int*)arg;
    int fd = index ? original : alias;
    // A short read establishes the descriptor hint without touching the
    // target page. The harness only gates queued reads below WARM.
    unsigned char byte;
    CHECK(pread(fd, &byte, 1, WARM) == 1 && byte == expected[WARM]);
    if (index)
        pthread_barrier_wait(&ready);
    ssize_t count = pread(fd, actual[index], PAGE, index * PAGE);
    if (MODE == PROTECT && !index) {
        CHECK(count == -1 && errno == EFAULT);
        CHECK(mprotect(actual[0], PAGE, PROT_READ | PROT_WRITE) == 0);
        for (size_t j = 0; j < PAGE; ++j)
            CHECK(actual[0][j] == 0xff);
        count = pread(fd, actual[0], PAGE, 0);
    }
    CHECK(count == PAGE);
    CHECK(!memcmp(actual[index], expected + index * PAGE, PAGE));
    return NULL;
}

static atomic_int caught;

static void handler(int sig) {
    atomic_store(&caught, sig);
}

static void verify_replacement(void) {
    unsigned char bytes[PAGE];
    CHECK(pread(alias, bytes, PAGE, 0) == 3 && !memcmp(bytes, "NEW", 3));
}

int main(void) {
    const char* path = "/data/lanes";
    for (size_t i = 0; i < sizeof(expected); ++i)
        expected[i] = (unsigned char)(i * 47 + i / 251);

    original = open(path, O_RDONLY);
    if (original < 0 && errno == ENOENT) {
        int fd = open(path, O_CREAT | O_EXCL | O_WRONLY, 0600);
        CHECK(fd >= 0);
        CHECK(write(fd, expected, sizeof(expected)) == sizeof(expected));
        CHECK(fsync(fd) == 0 && close(fd) == 0);
        puts("SEEDED");
        return 0;
    }
    CHECK(original >= 0 && lseek(original, 11, SEEK_SET) == 11);
    alias = dup(original);
    CHECK(alias >= 0);
    memset(actual, 0xff, sizeof(actual));
    pthread_t sibling, readers[READERS];
    int indices[READERS] = {0};
    pid_t child = -1;
    if (MODE == RESTART) {
        struct sigaction action = {.sa_handler = handler, .sa_flags = SA_RESTART};
        CHECK(sigemptyset(&action.sa_mask) == 0 && sigaction(SIGUSR1, &action, NULL) == 0);
    }
    if (MODE == KILL_READER) {
        child = fork();
        CHECK(child >= 0);
        if (!child) {
            reader(indices);
            _exit(2); // The parent must reap us before the gate opens.
        }
    }
    CHECK(pthread_create(&sibling, NULL, peer, NULL) == 0);
    if (MODE != KILL_READER)
        CHECK(pthread_create(&readers[0], NULL, reader, indices) == 0);
    // Stdin is sent only after the first reader has reached OPFS.
    char key;
    CHECK(read(STDIN_FILENO, &key, 1) == 1);
    if (MODE == RESTART) {
        CHECK(pthread_kill(readers[0], SIGUSR1) == 0);
        while (!atomic_load(&caught))
            sched_yield();
        CHECK(atomic_load(&caught) == SIGUSR1);
    } else if (MODE == PROTECT) {
        CHECK(mprotect(actual[0], PAGE, PROT_NONE) == 0);
    } else if (MODE == KILL_READER) {
        int status;
        CHECK(kill(child, SIGKILL) == 0 && waitpid(child, &status, 0) == child);
        CHECK(WIFSIGNALED(status) && WTERMSIG(status) == SIGKILL);
    } else {
        int replacement = memfd_create("replacement", 0);
        CHECK(replacement >= 0 && write(replacement, "NEW", 3) == 3);
        CHECK(close(alias) == 0);
        CHECK(dup2(replacement, alias) == alias && close(replacement) == 0);
        verify_replacement();
    }

    CHECK(pthread_barrier_init(&ready, NULL, READERS) == 0);
    for (int i = 1; i < READERS; ++i) {
        indices[i] = i;
        CHECK(pthread_create(&readers[i], NULL, reader, &indices[i]) == 0);
    }
    pthread_barrier_wait(&ready);
    puts("SIBLING completed");
    fflush(stdout);
    for (int i = (MODE == KILL_READER); i < READERS; ++i)
        CHECK(pthread_join(readers[i], NULL) == 0);
    if (MODE == KILL_READER)
        reader(indices); // A fresh read must work after the orphaned reply.
    atomic_store(&stop, 1);
    CHECK(pthread_join(sibling, NULL) == 0 && pthread_barrier_destroy(&ready) == 0);
    CHECK(lseek(original, 0, SEEK_CUR) == 11);
    if (MODE == REUSE)
        verify_replacement();
    CHECK(lseek(alias, 0, SEEK_CUR) == (MODE == REUSE ? 3 : 11));
    CHECK(close(alias) == 0 && close(original) == 0);
    puts("LANES completed");
    return 0;
}
