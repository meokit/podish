#define _GNU_SOURCE
#include <errno.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <pthread.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <unistd.h>

enum { Threads = 8, Iterations = 32, Page = 4096, Fifth = 4 * Page };
static unsigned char data[Fifth + 1] = {[0] = 0x35, [Fifth] = 0x6a};
static _Alignas(Page) unsigned char output[Threads][Page];
static int fd;
static long uid;
static pthread_barrier_t gate;

static void check(int ok, int line) {
    if (!ok) {
        fprintf(stderr, "service profile check failed at line %d (errno=%d)\n", line, errno);
        _Exit(1);
    }
}
#define CHECK(expr) check((expr), __LINE__)

static void* worker(void* arg) {
    unsigned char* dst = arg;
    pthread_barrier_wait(&gate);
    for (int i = 0; i < Iterations; ++i) {
        CHECK(syscall(SYS_getuid) == uid);
        // The destination is outside the granted stack page. The second
        // read also needs a source page beyond the four-page window.
        dst[0] = dst[1] = dst[2] = 0xff;
        CHECK(syscall(SYS_pread64, fd, dst, 1, 0) == 1 && dst[0] == data[0]);
        CHECK(syscall(SYS_pread64, fd, dst + 1, 2, Fifth) == 1);
        CHECK(dst[1] == data[Fifth] && dst[2] == 0xff);
        CHECK(syscall(SYS_lseek, fd, 1, SEEK_CUR) > 0);
    }

    // Deny a normally direct syscall, leaving pthread teardown unaffected.
    struct sock_filter filter[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_getuid, 0, 1),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | EPERM),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),
    };
    struct sock_fprog program = {sizeof filter / sizeof *filter, filter};
    CHECK(syscall(SYS_seccomp, SECCOMP_SET_MODE_FILTER, 0, &program) == 0);
    pthread_barrier_wait(&gate);
    for (int i = 0; i < Iterations; ++i)
        CHECK(syscall(SYS_getuid) == -1 && errno == EPERM);
    return NULL;
}

int main(void) {
    CHECK(prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) == 0);
    uid = syscall(SYS_getuid);
    CHECK(uid >= 0);
    fd = memfd_create("service-profile", 0);
    CHECK(fd >= 0 && write(fd, data, sizeof data) == sizeof data);
    CHECK(syscall(SYS_lseek, fd, 0, SEEK_SET) == 0);
    CHECK(pthread_barrier_init(&gate, NULL, Threads) == 0);
    pthread_t workers[Threads];
    for (int i = 0; i < Threads; ++i)
        CHECK(pthread_create(&workers[i], NULL, worker, output[i]) == 0);
    for (int i = 0; i < Threads; ++i)
        CHECK(pthread_join(workers[i], NULL) == 0);

    // Exact offset detects accidentally replayed owner services. The
    // initial and final seeks are guaranteed to run with no guest peers.
    long steps = syscall(SYS_lseek, fd, 0, SEEK_CUR);
    CHECK(steps == Threads * Iterations);
    CHECK(close(fd) == 0);
    printf("rust-service-profile-ok cpus=%ld steps=%ld\n", sysconf(_SC_NPROCESSORS_ONLN), steps);
    return 0;
}
