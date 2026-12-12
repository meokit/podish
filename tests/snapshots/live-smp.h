// Keep active workers across the checkpoint while another process is parked.
enum { smp_workers = 3, smp_test_max_cpus = 4 };

static const char smp_online[] = "/sys/devices/system/cpu/online";
static const char smp_cpu3[] = "/sys/devices/system/cpu/cpu3/topology/core_id";

struct smp_state {
    unsigned phase, waiter_ready, futex_word;
    unsigned source_cpus, restored_cpus;
    unsigned restored_limit;
    unsigned finished_workers;
    word worker_counts[smp_workers];
    word total;
};

static __attribute__((used, noreturn)) void run_smp_worker(struct smp_state* state, unsigned worker) {
    word local = 0;
    for (;;) {
        unsigned phase = __atomic_load_n(&state->phase, __ATOMIC_ACQUIRE);
        if (phase == 2)
            break;
        unsigned cpu = smp_test_max_cpus;
        unsigned limit = phase == 0 ? smp_test_max_cpus : state->restored_limit;
        if (SYS(nr_getcpu, &cpu, 0, 0) != 0 || cpu >= limit)
            finish(191);
        unsigned* observed_cpus = phase == 0 ? &state->source_cpus : &state->restored_cpus;
        __atomic_fetch_or(observed_cpus, 1U << cpu, __ATOMIC_RELAXED);
        for (unsigned i = 0; i < 1024; ++i) {
            __atomic_fetch_add(&state->total, 1, __ATOMIC_RELAXED);
            ++local;
        }
        __atomic_store_n(&state->worker_counts[worker], local, __ATOMIC_RELEASE);
    }
    if (local == 0 || local != __atomic_load_n(&state->worker_counts[worker], __ATOMIC_ACQUIRE))
        finish(192);
    __atomic_fetch_or(&state->finished_workers, 1U << worker, __ATOMIC_RELEASE);
    finish(43);
}

#if defined(__i386__)
// The i386 cohort can run threads sharing one address space. On the child
// path int 0x80 has already switched to the supplied stack and its arguments.
extern long clone_smp_worker(word* stack);
__asm__(".global clone_smp_worker\n"
        "clone_smp_worker:\n"
        "push %ebx\npush %esi\npush %edi\npush %ebp\n"
        "mov 20(%esp), %ecx\n"
        "mov $0x10f00, %ebx\n" // CLONE_THREAD | CLONE_SIGHAND | CLONE_FILES | CLONE_FS | CLONE_VM
        "xor %edx, %edx\nxor %esi, %esi\nxor %edi, %edi\nxor %ebp, %ebp\n"
        "mov $120, %eax\nint $0x80\n"
        "test %eax, %eax\njz 1f\n"
        "pop %ebp\npop %edi\npop %esi\npop %ebx\nret\n"
        "1: call run_smp_worker\nud2\n");
#endif

static void wait_for_smp_progress(struct smp_state* state, const word* previous, const unsigned* observed_cpus,
                                  unsigned cpu_count) {
    const word delay[2] = {0, 1000000};
    for (;;) {
        unsigned observed = __atomic_load_n(observed_cpus, __ATOMIC_RELAXED);
        int progressed = cpu_count == 1 ? observed == 1U : (observed & ~1U) != 0;
        for (unsigned worker = 0; worker < smp_workers; ++worker) {
            if (__atomic_load_n(&state->worker_counts[worker], __ATOMIC_ACQUIRE) <= previous[worker])
                progressed = 0;
        }
        if (progressed)
            return;
        if (SYS(nr_nanosleep, delay, 0, 0) != 0)
            finish(193);
    }
}

static int smp_matches_topology(unsigned cpu_count) {
    word affinity = 0;
    if (SYS(nr_sched_getaffinity, 0, sizeof(affinity), &affinity) != sizeof(affinity) ||
        affinity != (1UL << cpu_count) - 1)
        return 0;
#if defined(__i386__)
    unsigned leaf = 1, topology;
    __asm__ volatile("cpuid" : "+a"(leaf), "=b"(topology) : : "ecx", "edx");
    unsigned logical_cpus = (topology >> 16) & 0xff;
    if ((logical_cpus ? logical_cpus : 1) != cpu_count)
        return 0;
#endif
    long proc = OPEN("/proc/cpuinfo", 0);
    if (proc < 0)
        return 0;
    char info[4096];
    long size = SYS(nr_read, proc, info, sizeof(info));
    unsigned processors = 0;
    const char field[] = "processor";
    for (long offset = 0; offset + (long)sizeof(field) <= size; ++offset) {
        if (offset != 0 && info[offset - 1] != '\n')
            continue;
        unsigned letter = 0;
        while (letter < sizeof(field) - 1 && info[offset + letter] == field[letter])
            ++letter;
        if (letter == sizeof(field) - 1)
            ++processors;
    }
    return SYS(nr_close, proc, 0, 0) == 0 && processors == cpu_count;
}

static int smp_read_online(long fd, unsigned cpu_count) {
    char text[4];
    long size = SYS(nr_read, fd, text, sizeof(text));
    if (cpu_count == 1)
        return size == 2 && text[0] == '0' && text[1] == '\n';
    return size == 4 && text[0] == '0' && text[1] == '-' && text[2] == (char)('0' + cpu_count - 1) && text[3] == '\n';
}

