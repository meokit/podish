// Freestanding Linux ELF probe for the CLI checkpoint/restore acceptance test.
typedef unsigned long word;
typedef unsigned long long u64;

#if defined(__aarch64__)
enum {
    nr_openat = 56,
    nr_close = 57,
    nr_read = 63,
    nr_write = 64,
    nr_exit = 93,
    nr_unlinkat = 35,
    nr_ioctl = 29,
    nr_brk = 214,
    nr_mmap = 222,
    nr_mprotect = 226,
    nr_sigaction = 134,
    nr_fcntl = 25,
    nr_pipe = 59,
    nr_chdir = 49,
    nr_getcwd = 17,
    nr_sigprocmask = 135,
    nr_sigpending = 136,
    nr_kill = 129,
    nr_getpid = 172,
    nr_setuid = 146,
    nr_epoll_create1 = 20,
    nr_epoll_ctl = 21,
    nr_epoll_pwait = 22,
    nr_socket = 198,
    nr_eventfd2 = 19,
    nr_timerfd_create = 85,
    nr_timerfd_settime = 86,
    nr_clock_gettime = 113,
    guest_o_direct = 0x10000,
    nr_socketpair = 199,
    nr_shutdown = 210,
    nr_clone = 220,
    nr_wait4 = 260,
    nr_waitid = 95,
    nr_lseek = 62,
    nr_prctl = 167,
    nr_execve = 221,
    nr_mkdirat = 34,
    nr_renameat = 38,
    nr_memfd_create = 279,
    nr_ftruncate = 46,
    nr_nanosleep = 101,
    nr_futex = 98,
    nr_getcpu = 168,
    nr_sched_getaffinity = 123
};
__asm__(".global _start\n_start:\nmov x0, sp\nbl guest_main\nbrk #0\n");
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
#elif defined(__i386__)
enum {
    nr_openat = 295,
    nr_close = 6,
    nr_read = 3,
    nr_write = 4,
    nr_exit = 1,
    nr_unlinkat = 301,
    nr_ioctl = 54,
    nr_brk = 45,
    nr_mmap = 192,
    nr_mprotect = 125,
    nr_sigaction = 174,
    nr_fcntl = 55,
    nr_pipe = 331,
    nr_chdir = 12,
    nr_getcwd = 183,
    nr_sigprocmask = 175,
    nr_sigpending = 176,
    nr_kill = 37,
    nr_getpid = 20,
    nr_setuid = 213,
    nr_epoll_create1 = 329,
    nr_epoll_ctl = 255,
    nr_epoll_pwait = 319,
    nr_socket = 359,
    nr_eventfd2 = 328,
    nr_timerfd_create = 322,
    nr_timerfd_settime = 325,
    nr_clock_gettime = 265,
    guest_o_direct = 0x4000,
    nr_socketpair = 360,
    nr_shutdown = 373,
    nr_clone = 120,
    nr_wait4 = 114,
    nr_waitid = 284,
    nr_lseek = 19,
    nr_prctl = 172,
    nr_execve = 11,
    nr_mkdirat = 296,
    nr_renameat = 302,
    nr_memfd_create = 356,
    nr_ftruncate = 93,
    nr_nanosleep = 162,
    nr_futex = 240,
    nr_getcpu = 318,
    nr_sched_getaffinity = 242
};
__asm__(".global _start\n_start:\nmov %esp, %eax\nand $-16, %esp\nsub $12, %esp\npush %eax\ncall guest_main\nud2\n");
static inline long call(long nr, word a, word b, word c, word d, word e, word f) {
    register word ebp __asm__("ebp") = f;
    __asm__ volatile("int $0x80" : "+a"(nr) : "b"(a), "c"(b), "d"(c), "S"(d), "D"(e), "r"(ebp) : "memory", "cc");
    return nr;
}
#else
#error Unsupported guest
#endif

#define SYS(n, a, b, c) call(n, (word)(a), (word)(b), (word)(c), 0, 0, 0)
#define OPEN(path, flags) call(nr_openat, (word) - 100, (word)(path), (flags), 0600, 0, 0)

static __attribute__((noreturn)) void finish(long status) {
    if (status == 42) {
        static const char message[] = "guest resumed\n";
        if (SYS(nr_write, 1, message, sizeof(message) - 1) != sizeof(message) - 1)
            status = 53;
    }
    SYS(nr_exit, status, 0, 0);
    __builtin_trap();
}

static volatile unsigned char* mapped;
struct siginfo_prefix {
    int signo, error, code;
#if defined(__aarch64__)
    int padding;
#endif
    word address;
};

static void bus_handler(int signal, struct siginfo_prefix* info, void* context) {
    (void)context;
    if (signal != 7 || info->signo != 7 || info->code != 2 || info->address != (word)(mapped + 4096 + 17))
        finish(51);
    finish(42);
}

static void mark_ready(void) {
    long ready = OPEN("/ready", 0xc1);
    if (ready < 0 || SYS(nr_close, ready, 0, 0) != 0)
        finish(170);
}

static void wait_for_restore(void) {
    const word pause[2] = {0, 1000000};
    for (;;) {
        long gate = OPEN("/go", 0);
        if (gate >= 0) {
            SYS(nr_close, gate, 0, 0);
            return;
        }
        if (gate != -2 || SYS(nr_nanosleep, pause, 0, 0) != 0)
            finish(171);
    }
}

static volatile int usr1_seen;

static void usr1_handler(int signal) {
    usr1_seen = signal;
}

struct sigaction {
    word handler, flags, restorer;
    u64 mask;
};

