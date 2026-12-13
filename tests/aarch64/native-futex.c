// Check the Guest ABI and the handoff from lane-local waits to owner operations.
#define _GNU_SOURCE
#undef NDEBUG
#include <assert.h>
#include <errno.h>
#include <linux/futex.h>
#include <pthread.h>
#include <sched.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>

static uint32_t source, first, second;

static void* park(void* arg) {
    uint32_t mask = (uintptr_t)arg;
    assert(syscall(SYS_futex, &source, FUTEX_WAIT_BITSET_PRIVATE, 0, NULL, NULL, mask) == 0);
    return NULL;
}

// Move exactly one registered waiter. The word stays zero so WAIT cannot
// return EAGAIN before or after the owner handles the requeue.
static void move_one(uint32_t* from, uint32_t* to, int flags) {
    assert(syscall(SYS_futex, from, FUTEX_CMP_REQUEUE | flags, 0, 1, to, 1) == -1 && errno == EAGAIN);
    for (;;) {
        long moved = syscall(SYS_futex, from, FUTEX_CMP_REQUEUE | flags, 0, 1, to, 0);
        if (moved == 1)
            return;
        assert(moved == 0);
        sched_yield();
    }
}

int main(void) {
    pthread_t a, b;
    assert(pthread_create(&a, NULL, park, (void*)1) == 0);
    move_one(&source, &first, FUTEX_PRIVATE_FLAG);
    assert(pthread_create(&b, NULL, park, (void*)2) == 0);
    move_one(&source, &second, FUTEX_PRIVATE_FLAG);
    assert(syscall(SYS_futex, &first, FUTEX_WAKE_BITSET_PRIVATE, 1, NULL, NULL, 2) == 0);
    assert(syscall(SYS_futex, &second, FUTEX_WAKE_BITSET_PRIVATE, 1, NULL, NULL, 1) == 0);
    int op = FUTEX_OP(FUTEX_OP_ADD, 7, FUTEX_OP_CMP_EQ, 0);
    assert(syscall(SYS_futex, &first, FUTEX_WAKE_OP_PRIVATE, 1, 1, &second, op) == 2);
    assert(second == 7);
    assert(pthread_join(a, NULL) == 0 && pthread_join(b, NULL) == 0);

    uint32_t* words = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    assert(words != MAP_FAILED);
    pid_t child = fork();
    assert(child >= 0);
    if (!child) {
        assert(syscall(SYS_futex, words, FUTEX_WAIT, 0, NULL, NULL, 0) == 0);
        _exit(0);
    }
    move_one(words, words + 1, 0);
    assert(syscall(SYS_futex, words + 1, FUTEX_WAKE_PRIVATE, 1, NULL, NULL, 0) == 0);
    assert(syscall(SYS_futex, words + 1, FUTEX_WAKE, 1, NULL, NULL, 0) == 1);
    int status;
    assert(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    assert(munmap(words, 4096) == 0);
    puts("native-futex-ok");
}
