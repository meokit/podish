static __attribute__((noreturn)) void checkpoint_browser(void) {
    char next;
    if (SYS(nr_read, 0, &next, 1) != 0)
        finish(219);
    long file = OPEN("/checkpoint-data", 0x242);
    if (file < 0 || SYS(nr_ftruncate, file, 4096, 0) != 0 || SYS(nr_write, file, "abc", 3) != 3 ||
        SYS(nr_lseek, file, 1, 0) != 1)
        finish(220);
    word shared = call(nr_mmap, 0, 4096, 3, 1, file, 0);
    word private = call(nr_mmap, 0, 4096, 3, 2, file, 0);
    if (shared >= (word)-4095 || private >= (word)-4095)
        finish(221);
    volatile char* mapped_file = (volatile char*)shared;
    volatile char* cow = (volatile char*)private;
    mapped_file[15] = 'S';
    cow[15] = 'P';
    long memfd = SYS(nr_memfd_create, "browser-checkpoint-wait", 0, 0);
    if (memfd < 0 || SYS(nr_ftruncate, memfd, 4096, 0) != 0)
        finish(222);
    word memory = call(nr_mmap, 0, 4096, 3, 1, memfd, 0);
    if (memory >= (word)-4095)
        finish(223);
    unsigned* state = (unsigned*)memory;

    long child = call(nr_clone, 17, 0, 0, 0, 0, 0);
    if (child < 0)
        finish(224);
    if (child == 0) {
        __atomic_store_n(&state[0], 1, __ATOMIC_RELEASE);
        if (call(nr_futex, (word)&state[1], 0, 0, 0, 0, 0) != 0 || state[1] != 7 || mapped_file[15] != 'S' ||
            cow[15] != 'P')
            finish(225);
        finish(44);
    }

    const word settle[2] = {0, 1000000};
    do {
        if (SYS(nr_nanosleep, settle, 0, 0) != 0)
            finish(226);
    } while (!__atomic_load_n(&state[0], __ATOMIC_ACQUIRE));
    static const char ready[] = "BROWSER_CHECKPOINT_READY\n";
    if (SYS(nr_write, 1, ready, sizeof(ready) - 1) != sizeof(ready) - 1)
        finish(227);
    const word save_window[2] = {5, 0};
    if (SYS(nr_nanosleep, save_window, 0, 0) != 0)
        finish(228);

    if (SYS(nr_read, 0, &next, 1) != 0 || SYS(nr_read, file, &next, 1) != 1 || next != 'b' || mapped_file[15] != 'S' ||
        cow[15] != 'P')
        finish(229);
    __atomic_store_n(&state[1], 7, __ATOMIC_RELEASE);
    if (call(nr_futex, (word)&state[1], 1, 1, 0, 0, 0) != 1)
        finish(230);
    int status = -1;
    if (SYS(nr_wait4, child, &status, 0) != child || status != (44 << 8))
        finish(231);
    finish(42);
}