static __attribute__((noreturn)) void checkpoint_hostfs_pages(int lost) {
    const word sample = 4096 + 17;
    long fd = OPEN("/payload", 2);
    if (fd < 0)
        finish(172);
    word shared_address = call(nr_mmap, 0, 8192, 3, 1, fd, 0);
    word private_address = call(nr_mmap, 0, 8192, 3, 2, fd, 0);
    if (shared_address >= (word)-4095 || private_address >= (word)-4095)
        finish(173);
    volatile unsigned char* shared = (volatile unsigned char*)shared_address;
    volatile unsigned char* private = (volatile unsigned char*)private_address;
    shared[sample] = 'D';
    for (word position = 4096; position < 8192; position++)
        private[position] = 0;
    struct sigaction action = {(word)bus_handler, 4, 0, 0};
    if (call(nr_sigaction, 7, (word)&action, 0, 8, 0, 0) != 0)
        finish(174);

    mark_ready();
    wait_for_restore();
    for (word position = 4096; position < 8192; position++)
        if (private[position] != 0)
            finish(175);

    char byte;
    if (lost) {
        if (SYS(nr_read, fd, &byte, 1) != -5 || OPEN("/payload", 0) != -2)
            finish(176);
        mapped = shared;
        (void)shared[sample];
        finish(177);
    }
    if (shared[sample] != 'D')
        finish(178);
    shared[sample] = 'E';
    if (SYS(nr_lseek, fd, sample, 0) != sample || SYS(nr_read, fd, &byte, 1) != 1 || byte != 'E' ||
        private[sample] != 0)
        finish(179);
    finish(42);
}

static __attribute__((noreturn)) void checkpoint_cow_pages(void) {
    const word nonzero_size = 18 * 1024 * 1024;
    const word zero_size = 8 * 1024 * 1024;
    word address = call(nr_mmap, 0, nonzero_size + zero_size, 3, 0x22, (word)-1, 0);
    if (address >= (word)-4095)
        finish(180);
    volatile unsigned char* pages = (volatile unsigned char*)address;
    for (word offset = 0; offset < nonzero_size; offset += 4096)
        pages[offset] = 37 + (offset / 4096) % 193;
    for (word offset = nonzero_size; offset < nonzero_size + zero_size; offset += 4096)
        pages[offset] = 0;
    long child = call(nr_clone, 17, 0, 0, 0, 0, 0);
    if (child < 0)
        finish(182);
    if (child == 0) {
        wait_for_restore();
        for (word offset = 0; offset < nonzero_size; offset += 4096)
            if (pages[offset] != 37 + (offset / 4096) % 193)
                finish(184);
        for (word offset = nonzero_size; offset < nonzero_size + zero_size; offset += 4096)
            if (pages[offset] != 0)
                finish(185);
        pages[4096] = 100;
        pages[nonzero_size + 4096] = 101;
        finish(0);
    }
    mark_ready();
    wait_for_restore();
    if (pages[0] != 37 || pages[nonzero_size] != 0 || SYS(nr_mprotect, address + nonzero_size, 4096, 1) != 0 ||
        SYS(nr_mprotect, address + nonzero_size, 4096, 3) != 0)
        finish(187);
    pages[0] = 99;
    pages[nonzero_size] = 98;
    int status = -1;
    if (SYS(nr_wait4, child, &status, 0) != child || status != 0 || pages[0] != 99 || pages[nonzero_size] != 98 ||
        pages[4096] != 38 || pages[nonzero_size + 4096] != 0)
        finish(186);
    long again = call(nr_clone, 17, 0, 0, 0, 0, 0);
    if (again == 0) {
        pages[nonzero_size + 4096] = 102;
        finish(0);
    }
    if (again < 0 || SYS(nr_wait4, again, &status, 0) != again || status != 0 || pages[nonzero_size + 4096] != 0)
        finish(188);
    finish(42);
}

struct epoll_event {
    unsigned events;
#if defined(__aarch64__)
    unsigned padding;
#endif
    u64 data;
} __attribute__((packed));

enum {
    pg_init = 1,
    pg_create_context = 2,
    pg_destroy_context = 3,
    pg_create_surface = 4,
    pg_destroy_surface = 5,
    pg_make_current = 6,
    pg_swap = 11,
    pg_gl_clear = 79,
    pg_gl_get_error = 124
};

static long gpu_call(long fd, word operation, word a, word b, word c, word d) {
    volatile word frame[12];
    for (unsigned i = 0; i < 12; i++)
        frame[i] = 0;
    frame[0] = operation;
    frame[1] = a;
    frame[2] = b;
    frame[3] = c;
    frame[4] = d;
    word request = sizeof(word) == 8 ? 0xC0605047UL : 0xC0305047UL;
    long result = SYS(nr_ioctl, fd, request, frame);
    return result < 0 ? result : (long)frame[1];
}

#if defined(SNAPSHOT_VULKAN)
#include "live-vulkan.h"
#endif
#include "browser-guest.h"
#include "live-smp.h"
#include "live-wayland.h"

