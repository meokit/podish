// Browser AArch64 SMP live-checkpoint guest. No libc, no sleeps: CPU workers
// publish causal progress into a shared memfd while the main and waiter tasks
// park on futexes and a reporter emits progress from the same shared state.

typedef unsigned long word;
typedef unsigned long long u64;

enum {
    nr_openat = 56,
    nr_close = 57,
    nr_read = 63,
    nr_write = 64,
    nr_exit = 93,
    nr_ftruncate = 46,
    nr_clone = 220,
    nr_wait4 = 260,
    nr_memfd_create = 279,
    nr_futex = 98,
    nr_mmap = 222,
    nr_sched_getaffinity = 123
};

__asm__(".global _start\n_start:\nbl guest_main\nmov x0, #0\nmov x8, #93\nsvc #0\n");

static inline long call(long nr, word a, word b, word c, word d, word e, word f) {
    register word x0 __asm__("x0") = a;
    register word x1 __asm__("x1") = b;
    register word x2 __asm__("x2") = c;
    register word x3 __asm__("x3") = d;
    register word x4 __asm__("x4") = e;
    register word x5 __asm__("x5") = f;
    register long x8 __asm__("x8") = nr;
    __asm__ volatile("svc #0" : "+r"(x0) : "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5), "r"(x8) : "memory", "cc");
    return (long)x0;
}

#define SYS(nr, a, b, c) call(nr, (word)(a), (word)(b), (word)(c), 0, 0, 0)
#define OPEN(path, flags) call(nr_openat, (word) - 100, (word)(path), (flags), 0600, 0, 0)

#define FNV_PRIME 1099511628211ULL
#define TOTAL_OPS (1ULL << 30)
#define MAX_WORKERS 4
#define CHUNK 256

struct shared_state {
    unsigned started_mask;
    unsigned waiter_ready;
    unsigned waiter_after;
    unsigned done_mask;
    unsigned done_word;
    unsigned waiter_word;
    unsigned phase_done;
    unsigned cpus;
    u64 target;
    u64 total;
    u64 progress;
    u64 report_step;
    u64 counts[MAX_WORKERS];
    u64 hashes[MAX_WORKERS];
};

static char output[512];
static unsigned output_length;
static char cpuinfo[8192];

static void write_all(const char* data, word length) {
    word offset = 0;
    while (offset < length) {
        long result = SYS(nr_write, 1, data + offset, length - offset);
        if (result <= 0)
            break;
        offset += (word)result;
    }
}

static void out_char(char value) {
    if (output_length < sizeof(output))
        output[output_length++] = value;
}

static void out_text(const char* text) {
    while (*text)
        out_char(*text++);
}

static void out_u64(u64 value) {
    char digits[24];
    unsigned count = 0;
    if (value == 0) {
        out_char('0');
        return;
    }
    while (value) {
        digits[count++] = (char)('0' + value % 10);
        value /= 10;
    }
    while (count)
        out_char(digits[--count]);
}

static void out_hex(u64 value) {
    static const char hex[] = "0123456789abcdef";
    out_text("0x");
    for (int shift = 60; shift >= 0; shift -= 4)
        out_char(hex[(value >> shift) & 15]);
}

static void out_flush(void) {
    write_all(output, output_length);
    output_length = 0;
}

static __attribute__((noreturn)) void exit_now(long status) {
    SYS(nr_exit, status, 0, 0);
    __builtin_trap();
}

static __attribute__((noreturn)) void fail(long status) {
    output_length = 0;
    out_text("SMP_LIVE_FAIL code=");
    out_u64((u64)status);
    out_char('\n');
    out_flush();
    exit_now(status);
}

static u64 seed_for(unsigned worker) {
    return 0xCBF29CE484222325ULL ^ ((u64)(worker + 1) * 0x9E3779B97F4A7C15ULL);
}

struct power_sum {
    u64 power;
    u64 geometric;
    u64 weighted;
};

// Computes (P^n, sum_{k=0}^{n-1} P^k, sum_{k=0}^{n-1} k P^k) modulo 2^64.
static struct power_sum compute_power_sum(u64 n) {
    u64 result_power = 1;
    u64 result_geometric = 0;
    u64 result_weighted = 0;
    u64 result_length = 0;
    u64 block_power = FNV_PRIME;
    u64 block_geometric = 1;
    u64 block_weighted = 0;
    u64 block_length = 1;
    while (n) {
        if (n & 1) {
            result_weighted += result_power * (block_weighted + result_length * block_geometric);
            result_geometric += result_power * block_geometric;
            result_power *= block_power;
            result_length += block_length;
        }
        u64 next_power = block_power * block_power;
        u64 next_geometric = block_geometric + block_power * block_geometric;
        u64 next_weighted = block_weighted + block_power * (block_weighted + block_length * block_geometric);
        block_power = next_power;
        block_geometric = next_geometric;
        block_weighted = next_weighted;
        block_length <<= 1;
        n >>= 1;
    }
    struct power_sum result = {result_power, result_geometric, result_weighted};
    return result;
}

// Recurrence h(0) = seed; h(i) = h(i-1) * FNV_PRIME + i (mod 2^64).
static u64 expected_hash(u64 seed, u64 count) {
    struct power_sum values = compute_power_sum(count);
    return seed * values.power + count * values.geometric - values.weighted;
}

static int cpu_count(void) {
    word affinity = 0;
    if (SYS(nr_sched_getaffinity, 0, sizeof(affinity), &affinity) != (long)sizeof(affinity) || affinity == 0)
        return -1;
    word remaining = affinity;
    unsigned count = 0;
    while (remaining) {
        count += (unsigned)(remaining & 1);
        remaining >>= 1;
    }
    word expected_mask = ((word)1 << count) - 1;
    if (affinity != expected_mask || count == 0 || count > MAX_WORKERS)
        return -1;
    long descriptor = OPEN("/proc/cpuinfo", 0);
    if (descriptor < 0)
        return -2;
    long size = SYS(nr_read, descriptor, cpuinfo, sizeof(cpuinfo));
    SYS(nr_close, descriptor, 0, 0);
    if (size <= 0 || size >= (long)sizeof(cpuinfo))
        return -2;
    unsigned processors = 0;
    static const char field[] = "processor";
    for (long offset = 0; offset + (long)sizeof(field) - 1 <= size; ++offset) {
        if (offset != 0 && cpuinfo[offset - 1] != '\n')
            continue;
        unsigned letter = 0;
        while (letter < sizeof(field) - 1 && cpuinfo[offset + letter] == field[letter])
            ++letter;
        if (letter == sizeof(field) - 1)
            ++processors;
    }
    if (processors != count)
        return -3;
    return (int)count;
}

static __attribute__((noreturn)) void run_worker(struct shared_state* state, unsigned worker) {
    __atomic_fetch_or(&state->started_mask, 1U << worker, __ATOMIC_RELEASE);
    u64 target = state->target;
    u64 count = 0;
    u64 hash = seed_for(worker);
    while (count < target) {
        u64 chunk = target - count;
        if (chunk > CHUNK)
            chunk = CHUNK;
        for (u64 index = 0; index < chunk; ++index) {
            ++count;
            hash = hash * FNV_PRIME + count;
        }
        __atomic_store_n(&state->counts[worker], count, __ATOMIC_RELEASE);
        __atomic_store_n(&state->hashes[worker], hash, __ATOMIC_RELEASE);
        __atomic_fetch_add(&state->progress, chunk, __ATOMIC_RELAXED);
    }
    unsigned bit = 1U << worker;
    unsigned old = __atomic_fetch_or(&state->done_mask, bit, __ATOMIC_ACQ_REL);
    if ((old | bit) == ((1U << state->cpus) - 1U)) {
        __atomic_store_n(&state->done_word, 1U, __ATOMIC_RELEASE);
        call(nr_futex, (word)&state->done_word, 1, 1, 0, 0, 0);
    }
    exit_now(43);
}

static __attribute__((noreturn)) void run_waiter(struct shared_state* state) {
    __atomic_store_n(&state->waiter_ready, 1U, __ATOMIC_RELEASE);
    while (!__atomic_load_n(&state->waiter_word, __ATOMIC_ACQUIRE)) {
        long result = call(nr_futex, (word)&state->waiter_word, 0, 0, 0, 0, 0);
        if (result == 0)
            break;
        if (result == -11) {
            if (__atomic_load_n(&state->waiter_word, __ATOMIC_ACQUIRE))
                break;
            continue;
        }
        if (result == -4)
            continue;
        fail(198);
    }
    if (__atomic_load_n(&state->waiter_word, __ATOMIC_ACQUIRE) != 1U)
        fail(198);
    __atomic_store_n(&state->waiter_after, 1U, __ATOMIC_RELEASE);
    exit_now(44);
}

static __attribute__((noreturn)) void run_reporter(struct shared_state* state) {
    u64 next = state->report_step;
    for (;;) {
        if (__atomic_load_n(&state->phase_done, __ATOMIC_ACQUIRE))
            break;
        u64 progress = __atomic_load_n(&state->progress, __ATOMIC_ACQUIRE);
        while (progress >= next) {
            output_length = 0;
            out_text("SMP_LIVE_PROGRESS progress=");
            out_u64(progress);
            out_text(" total=");
            out_u64(state->total);
            out_char('\n');
            out_flush();
            next += state->report_step;
        }
    }
    exit_now(43);
}

static __attribute__((used, noreturn)) void guest_main(void) {
    int cpus = cpu_count();
    if (cpus < 1 || cpus > MAX_WORKERS)
        fail(190);
    unsigned workers = (unsigned)cpus;
    u64 target = TOTAL_OPS / workers;
    u64 total = target * workers;
    if (target == 0 || total != TOTAL_OPS)
        fail(191);
    long memory_fd = SYS(nr_memfd_create, "browser-smp-live", 0, 0);
    if (memory_fd < 0 || SYS(nr_ftruncate, memory_fd, 4096, 0) != 0)
        fail(192);
    word address = call(nr_mmap, 0, 4096, 3, 1, memory_fd, 0);
    if (address >= (word)-4095)
        fail(193);
    struct shared_state* state = (struct shared_state*)address;
    state->cpus = workers;
    state->target = target;
    state->total = total;
    state->report_step = total / 8;
    if (state->report_step == 0)
        state->report_step = 1;

    long workers_pid[MAX_WORKERS];
    for (unsigned worker = 0; worker < workers; ++worker) {
        long pid = call(nr_clone, 17, 0, 0, 0, 0, 0);
        if (pid < 0)
            fail(194);
        if (pid == 0)
            run_worker(state, worker);
        workers_pid[worker] = pid;
    }
    long waiter = call(nr_clone, 17, 0, 0, 0, 0, 0);
    if (waiter < 0)
        fail(195);
    if (waiter == 0)
        run_waiter(state);
    long reporter = call(nr_clone, 17, 0, 0, 0, 0, 0);
    if (reporter < 0)
        fail(196);
    if (reporter == 0)
        run_reporter(state);

    unsigned all_workers = (1U << workers) - 1U;
    for (;;) {
        unsigned started = __atomic_load_n(&state->started_mask, __ATOMIC_ACQUIRE);
        unsigned waiter_ready = __atomic_load_n(&state->waiter_ready, __ATOMIC_ACQUIRE);
        u64 progress = __atomic_load_n(&state->progress, __ATOMIC_ACQUIRE);
        if (started == all_workers && waiter_ready != 0 && progress != 0)
            break;
    }
    u64 ready_progress = __atomic_load_n(&state->progress, __ATOMIC_ACQUIRE);
    output_length = 0;
    out_text("BROWSER_CHECKPOINT_READY SMP_LIVE_READY vcpus=");
    out_u64(workers);
    out_text(" workers=");
    out_u64(workers);
    out_text(" target=");
    out_u64(target);
    out_text(" progress=");
    out_u64(ready_progress);
    out_char('\n');
    out_flush();

    while (!__atomic_load_n(&state->done_word, __ATOMIC_ACQUIRE)) {
        long result = call(nr_futex, (word)&state->done_word, 0, 0, 0, 0, 0);
        if (result == 0)
            break;
        if (result == -11) {
            if (__atomic_load_n(&state->done_word, __ATOMIC_ACQUIRE))
                break;
            continue;
        }
        if (result == -4)
            continue;
        fail(197);
    }

    __atomic_store_n(&state->phase_done, 1U, __ATOMIC_RELEASE);
    __atomic_store_n(&state->waiter_word, 1U, __ATOMIC_RELEASE);
    call(nr_futex, (word)&state->waiter_word, 1, 1, 0, 0, 0);

    int status = -1;
    if (SYS(nr_wait4, reporter, &status, 0) != reporter || status != (43 << 8))
        fail(198);
    for (unsigned worker = 0; worker < workers; ++worker) {
        if (SYS(nr_wait4, workers_pid[worker], &status, 0) != workers_pid[worker] || status != (43 << 8))
            fail(199);
    }
    if (SYS(nr_wait4, waiter, &status, 0) != waiter || status != (44 << 8))
        fail(200);
    if (__atomic_load_n(&state->waiter_after, __ATOMIC_ACQUIRE) != 1U ||
        __atomic_load_n(&state->done_mask, __ATOMIC_ACQUIRE) != all_workers)
        fail(201);
    u64 progress = __atomic_load_n(&state->progress, __ATOMIC_ACQUIRE);
    if (progress != total)
        fail(202);
    u64 combined = 0;
    for (unsigned worker = 0; worker < workers; ++worker) {
        u64 count = __atomic_load_n(&state->counts[worker], __ATOMIC_ACQUIRE);
        u64 hash = __atomic_load_n(&state->hashes[worker], __ATOMIC_ACQUIRE);
        if (count != target || hash != expected_hash(seed_for(worker), target))
            fail(203);
        combined = combined * FNV_PRIME + hash + (u64)(worker + 1);
    }

    output_length = 0;
    out_text("SMP_LIVE_FINAL vcpus=");
    out_u64(workers);
    out_text(" workers=");
    out_u64(workers);
    out_text(" target=");
    out_u64(target);
    out_text(" progress=");
    out_u64(progress);
    out_text(" checksum=");
    out_hex(combined);
    out_text(" waiter=");
    out_u64(__atomic_load_n(&state->waiter_after, __ATOMIC_ACQUIRE));
    out_char('\n');
    out_text("guest resumed\n");
    out_flush();
    exit_now(42);
}