static __attribute__((noreturn)) void checkpoint_smp(int guest_trigger, unsigned source_cpus, unsigned restored_cpus) {
    if (!smp_matches_topology(source_cpus))
        finish(190);
    long online = OPEN(smp_online, 0);
    long cpu3 = OPEN(smp_cpu3, 0);
    if (online < 0 || !smp_read_online(online, source_cpus) || SYS(nr_lseek, online, 1, 0) != 1 ||
        (source_cpus == 4 ? cpu3 < 0 : cpu3 != -2))
        finish(205);
    long fd = SYS(nr_memfd_create, "checkpoint-smp", 0, 0);
    if (fd < 0 || SYS(nr_ftruncate, fd, 4096, 0) != 0)
        finish(194);
    word address = call(nr_mmap, 0, 4096, 3, 1, fd, 0);
    if (address >= (word)-4095)
        finish(195);
    struct smp_state* state = (struct smp_state*)address;

#if defined(__i386__)
    const unsigned stack_size = 16384;
    word stacks = call(nr_mmap, 0, smp_workers * stack_size, 3, 0x22, (word)-1, 0);
    if (stacks >= (word)-4095)
        finish(196);
    for (unsigned worker = 0; worker < smp_workers; ++worker) {
        word* stack = (word*)(stacks + (worker + 1) * stack_size) - 4;
        stack[0] = (word)state;
        stack[1] = worker;
        if (clone_smp_worker(stack) <= 0)
            finish(196);
    }
#else
    long workers[smp_workers];
    for (unsigned worker = 0; worker < smp_workers; ++worker) {
        workers[worker] = call(nr_clone, 17, 0, 0, 0, 0, 0);
        if (workers[worker] < 0)
            finish(196);
        if (workers[worker] == 0)
            run_smp_worker(state, worker);
    }
#endif
    long waiter = call(nr_clone, 17, 0, 0, 0, 0, 0);
    if (waiter < 0)
        finish(197);
    if (waiter == 0) {
        __atomic_store_n(&state->waiter_ready, 1, __ATOMIC_RELEASE);
        if (call(nr_futex, (word)&state->futex_word, 0, 0, 0, 0, 0) != 0 ||
            __atomic_load_n(&state->futex_word, __ATOMIC_ACQUIRE) != 1)
            finish(198);
        finish(44);
    }

    const word delay[2] = {0, 1000000};
    while (!__atomic_load_n(&state->waiter_ready, __ATOMIC_ACQUIRE)) {
        if (SYS(nr_nanosleep, delay, 0, 0) != 0)
            finish(199);
    }
    const word empty[smp_workers] = {0};
    wait_for_smp_progress(state, empty, &state->source_cpus, source_cpus);
    mark_ready();
    if (guest_trigger) {
        long control = OPEN("/sys/podish/checkpoint", 2);
        if (control < 0 || SYS(nr_write, control, "1\n", 2) != 2 || SYS(nr_close, control, 0, 0) != 0)
            finish(200);
    }
    wait_for_restore();
    if (!smp_matches_topology(restored_cpus))
        finish(206);
    long fresh_online = OPEN(smp_online, 0);
    if (SYS(nr_lseek, online, 0, 1) != 1 || SYS(nr_lseek, online, 0, 0) != 0 ||
        !smp_read_online(online, restored_cpus) || fresh_online < 0 || !smp_read_online(fresh_online, restored_cpus))
        finish(207);
    long fresh_cpu3 = OPEN(smp_cpu3, 0);
    char core_id;
    if (restored_cpus == 4 ? fresh_cpu3 < 0 || SYS(nr_read, fresh_cpu3, &core_id, 1) != 1 || core_id != '3'
                           : fresh_cpu3 != -2 || (cpu3 >= 0 && SYS(nr_read, cpu3, &core_id, 1) != -5))
        finish(208);

    word before[smp_workers];
    for (unsigned worker = 0; worker < smp_workers; ++worker)
        before[worker] = __atomic_load_n(&state->worker_counts[worker], __ATOMIC_ACQUIRE);
    state->restored_limit = restored_cpus;
    __atomic_store_n(&state->phase, 1, __ATOMIC_RELEASE);
    wait_for_smp_progress(state, before, &state->restored_cpus, restored_cpus);
    __atomic_store_n(&state->phase, 2, __ATOMIC_RELEASE);
    __atomic_store_n(&state->futex_word, 1, __ATOMIC_RELEASE);
    if (call(nr_futex, (word)&state->futex_word, 1, 1, 0, 0, 0) != 1)
        finish(201);
    int status = -1;
    if (SYS(nr_wait4, waiter, &status, 0) != waiter || status != (44 << 8))
        finish(202);
#if defined(__i386__)
    while (__atomic_load_n(&state->finished_workers, __ATOMIC_ACQUIRE) != (1U << smp_workers) - 1)
        if (SYS(nr_nanosleep, delay, 0, 0) != 0)
            finish(203);
#endif
    word combined = 0;
    for (unsigned worker = 0; worker < smp_workers; ++worker) {
#if !defined(__i386__)
        if (SYS(nr_wait4, workers[worker], &status, 0) != workers[worker] || status != (43 << 8))
            finish(203);
#endif
        combined += state->worker_counts[worker];
    }
    if (combined != __atomic_load_n(&state->total, __ATOMIC_RELAXED))
        finish(204);
    finish(42);
}