__attribute__((used, noreturn)) void guest_main(word* stack) {
    if (stack[0] != 2)
        finish(10);
    const char* test = (const char*)stack[2];
    int wayland = test[0] == 'W';
    char mode = wayland ? test[1] : test[0];
    if (mode == '4' || mode == '5')
        checkpoint_hostfs_pages(mode == '5');
    if (mode == '6')
        checkpoint_cow_pages();
    if (mode == '7' || mode == '8')
        checkpoint_smp(mode == '7', test[1] - '0', test[2] - '0');
    if (mode == 'B')
        checkpoint_browser();
    long wayland_fd = wayland ? open_wayland(mode == 'M') : -1;
    int check_clock_epoch = mode == 'm' || mode == '2';
    if (mode == 'i') {
        const char* args[] = {"/probe", "q", 0};
        SYS(nr_execve, "/probe", args, 0);
        finish(117);
    }
    if (mode == 'F') {
        // Separate open descriptions and address spaces refer to one named OCI
        // upper inode. The handshake is followed by a delay so the child is
        // already blocked in FUTEX_WAIT when the checkpoint is requested.
        long parent_pid = SYS(nr_getpid, 0, 0, 0);
        long fd = OPEN("/shared-futex", 0xc2);
        int handshake[2];
        if (parent_pid <= 0 || fd < 0 || SYS(nr_ftruncate, fd, 4096, 0) != 0 || SYS(nr_pipe, handshake, 0, 0) != 0)
            finish(130);
        word parent_addr = call(nr_mmap, 0x30000000, 4096, 3, 0x11, fd, 0);
        if (parent_addr != 0x30000000)
            finish(131);
        volatile unsigned* parent_word = (volatile unsigned*)parent_addr;
        parent_word[0] = 0;
        parent_word[1] = 0;
        long child_pid = call(nr_clone, 17, 0, 0, 0, 0, 0);
        if (child_pid < 0)
            finish(132);
        if (child_pid == 0) {
            if (SYS(nr_getpid, 0, 0, 0) == parent_pid || SYS(nr_close, fd, 0, 0) != 0)
                finish(133);
            long separate = OPEN("/shared-futex", 2);
            word child_addr = call(nr_mmap, 0x31000000, 4096, 3, 0x11, separate, 0);
            if (separate < 0 || child_addr != 0x31000000 || child_addr == parent_addr ||
                SYS(nr_write, handshake[1], "r", 1) != 1)
                finish(134);
            const word timeout[2] = {5, 0};
            long wait = call(nr_futex, child_addr, 0, 0, (word)timeout, 0, 0); // FUTEX_WAIT, shared
            if (wait != 0 || SYS(nr_getpid, 0, 0, 0) == parent_pid)
                finish(135);
            volatile unsigned* child_word = (volatile unsigned*)child_addr;
            child_word[1]++;
            finish(43);
        }
        char ready = 0;
        const word delay[2] = {0, 200000000};
        if (SYS(nr_read, handshake[0], &ready, 1) != 1 || ready != 'r' || SYS(nr_nanosleep, delay, 0, 0) != 0)
            finish(136);
        long control = OPEN("/sys/podish/checkpoint", 2);
        if (control < 0 || SYS(nr_write, control, "1\n", 2) != 2)
            finish(137);
        if (SYS(nr_getpid, 0, 0, 0) != parent_pid || call(nr_futex, parent_addr, 1, 1, 0, 0, 0) != 1)
            finish(138);
        int child_status = -1;
        if (SYS(nr_wait4, child_pid, &child_status, 0) != child_pid || child_status != (43 << 8) ||
            parent_word[1] != 1 || call(nr_futex, parent_addr, 1, 1, 0, 0, 0) != 0 ||
            SYS(nr_wait4, child_pid, &child_status, 1) != -10)
            finish(139);
        finish(42);
    }
    if (mode == 'y') {
        char buffer[4];
        long layer = OPEN("/lower", 0);
        long copy = OPEN("/payload", 2);
        if (SYS(nr_mkdirat, -100, "/kept", 0700) != 0)
            finish(107);
        long created = OPEN("/kept/created", 0xc2);
        long root = OPEN("/", 0x200000); // O_PATH
        long subdirectory = OPEN("/kept", 0x200000);
        if (layer < 0 || copy < 0 || created < 0 || root < 0 || subdirectory < 0 ||
            SYS(nr_read, layer, buffer, 1) != 1 || buffer[0] != 'l' || SYS(nr_read, copy, buffer, 1) != 1 ||
            buffer[0] != 'a' || SYS(nr_write, copy, "Y", 1) != 1 || SYS(nr_write, created, "safe", 4) != 4 ||
            SYS(nr_unlinkat, -100, "/removed", 0) != 0)
            finish(107);
        // Keep both a detached upper inode and a renamed-but-still-linked upper
        // inode open while each old pathname is replaced. Leave page two of the
        // private mapping untouched until after the source host has exited.
        long orphan = OPEN("/kept/orphan", 0xc2);
        long renamed = OPEN("/kept/oldname", 0xc2);
        if (orphan < 0 || renamed < 0 || SYS(nr_ftruncate, orphan, 8192, 0) != 0 ||
            SYS(nr_lseek, orphan, 4096 + 17, 0) != 4096 + 17 || SYS(nr_write, orphan, "P", 1) != 1 ||
            SYS(nr_lseek, orphan, 0, 0) != 0 || SYS(nr_write, orphan, "O", 1) != 1 ||
            SYS(nr_write, renamed, "R", 1) != 1)
            finish(121);
        word orphan_map = call(nr_mmap, 0, 8192, 1, 2, orphan, 0);
        word shared_a = call(nr_mmap, 0, 8192, 3, 1, orphan, 0);
        word shared_b = call(nr_mmap, 0, 8192, 3, 1, orphan, 0);
        if (orphan_map >= (word)-4095 || shared_a >= (word)-4095 || shared_b >= (word)-4095)
            finish(126);
        ((volatile unsigned char*)shared_a)[123] = 'D';
        if (SYS(nr_unlinkat, -100, "/kept/orphan", 0) != 0 ||
            call(nr_renameat, -100, (word) "/kept/oldname", -100, (word) "/kept/moved", 0, 0) != 0)
            finish(122);
        long orphan_replacement = OPEN("/kept/orphan", 0xc2);
        long renamed_replacement = OPEN("/kept/oldname", 0xc2);
        if (orphan_replacement < 0 || renamed_replacement < 0 || SYS(nr_write, orphan_replacement, "N", 1) != 1 ||
            SYS(nr_write, renamed_replacement, "S", 1) != 1 || SYS(nr_close, orphan_replacement, 0, 0) != 0 ||
            SYS(nr_close, renamed_replacement, 0, 0) != 0)
            finish(123);
        long control = OPEN("/sys/podish/checkpoint", 2);
        if (control < 0 || SYS(nr_write, control, "1\n", 2) != 2)
            finish(108);
        if (((volatile unsigned char*)orphan_map)[4096 + 17] != 'P' ||
            ((volatile unsigned char*)shared_b)[123] != 'D' || ((volatile unsigned char*)shared_b)[4096 + 17] != 'P')
            finish(127);
        ((volatile unsigned char*)shared_a)[124] = 'E';
        if (((volatile unsigned char*)shared_b)[124] != 'E' || SYS(nr_lseek, orphan, 124, 0) != 124 ||
            SYS(nr_read, orphan, buffer, 1) != 1 || buffer[0] != 'E')
            finish(128);
        if (SYS(nr_lseek, orphan, 0, 0) != 0 || SYS(nr_read, orphan, buffer, 1) != 1 || buffer[0] != 'O' ||
            SYS(nr_lseek, renamed, 0, 0) != 0 || SYS(nr_read, renamed, buffer, 1) != 1 || buffer[0] != 'R')
            finish(124);
        long replacement = OPEN("/kept/orphan", 0);
        long moved = OPEN("/kept/moved", 0);
        if (replacement < 0 || moved < 0 || SYS(nr_read, replacement, buffer, 1) != 1 || buffer[0] != 'N' ||
            SYS(nr_read, moved, buffer, 1) != 1 || buffer[0] != 'R')
            finish(125);
        long fresh = call(nr_openat, subdirectory, (word) "created", 0, 0, 0, 0);
        long from_root = call(nr_openat, root, (word) "kept/created", 0, 0, 0, 0);
        if (SYS(nr_read, layer, buffer, 1) != 1 || buffer[0] != 'o' || SYS(nr_read, copy, buffer, 1) != 1 ||
            buffer[0] != 'c' || SYS(nr_write, created, "r", 1) != 1 || fresh < 0 || from_root < 0 ||
            SYS(nr_read, fresh, buffer, 4) != 4 || buffer[0] != 's' || buffer[1] != 'a' || buffer[2] != 'f' ||
            buffer[3] != 'e' || SYS(nr_read, fresh, buffer, 4) != 1 || buffer[0] != 'r' || OPEN("/removed", 0) != -2)
            finish(109);
        finish(42);
    }
    int backing_lost = mode == 'l' || mode == 'r';
    char bytes[2];
    long fd = OPEN(wayland ? "/wayland-payload" : "/payload", wayland ? 0x42 : 2);
    if (wayland && (fd < 0 || SYS(nr_ftruncate, fd, 8192, 0) != 0 || SYS(nr_write, fd, "abcdef", 6) != 6 ||
                    SYS(nr_lseek, fd, 4096 + 17, 0) != 4096 + 17 || SYS(nr_write, fd, "p", 1) != 1 ||
                    SYS(nr_lseek, fd, 0, 0) != 0))
        finish(11);
    if (fd < 0 || SYS(nr_read, fd, bytes, 2) != 2 || bytes[0] != 'a' || bytes[1] != 'b')
        finish(11);

    long null_fd = OPEN("/dev/null", 0);
    long zero_fd = OPEN("/dev/zero", 0);
    if (null_fd < 0 || zero_fd < 0)
        finish(47);

    long alias = SYS(nr_fcntl, fd, 1030, 25); // F_DUPFD_CLOEXEC
    if (alias != 25)
        finish(12);
    long addr = call(nr_mmap, 0, 8192, 3, 2, fd, 0); // MAP_PRIVATE from the same description
    if ((word)addr >= (word)-4095)
        finish(13);
    mapped = (volatile unsigned char*)(word)addr;
    mapped[11] = 0x57;

    long heap = SYS(nr_brk, 0, 0, 0);
    if (SYS(nr_brk, (word)heap + 4096, 0, 0) != heap + 4096)
        finish(15);
    *(volatile unsigned char*)(word)heap = 0x29;

    struct sigaction act = {(word)bus_handler, 4, 0, 0}; // SA_SIGINFO
    if (call(nr_sigaction, 7, (word)&act, 0, 8, 0, 0) != 0)
        finish(16);

    long gpu = -1, ctx = 0, surface = 0;
    if (mode == 'e') {
        int renderable, surfaces, conformant;
        gpu = OPEN("/dev/podish-gles", 2);
        if (gpu < 0 || gpu_call(gpu, pg_init, 2, (word)&renderable, (word)&surfaces, (word)&conformant) != 2)
            finish(30);
        ctx = gpu_call(gpu, pg_create_context, 0, 0, 2, 0);
        surface = gpu_call(gpu, pg_create_surface, 16, 16, 0, 0);
        if (ctx <= 0 || surface <= 0 || gpu_call(gpu, pg_make_current, ctx, surface, surface, 0) != 0)
            finish(31);
        gpu_call(gpu, pg_gl_clear, 0x4000, 0, 0, 0);
        if (gpu_call(gpu, pg_gl_get_error, 0, 0, 0, 0) != 0)
            finish(32);
    }

    const u64 usr1_mask = 1UL << 9;
    if (mode == 'p') {
        struct sigaction usr1 = {(word)usr1_handler, 0, 0, 0};
        if (SYS(nr_chdir, "/work", 0, 0) != 0 || call(nr_sigaction, 10, (word)&usr1, 0, 8, 0, 0) != 0 ||
            call(nr_sigprocmask, 0, (word)&usr1_mask, 0, 8, 0, 0) != 0 ||
            SYS(nr_kill, SYS(nr_getpid, 0, 0, 0), 10, 0) != 0 || usr1_seen != 0)
            finish(38);
    }

#if defined(SNAPSHOT_VULKAN)
    struct vulkan_session vk;
    if (mode == 'v')
        open_vulkan(&vk);
#endif

    if (mode == 'g' && SYS(nr_unlinkat, -100, "/payload", 0) != 0)
        finish(19);

    if (mode == 'u' && SYS(nr_socket, 2, 1, 0) < 0) // Host-backed AF_INET stream has no checkpoint codec.
        finish(17);

    int sockets[2];
    if (mode == 'c') {
        if (call(nr_socketpair, 1, 1, 0, (word)sockets, 0, 0) != 0 || SYS(nr_write, sockets[0], "abcd", 4) != 4 ||
            SYS(nr_read, sockets[1], bytes, 2) != 2 || bytes[0] != 'a' || bytes[1] != 'b' ||
            SYS(nr_write, sockets[0], "ef", 2) != 2)
            finish(99);
    }

    long child = -1;
    int family_pipe[2];
    if (mode == 'z') {
        if (SYS(nr_pipe, family_pipe, 0x800, 0) != 0)
            finish(101);
        child = call(nr_clone, 17, 0, 0, 0, 0, 0); // SIGCHLD, separate VM and FD table
        if (child < 0)
            finish(102);
        if (child == 0) {
            long marker = OPEN("/child-ready", 0xc1);
            if (marker < 0 || SYS(nr_close, marker, 0, 0) != 0)
                finish(103);
        } else {
            long marker;
            const word pause[2] = {0, 1000000};
            do {
                if (SYS(nr_nanosleep, pause, 0, 0) != 0)
                    finish(104);
                marker = OPEN("/child-ready", 0);
            } while (marker == -2);
            if (marker < 0 || SYS(nr_close, marker, 0, 0) != 0)
                finish(104);
        }
    }

    if (mode == 'x' || check_clock_epoch) {
        child = call(nr_clone, 17, 0, 0, 0, 0, 0);
        if (child < 0)
            finish(107);
        if (child == 0)
            finish(43);
        int exit_info[32] = {0};
        if (call(nr_waitid, 1, (word)child, (word)exit_info, 4 | 0x01000000, 0, 0) != 0 || exit_info[0] != 17 ||
            exit_info[2] != 1)
            finish(108);
    }

    long epoll = -1, parent_epoll = -1, watched_counter = -1;
    int watched_pipe[2];
    if (mode == 'd') {
        epoll = SYS(nr_epoll_create1, 0, 0, 0);
        parent_epoll = SYS(nr_epoll_create1, 0, 0, 0);
        watched_counter = SYS(nr_eventfd2, 0, 0x800, 0);
        if (epoll < 0 || parent_epoll < 0 || watched_counter < 0 || SYS(nr_pipe, watched_pipe, 0x800, 0) != 0)
            finish(90);
        struct epoll_event watch = {.events = 0xc0000001, .data = 0x1957}; // readable, edge triggered, one shot
        if (call(nr_epoll_ctl, epoll, 1, watched_pipe[0], (word)&watch, 0, 0) != 0)
            finish(91);
        watch.events = 0x80000001;
        watch.data = 0x29;
        if (call(nr_epoll_ctl, epoll, 1, watched_counter, (word)&watch, 0, 0) != 0)
            finish(92);
        watch.events = 1;
        watch.data = 0x40;
        if (call(nr_epoll_ctl, parent_epoll, 1, epoll, (word)&watch, 0, 0) != 0 ||
            SYS(nr_write, watched_pipe[1], "x", 1) != 1)
            finish(93);
    }

    int stream[2], packets[2];
    long counter = -1, counter_alias = -1, timer = -1;
    if (mode == 'a') {
        // Use both endpoints of one pipe and a buffered pipe whose last writer closed.
        if (SYS(nr_pipe, stream, 0x800, 0) != 0 || SYS(nr_pipe, packets, guest_o_direct | 0x800, 0) != 0 ||
            SYS(nr_write, stream[1], "ab", 2) != 2 || SYS(nr_write, packets[1], "def", 3) != 3 ||
            SYS(nr_write, packets[1], "g", 1) != 1 || SYS(nr_close, packets[1], 0, 0) != 0)
            finish(60);
        counter = SYS(nr_eventfd2, 2, 0x801, 0); // EFD_NONBLOCK | EFD_SEMAPHORE
        if (counter < 0 || (counter_alias = SYS(nr_fcntl, counter, 0, 26)) != 26)
            finish(61);
        timer = SYS(nr_timerfd_create, 1, 0x800, 0); // CLOCK_MONOTONIC | TFD_NONBLOCK
        if (timer < 0)
            finish(62);
    }
    long memory_fd = -1;
    volatile unsigned char *shared_writer = 0, *shared_reader = 0;
    if (mode == 'h') {
        memory_fd = SYS(nr_memfd_create, "checkpoint-shmem", 2, 0); // MFD_ALLOW_SEALING
        if (memory_fd < 0 || SYS(nr_ftruncate, memory_fd, 12288, 0) != 0 ||
            SYS(nr_fcntl, memory_fd, 1033, 4) != 0) // F_ADD_SEALS, F_SEAL_GROW
            finish(67);
        word a = call(nr_mmap, 0, 12288, 3, 1, memory_fd, 0); // MAP_SHARED
        word b = call(nr_mmap, 0, 12288, 1, 1, memory_fd, 0);
        if (a >= (word)-4095 || b >= (word)-4095 || a == b)
            finish(68);
        shared_writer = (volatile unsigned char*)a;
        shared_reader = (volatile unsigned char*)b;
        shared_writer[0] = 0x29;
        shared_writer[8192] = 0x57;
        if (shared_reader[0] != 0x29 || shared_reader[8192] != 0x57)
            finish(69);
    }
    long binder_fd = -1;
    volatile unsigned char* binder_arena = 0;
    if (mode == 'b') {
        binder_fd = OPEN("/dev/binder", 2);
        int version = 0;
        if (binder_fd < 0 || SYS(nr_ioctl, binder_fd, 0xc0046209, &version) != 0 || version != 8 ||
            SYS(nr_ioctl, binder_fd, 0x40046207, 0) != 0)
            finish(72);
        word arena = call(nr_mmap, 0, 4096, 1, 1, binder_fd, 0);
        if (arena >= (word)-4095)
            finish(73);
        binder_arena = (volatile unsigned char*)arena;
    }
    long dma_heap = -1;
    unsigned retained_dma = 0;
    volatile unsigned char *dma_a = 0, *dma_b = 0, *dma_closed = 0;
    if (mode == 'j') {
        struct {
            u64 length;
            unsigned fd, fd_flags;
            u64 heap_flags;
        } alloc = {4096, 0, 2, 0};
        dma_heap = OPEN("/dev/dma_heap/system", 0);
        if (dma_heap < 0 || SYS(nr_ioctl, dma_heap, 0xc0184800, &alloc) != 0)
            finish(110);
        retained_dma = alloc.fd;
        word a = call(nr_mmap, 0, 4096, 3, 1, retained_dma, 0);
        word b = call(nr_mmap, 0, 4096, 3, 1, retained_dma, 0);
        alloc.fd = 0;
        if (SYS(nr_ioctl, dma_heap, 0xc0184800, &alloc) != 0)
            finish(111);
        word closed = call(nr_mmap, 0, 4096, 3, 1, alloc.fd, 0);
        if (a >= (word)-4095 || b >= (word)-4095 || closed >= (word)-4095 || a == b ||
            SYS(nr_close, alloc.fd, 0, 0) != 0)
            finish(112);
        dma_a = (volatile unsigned char*)a;
        dma_b = (volatile unsigned char*)b;
        dma_closed = (volatile unsigned char*)closed;
        dma_a[5] = 0x53;
        dma_closed[6] = 0x27;
        if (dma_b[5] != 0x53)
            finish(113);
    }
    if (mode == 'w') {
        long new_file = OPEN("/dev/shm/after-launch", 0xc1);
        if (new_file < 0 || SYS(nr_close, new_file, 0, 0) != 0)
            finish(43);
    }

    if (child != 0) {
        long ready = OPEN("/ready", 0xc1); // O_CREAT | O_EXCL | O_WRONLY
        if (ready < 0 || SYS(nr_close, ready, 0, 0) != 0)
            finish(18);
    }

    if (mode == 'k' || mode == 'f') {
        // The host requests the image one second into a four-second syscall.
        const word timeout[2] = {4, 0};
        unsigned futex_word = 0;
        if (mode == 'k' && SYS(nr_nanosleep, timeout, 0, 0) != 0)
            finish(88);
        if (mode == 'f' && call(nr_futex, (word)&futex_word, 128, 0, (word)timeout, 0, 0) != -110)
            finish(89);
    }

    long control = -1;
    long stat_fd = -1, stat_count = 0;
    char sampled_stat[512];
    if (mode == '3') {
        stat_fd = OPEN("/proc/self/stat", 0);
        if (stat_fd < 0)
            finish(115);
        stat_count = SYS(nr_read, stat_fd, sampled_stat, sizeof(sampled_stat));
        if (stat_count <= 2 || stat_count >= (long)sizeof(sampled_stat) || SYS(nr_lseek, stat_fd, 2, 0) != 2 ||
            SYS(nr_prctl, 15, "checkpoint-proc", 0) != 0)
            finish(116);
    }
    long monotonic_timer = -1;
    word monotonic_before[2];
    int clock_id = mode == '2' ? 7 : 1; // CLOCK_BOOTTIME or CLOCK_MONOTONIC
    if (check_clock_epoch) {
        int timer_clock_id = mode == '2' ? 9 : clock_id;                    // CLOCK_BOOTTIME_ALARM
        monotonic_timer = SYS(nr_timerfd_create, timer_clock_id, 0x800, 0); // TFD_NONBLOCK
        if (monotonic_timer < 0 || SYS(nr_clock_gettime, clock_id, monotonic_before, 0) != 0)
            finish(110);
        const word timer[4] = {0, 0, monotonic_before[0] + 2, monotonic_before[1]};
        if (SYS(nr_timerfd_settime, monotonic_timer, 1, timer) != 0) // TFD_TIMER_ABSTIME
            finish(111);
    }
    if (wayland || mode == 't' || mode == 'n' || mode == 'q' || (mode == 'z' && child != 0) || mode == 'x' ||
        mode == '3' || check_clock_epoch) {
        control = OPEN("/sys/podish/checkpoint", 2);
        if (control < 0)
            finish(44);
        if (mode == 'n') {
            if (SYS(nr_setuid, 1000, 0, 0) != 0 || SYS(nr_write, control, "1\n", 2) != -1)
                finish(46);
        } else if (SYS(nr_write, control, "bad", 3) != -22 || SYS(nr_write, control, "1\n", 2) != 2)
            finish(44);
        if (mode == 'q')
            finish(42);
    }

    if (wayland) {
        const word delay[2] = {0, 1000000};
        for (;;) {
            char status[16];
            if (SYS(nr_lseek, control, 0, 0) != 0)
                finish(153);
            long length = SYS(nr_read, control, status, sizeof(status));
            if (length == 5 && status[0] == 'i') // Fresh host recreated the idle control inode.
                break;
            if (length != 8 || status[0] != 'p' || SYS(nr_nanosleep, delay, 0, 0) != 0)
                finish(153);
        }
        if (mode == 'M') {
            const word display_delay[2] = {0, 150000000};
            // Leave the restored scene visible without enqueuing another frame.
            if (SYS(nr_nanosleep, display_delay, 0, 0) != 0)
                finish(153);
        }
    }

    while (!wayland) {
        // Leave frequent runnable CPU boundaries without a pending syscall.
        for (volatile unsigned spin = 0; spin < 100000; spin++)
            ;
        long gate = OPEN("/go", 0);
        if (gate >= 0) {
            SYS(nr_close, gate, 0, 0);
            break;
        }
    }

    if (mode == 'z') {
        if (child == 0) {
            if (SYS(nr_write, family_pipe[1], "c", 1) != 1)
                finish(105);
            finish(0);
        }
        int child_status = -1;
        if (SYS(nr_wait4, child, &child_status, 0) != child || child_status != 0 ||
            SYS(nr_read, family_pipe[0], bytes, 1) != 1 || bytes[0] != 'c')
            finish(106);
    }

    if (mode == 'x' || check_clock_epoch) {
        int child_status = -1;
        if (SYS(nr_wait4, child, &child_status, 0) != child || child_status != 43 << 8 ||
            SYS(nr_wait4, child, &child_status, 1) != -10)
            finish(109);
    }
    if (check_clock_epoch) {
        word now[2];
        u64 expirations;
        if (SYS(nr_clock_gettime, clock_id, now, 0) != 0)
            finish(112);
        long elapsed_ms =
            ((long)now[0] - (long)monotonic_before[0]) * 1000 + ((long)now[1] - (long)monotonic_before[1]) / 1000000;
        if (elapsed_ms < 0 || elapsed_ms >= 1500 ||
            SYS(nr_read, monotonic_timer, &expirations, sizeof(expirations)) != -11)
            finish(113);
        const word pause[2] = {2, 200000000};
        if (SYS(nr_nanosleep, pause, 0, 0) != 0 ||
            SYS(nr_read, monotonic_timer, &expirations, sizeof(expirations)) != sizeof(expirations) || expirations != 1)
            finish(114);
    }
    if (mode == '3') {
        char restored_stat[512];
        if (SYS(nr_read, stat_fd, restored_stat, sizeof(restored_stat)) != stat_count - 2)
            finish(117);
        for (long index = 0; index < stat_count - 2; index++)
            if (sampled_stat[index + 2] != restored_stat[index])
                finish(118);
        long fresh = OPEN("/proc/self/stat", 0);
        long count = fresh < 0 ? -1 : SYS(nr_read, fresh, restored_stat, sizeof(restored_stat));
        long start = 0;
        while (start < count && restored_stat[start] != '(')
            start++;
        static const char name[] = "(checkpoint-proc)";
        if (count - start < (long)sizeof(name) - 1)
            finish(119);
        for (word index = 0; index < sizeof(name) - 1; index++)
            if (restored_stat[start + index] != name[index])
                finish(120);
    }

    if (*(volatile unsigned char*)(word)heap != 0x29 || SYS(nr_brk, 0, 0, 0) != heap + 4096 || mapped[11] != 0x57)
        finish(20);
    if (SYS(nr_fcntl, alias, 1, 0) != 1) // F_GETFD
        finish(21);
    bytes[0] = 1;
    if (SYS(nr_read, null_fd, bytes, 1) != 0 || SYS(nr_read, zero_fd, bytes, 1) != 1 || bytes[0] != 0)
        finish(48);
    long read_result = SYS(nr_read, alias, bytes, 1);
    if (backing_lost) {
        if (read_result != -5 || SYS(nr_close, fd, 0, 0) != 0 || SYS(nr_close, alias, 0, 0) != 0)
            finish(22);
        if (mode == 'l' && OPEN("/payload", 0) != -2)
            finish(23);
        volatile unsigned char miss = mapped[4096 + 17];
        (void)miss;
        finish(24); // The synchronous SIGBUS handler should exit instead.
    }

    if (read_result != 1 || bytes[0] != 'c' || mapped[4096 + 17] != 'p')
        finish(25);
    if (SYS(nr_read, fd, bytes, 1) != 1 || bytes[0] != 'd')
        finish(26);
    if (mode == 'c') {
        if (SYS(nr_read, sockets[1], bytes, 2) != 2 || bytes[0] != 'c' || bytes[1] != 'd' ||
            SYS(nr_read, sockets[1], bytes, 2) != 2 || bytes[0] != 'e' || bytes[1] != 'f' ||
            SYS(nr_shutdown, sockets[0], 1, 0) != 0 || SYS(nr_read, sockets[1], bytes, 2) != 0 ||
            SYS(nr_write, sockets[1], "g", 1) != 1 || SYS(nr_read, sockets[0], bytes, 2) != 1 || bytes[0] != 'g')
            finish(100);
    }
    if (mode == 'd') {
        struct epoll_event event;
        if (SYS(nr_epoll_pwait, parent_epoll, &event, 1) != 1 || event.data != 0x40 || !(event.events & 1) ||
            SYS(nr_epoll_pwait, epoll, &event, 1) != 1 || event.data != 0x1957 || !(event.events & 1) ||
            SYS(nr_epoll_pwait, epoll, &event, 1) != 0 || SYS(nr_read, watched_pipe[0], bytes, 1) != 1 ||
            bytes[0] != 'x')
            finish(94);
        u64 one = 1;
        if (SYS(nr_write, watched_pipe[1], "y", 1) != 1 || SYS(nr_write, watched_counter, &one, 8) != 8)
            finish(95);
        if (call(nr_epoll_pwait, parent_epoll, (word)&event, 1, 100, 0, 0) != 1 || event.data != 0x40)
            finish(96);
        if (SYS(nr_epoll_pwait, epoll, &event, 1) != 1 || event.data != 0x29)
            finish(97);
        if (SYS(nr_epoll_pwait, epoll, &event, 1) != 0)
            finish(98);
    }
    if (mode == 'e') {
        if (gpu_call(gpu, pg_swap, surface, 0, 0, 0) != -0x300e || gpu_call(gpu, pg_gl_get_error, 0, 0, 0, 0) != 0x507)
            finish(33);
        if (gpu_call(gpu, pg_make_current, 0, 0, 0, 0) != 0 ||
            gpu_call(gpu, pg_destroy_surface, surface, 0, 0, 0) != 0 ||
            gpu_call(gpu, pg_destroy_context, ctx, 0, 0, 0) != 0)
            finish(34);
        long fresh = gpu_call(gpu, pg_create_context, 0, 0, 2, 0);
        long fresh_surface = gpu_call(gpu, pg_create_surface, 16, 16, 0, 0);
        if (fresh <= ctx || fresh_surface <= surface ||
            gpu_call(gpu, pg_make_current, fresh, fresh_surface, fresh_surface, 0) != 0)
            finish(35);
        gpu_call(gpu, pg_gl_clear, 0x4000, 0, 0, 0);
        if (gpu_call(gpu, pg_gl_get_error, 0, 0, 0, 0) != 0)
            finish(36);
        if (SYS(nr_close, gpu, 0, 0) != 0)
            finish(37);
    }
    if (mode == 'p') {
        char cwd[32];
        u64 pending = 0;
        if (SYS(nr_getcwd, cwd, sizeof(cwd), 0) != 6 || cwd[0] != '/' || cwd[1] != 'w' || cwd[2] != 'o' ||
            cwd[3] != 'r' || cwd[4] != 'k' || cwd[5] != '\0' || SYS(nr_sigpending, &pending, 8, 0) != 0 ||
            (pending & usr1_mask) == 0 || usr1_seen != 0)
            finish(39);
        if (call(nr_sigprocmask, 1, (word)&usr1_mask, 0, 8, 0, 0) != 0 || usr1_seen != 10)
            finish(40);
    }
#if defined(SNAPSHOT_VULKAN)
    if (mode == 'v')
        verify_vulkan_restore(&vk);
#endif
    if (wayland)
        verify_wayland(wayland_fd);
    if (mode == 't' && SYS(nr_write, control, "1\n", 2) != -19)
        finish(45); // This restore has no next checkpoint destination.
    if (control >= 0 && SYS(nr_close, control, 0, 0) != 0)
        finish(45);
    if (mode == 'g' && OPEN("/payload", 0) != -2)
        finish(27);
    if (mode == 'a') {
        u64 value = 0;
        if (SYS(nr_write, stream[1], "c", 1) != 1 || SYS(nr_read, stream[0], bytes, 2) != 2 || bytes[0] != 'a' ||
            bytes[1] != 'b' || SYS(nr_read, stream[0], bytes, 1) != 1 || bytes[0] != 'c' ||
            SYS(nr_read, stream[0], bytes, 1) != -11)
            finish(63);
        if (SYS(nr_read, packets[0], bytes, 2) != 2 || bytes[0] != 'd' || bytes[1] != 'e' ||
            SYS(nr_read, packets[0], bytes, 2) != 1 || bytes[0] != 'g' || SYS(nr_read, packets[0], bytes, 2) != 0)
            finish(64);
        if (SYS(nr_read, counter_alias, &value, 8) != 8 || value != 1 || SYS(nr_read, counter, &value, 8) != 8 ||
            value != 1 || SYS(nr_read, counter_alias, &value, 8) != -11)
            finish(65);
        if (SYS(nr_read, timer, &value, 8) != -11)
            finish(66);
    }
    if (mode == 'h') {
        if (shared_reader[0] != 0x29 || shared_reader[4096] != 0 || shared_reader[8192] != 0x57 ||
            SYS(nr_fcntl, memory_fd, 1034, 0) != 4 || SYS(nr_ftruncate, memory_fd, 16384, 0) != -1)
            finish(70);
        shared_writer[0] = 0x4c;
        if (shared_reader[0] != 0x4c || SYS(nr_read, memory_fd, bytes, 2) != 2 || bytes[0] != 0x4c || bytes[1] != 0)
            finish(71);
    }
    if (mode == 'b') {
        int version = 0;
        if (binder_arena[0] != 0 || SYS(nr_ioctl, binder_fd, 0xc0046209, &version) != 0 || version != 8 ||
            SYS(nr_ioctl, binder_fd, 0x40046207, 0) != -16 || call(nr_mmap, 0, 4096, 1, 1, binder_fd, 0) != -16)
            finish(74);
    }
    if (mode == 'j') {
        u64 sync_flags = 1;
        if (dma_b[5] != 0x53 || dma_closed[6] != 0x27 || SYS(nr_ioctl, retained_dma, 0x40086200, &sync_flags) != 0)
            finish(114);
        word reopened = call(nr_mmap, 0, 4096, 3, 1, retained_dma, 0);
        if (reopened >= (word)-4095)
            finish(115);
        ((volatile unsigned char*)reopened)[5] = 0x19;
        if (dma_a[5] != 0x19 || dma_b[5] != 0x19)
            finish(116);
    }
    finish(42);
}
