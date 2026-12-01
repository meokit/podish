#define _GNU_SOURCE
#include <inttypes.h>
#include <link.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/auxv.h>
#include <sys/time.h>
#include <ucontext.h>
#include <unistd.h>

enum { MaxSamples = 32768 };
static volatile sig_atomic_t count;
static volatile sig_atomic_t dropped;
static volatile uintptr_t pc[MaxSamples];
static volatile uintptr_t lr[MaxSamples];
static int enabled;
static int timer_kind;

static void record_pc(int signo, siginfo_t* info, void* context) {
    (void)signo;
    (void)info;
    sig_atomic_t index = count;
    if (index == MaxSamples) {
        ++dropped;
        return;
    }
    const ucontext_t* state = context;
#if defined(__aarch64__)
    pc[index] = state->uc_mcontext.pc;
    lr[index] = state->uc_mcontext.regs[30];
#elif defined(__x86_64__)
    pc[index] = state->uc_mcontext.gregs[REG_RIP];
    lr[index] = 0;
#else
#error unsupported profiler architecture
#endif
    count = index + 1;
}

static void fail(const char* message) {
    perror(message);
    _exit(101);
}

static int record_image(struct dl_phdr_info* info, size_t size, void* output) {
    (void)size;
    const char* name = *info->dlpi_name ? info->dlpi_name : "/usr/bin/perl";
    for (ElfW(Half) i = 0; i < info->dlpi_phnum; ++i) {
        const ElfW(Phdr)* header = &info->dlpi_phdr[i];
        if (header->p_type == PT_LOAD && (header->p_flags & PF_X)) {
            fprintf(output, "%" PRIxPTR " %" PRIxPTR " %" PRIxPTR " %s\n",
                    (uintptr_t)(info->dlpi_addr + header->p_vaddr), (uintptr_t)header->p_memsz,
                    (uintptr_t)header->p_vaddr, name);
        }
    }
    return 0;
}

__attribute__((constructor)) static void start_sampler(void) {
    const char* interval = getenv("PERL_PC_INTERVAL_US");
    if (!interval)
        return;
    char* end;
    long usec = strtol(interval, &end, 10);
    if (!*interval || *end || usec < 1000 || usec > 1000000)
        _exit(102);
    timer_kind = getenv("PERL_PC_CPU_TIMER") ? ITIMER_PROF : ITIMER_REAL;
    int signo = timer_kind == ITIMER_PROF ? SIGPROF : SIGALRM;
    struct sigaction action = {0};
    sigemptyset(&action.sa_mask);
    action.sa_sigaction = record_pc;
    action.sa_flags = SA_SIGINFO | SA_RESTART;
    if (sigaction(signo, &action, NULL))
        fail("sigaction");
    struct timeval tick = {.tv_sec = usec / 1000000, .tv_usec = usec % 1000000};
    struct itimerval timer = {.it_interval = tick, .it_value = tick};
    if (setitimer(timer_kind, &timer, NULL))
        fail("setitimer");
    enabled = 1;
}

__attribute__((destructor)) static void finish_sampler(void) {
    if (!enabled)
        return;
    struct itimerval stopped = {0};
    if (setitimer(timer_kind, &stopped, NULL))
        fail("stop setitimer");
    char path[96];
    snprintf(path, sizeof(path), ".perl-native-profile/%ld.pcs", (long)getpid());
    FILE* output = fopen(path, "w");
    if (!output)
        fail(path);
    fprintf(output, "samples %d dropped %d\n", count, dropped);
    for (sig_atomic_t i = 0; i < count; ++i)
        fprintf(output, "%" PRIxPTR " %" PRIxPTR "\n", pc[i], lr[i]);
    fprintf(output, "auxv %lx %lx\n", getauxval(AT_HWCAP), getauxval(AT_HWCAP2));
    fputs("images\n", output);
    dl_iterate_phdr(record_image, output);

    FILE* maps = fopen("/proc/self/maps", "r");
    if (!maps)
        fail("/proc/self/maps");
    fputs("maps\n", output);
    char line[4096];
    while (fgets(line, sizeof(line), maps))
        fputs(line, output);
    if (ferror(maps) || fclose(maps) || fclose(output))
        fail("write samples");
}
