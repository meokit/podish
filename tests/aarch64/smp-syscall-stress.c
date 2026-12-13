#define _GNU_SOURCE
#include <fcntl.h>
#include <limits.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <time.h>
#include <unistd.h>

enum { worker_count = 4, transfer_size = 256 };
static pthread_barrier_t ready;
static pthread_barrier_t start;

struct worker {
    int index;
    int fd;
    int duplicate;
    int identity;
    int iterations;
    int failed;
    uint64_t checksum;
};

static uint64_t nanoseconds(struct timespec time) {
    return (uint64_t)time.tv_sec * UINT64_C(1000000000) + (unsigned long)time.tv_nsec;
}

static void* run(void* data) {
    struct worker* worker = data;
    unsigned char sent[transfer_size], received[transfer_size];
    for (int index = 0; index < transfer_size; ++index)
        sent[index] = (unsigned char)(29 * worker->index + index);
    memset(received, 0, sizeof received);
    long tid = syscall(SYS_gettid);
    long pid = syscall(SYS_getpid);
    uint64_t previous = 0;

    pthread_barrier_wait(&ready);
    pthread_barrier_wait(&start);
    for (int count = 0; count < worker->iterations; ++count) {
        if (worker->identity) {
            if (syscall(SYS_gettid) != tid || syscall(SYS_getpid) != pid) {
                worker->failed = 1;
                break;
            }
            worker->checksum += worker->index + 1;
        } else if (worker->duplicate) {
            int cloexec = count & 1;
            int copy = cloexec ? fcntl(worker->fd, F_DUPFD_CLOEXEC, 0) : dup(worker->fd);
            unsigned char byte;
            if (copy < 0 || copy == worker->fd || fcntl(copy, F_GETFD) != (cloexec ? FD_CLOEXEC : 0) ||
                pread(copy, &byte, 1, 0) != 1 || byte != worker->index || close(copy) != 0) {
                worker->failed = 1;
                break;
            }
            worker->checksum += byte + 1;
        } else if (worker->fd >= 0) {
            if (syscall(SYS_pwrite64, worker->fd, sent, sizeof sent, 0) != sizeof sent ||
                syscall(SYS_pread64, worker->fd, received, sizeof received, 0) != sizeof received ||
                memcmp(sent, received, sizeof sent) != 0) {
                worker->failed = 1;
                break;
            }
            worker->checksum += 1 + received[0] + received[transfer_size - 1];
        } else {
            struct timespec now;
            if (syscall(SYS_gettid) != tid || syscall(SYS_sched_getscheduler, tid) != SCHED_OTHER ||
                syscall(SYS_clock_gettime, CLOCK_MONOTONIC, &now) != 0 || now.tv_nsec < 0 ||
                now.tv_nsec >= 1000000000L || nanoseconds(now) < previous) {
                worker->failed = 1;
                break;
            }
            previous = nanoseconds(now);
            worker->checksum += worker->index + 1;
        }
    }
    return NULL;
}

int main(int argc, char** argv) {
    if (argc != 3)
        return 2;
    int fd_mode = strcmp(argv[1], "fd") == 0;
    int duplicate = strcmp(argv[1], "dup") == 0;
    int identity = strcmp(argv[1], "identity") == 0;
    char* end_argument;
    long iterations = strtol(argv[2], &end_argument, 10);
    if ((!fd_mode && !duplicate && !identity && strcmp(argv[1], "clock") != 0) || *end_argument || iterations < 1 ||
        iterations >= INT_MAX)
        return 2;

    pthread_t threads[worker_count];
    struct worker workers[worker_count];
    if (pthread_barrier_init(&ready, NULL, worker_count + 1) != 0 ||
        pthread_barrier_init(&start, NULL, worker_count + 1) != 0)
        return 3;
    for (int index = 0; index < worker_count; ++index) {
        int fd = fd_mode || duplicate ? memfd_create("smp-syscall-stress", 0) : -1;
        if (fd_mode || duplicate) {
            char initial = (char)index;
            if (fd < 0 || pwrite(fd, &initial, sizeof initial, 0) != sizeof initial) {
                perror("prepare memfd");
                return 4;
            }
        }
        workers[index] = (struct worker){
            .index = index, .fd = fd, .duplicate = duplicate, .identity = identity, .iterations = (int)iterations};
        if (pthread_create(&threads[index], NULL, run, &workers[index]) != 0)
            return 5;
    }

    struct timespec begin, end;
    pthread_barrier_wait(&ready);
    if (clock_gettime(CLOCK_MONOTONIC, &begin) != 0)
        return 6;
    pthread_barrier_wait(&start);
    uint64_t checksum = 0;
    int failed = 0;
    for (int index = 0; index < worker_count; ++index) {
        if (pthread_join(threads[index], NULL) != 0)
            return 7;
        checksum += workers[index].checksum;
        failed |= workers[index].failed;
    }
    if (clock_gettime(CLOCK_MONOTONIC, &end) != 0)
        return 8;
    pthread_barrier_destroy(&start);
    pthread_barrier_destroy(&ready);
    for (int index = 0; index < worker_count; ++index)
        if (workers[index].fd >= 0)
            close(workers[index].fd);
    printf("syscall-%s=%llu time=%.6f\n", argv[1], (unsigned long long)checksum,
           (nanoseconds(end) - nanoseconds(begin)) / 1e9);
    return failed ? 9 : 0;
}
