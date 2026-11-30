#define _GNU_SOURCE
#include <inttypes.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

enum { worker_count = 4, page_size = 4096 };
struct worker {
    volatile uint32_t *region;
    uint32_t number;
    size_t pages;
    uint64_t checksum;
    int failed;
};

struct workload {
    pthread_barrier_t ready;
    pthread_barrier_t start;
    pthread_barrier_t touched;
    struct worker workers[worker_count];
};

static struct workload *workload;

static uint32_t marker(uint32_t thread, size_t index) {
    return (thread << 24) | (uint32_t)(index + 1);
}

static void *touch(void *data) {
    struct worker *worker = data;
    const size_t stride = page_size / sizeof(uint32_t);
    pthread_barrier_wait(&workload->ready);
    pthread_barrier_wait(&workload->start);
    for (size_t index = 0; index < worker->pages; ++index)
        worker->region[index * stride] = marker(worker->number, index);
    pthread_barrier_wait(&workload->touched);

    for (size_t index = 0; index < worker->pages; ++index) {
        uint32_t value = worker->region[index * stride];
        if (value != marker(worker->number, index) || worker->region[index * stride + stride - 1] != 0)
            worker->failed = 1;
        worker->checksum += value;
    }
    return NULL;
}

static uint64_t nanoseconds(struct timespec stamp) {
    return (uint64_t)stamp.tv_sec * UINT64_C(1000000000) + (uint64_t)stamp.tv_nsec;
}

int main(int argc, char **argv) {
    int processes = argc == 3 && strcmp(argv[2], "--processes") == 0;
    if ((argc != 2 && !processes) || sysconf(_SC_PAGESIZE) != page_size) return 2;
    char *end_argument;
    unsigned long pages = strtoul(argv[1], &end_argument, 10);
    if (*end_argument || !pages || pages >= (1UL << 24)) return 2;
    size_t bytes = pages * page_size;
    struct workload local = {0};
    pthread_barrierattr_t attributes;
    workload = &local;
    if (processes) {
        workload = mmap(NULL, sizeof *workload, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
        if (workload == MAP_FAILED) { perror("mmap"); return 3; }
        if (pthread_barrierattr_init(&attributes) != 0 ||
            pthread_barrierattr_setpshared(&attributes, PTHREAD_PROCESS_SHARED) != 0)
            return 3;
    }
    pthread_barrierattr_t *barrier_attributes = processes ? &attributes : NULL;
    if (pthread_barrier_init(&workload->ready, barrier_attributes, worker_count + 1) != 0 ||
        pthread_barrier_init(&workload->start, barrier_attributes, worker_count + 1) != 0 ||
        pthread_barrier_init(&workload->touched, barrier_attributes, worker_count + 1) != 0)
        return 3;

    pid_t children[worker_count];
    pthread_t threads[worker_count];
    for (uint32_t index = 0; index < worker_count; ++index) {
        void *region = mmap(NULL, bytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        if (region == MAP_FAILED) { perror("mmap"); return 4; }
        struct worker *worker = &workload->workers[index];
        *worker = (struct worker){.region = region, .number = index + 1, .pages = pages};
        if (processes) {
            children[index] = fork();
            if (children[index] < 0) { perror("fork"); return 5; }
            if (children[index] == 0) {
                touch(worker);
                _exit(0);
            }
        } else if (pthread_create(&threads[index], NULL, touch, worker) != 0) return 5;
    }

    struct timespec begin, end;
    pthread_barrier_wait(&workload->ready);
    if (clock_gettime(CLOCK_MONOTONIC, &begin) != 0) return 6;
    pthread_barrier_wait(&workload->start);
    pthread_barrier_wait(&workload->touched);
    if (clock_gettime(CLOCK_MONOTONIC, &end) != 0) return 6;

    uint64_t checksum = 0;
    int failed = 0;
    for (int index = 0; index < worker_count; ++index) {
        if (processes) {
            int status;
            if (waitpid(children[index], &status, 0) != children[index] || !WIFEXITED(status) || WEXITSTATUS(status))
                return 7;
        } else if (pthread_join(threads[index], NULL) != 0) return 7;
        const struct worker *worker = &workload->workers[index];
        checksum += worker->checksum;
        failed |= worker->failed;
        if (munmap((void *)worker->region, bytes) != 0) return 8;
    }
    if (processes && munmap(workload, sizeof *workload) != 0) return 8;
    printf("first-touch pages=%lu bytes=%zu checksum=%" PRIu64 " time=%.6f\n",
           pages * worker_count, bytes * worker_count, checksum, (nanoseconds(end) - nanoseconds(begin)) / 1e9);
    return failed ? 9 : 0;
}
