// Minimal Wayland wire client for a freestanding guest checkpoint probe.
static void wayland_io(int write_request, long fd, void* contents, unsigned size) {
    unsigned char* cursor = contents;
    while (size) {
        long transferred = SYS(write_request ? nr_write : nr_read, fd, cursor, size);
        if (transferred <= 0 || (word)transferred > size)
            finish(143);
        cursor += transferred;
        size -= (unsigned)transferred;
    }
}

static void wayland_request(long fd, unsigned object, unsigned opcode, unsigned* payload, unsigned words) {
    unsigned header[2] = {object, ((words + 2) * 4 << 16) | opcode};
    wayland_io(1, fd, header, sizeof(header));
    if (words)
        wayland_io(1, fd, payload, words * sizeof(unsigned));
}

static int wayland_string_equal(const char* text, const char* expected, unsigned length) {
    for (unsigned index = 0; index < length; index++) {
        if (text[index] != expected[index])
            return 0;
        if (!text[index])
            return index + 1 == length;
    }
    return 0;
}

static void wayland_sync(long fd, unsigned callback, unsigned* compositor, unsigned* shell, unsigned* shm,
                         unsigned* configure, int* released) {
    wayland_request(fd, 1, 0, &callback, 1);
    int done = 0, deleted = 0;
    while (!done || !deleted) {
        unsigned header[2], payload[48];
        wayland_io(0, fd, header, sizeof(header));
        unsigned length = header[1] >> 16;
        unsigned opcode = header[1] & 0xffff;
        if (length < sizeof(header) || length > sizeof(payload) + sizeof(header) || length % 4)
            finish(144);
        length -= sizeof(header);
        wayland_io(0, fd, payload, length);
        if (header[0] == 1 && opcode == 0)
            finish(145); // wl_display.error
        if (header[0] == callback && opcode == 0 && length == 4)
            done = 1;
        if (header[0] == 1 && opcode == 1 && length == 4 && payload[0] == callback)
            deleted = 1;
        if (configure && header[0] == 7 && opcode == 0 && length == 4)
            *configure = payload[0];
        if (released && header[0] == 12 && opcode == 0 && length == 0)
            *released = 1;
        if (header[0] != 2 || opcode != 0 || length < 16 || payload[1] == 0 || payload[1] > length - 12)
            continue;
        const char* interface_name = (const char*)&payload[2];
        if (compositor && wayland_string_equal(interface_name, "wl_compositor", payload[1]))
            *compositor = payload[0];
        if (shell && wayland_string_equal(interface_name, "xdg_wm_base", payload[1]))
            *shell = payload[0];
        if (shm && wayland_string_equal(interface_name, "wl_shm", payload[1]))
            *shm = payload[0];
    }
}

static void wayland_bind(long fd, unsigned global, const char* interface_name, unsigned length, unsigned id) {
    unsigned payload[12] = {global, length};
    unsigned string_words = (length + 3) / 4;
    char* name = (char*)&payload[2];
    for (unsigned index = 0; index < length; index++)
        name[index] = interface_name[index];
    payload[2 + string_words] = 1;
    payload[3 + string_words] = id;
    wayland_request(fd, 2, 0, payload, 4 + string_words);
}

static void present_wayland_shm(long fd, unsigned shm, unsigned configure) {
    if (!configure) {
        wayland_request(fd, 6, 6, 0, 0);
        wayland_sync(fd, 15, 0, 0, 0, &configure, 0);
    }
    if (!configure || !shm)
        finish(149);
    wayland_request(fd, 7, 4, &configure, 1);
    wayland_bind(fd, shm, "wl_shm", sizeof("wl_shm"), 10);
    long backing = SYS(nr_memfd_create, "wayland-frame", 0, 0);
    const unsigned width = 64, height = 64, stride = 4 * width, size = stride * height;
    if (backing < 0 || SYS(nr_ftruncate, backing, size, 0) != 0)
        finish(150);
    volatile unsigned* pixels = (volatile unsigned*)call(nr_mmap, 0, size, 3, 1, backing, 0);
    if ((word)pixels >= (word)-4095)
        finish(150);
    for (unsigned i = 0; i < width * height; i++)
        pixels[i] = 0xff3366bb;

    unsigned create_pool[4] = {10, 16u << 16, 11, size};
    struct {
        void* base;
        word length;
    } iov = {create_pool, sizeof(create_pool)};
    struct {
        word length;
        int level, type, fd;
    } control = {sizeof(word) + 3 * sizeof(int), 1, 1, (int)backing};
    struct {
        void* name;
        unsigned name_len;
        void* iov;
        word count;
        void* control;
        word control_len;
        unsigned flags;
    } message = {0, 0, &iov, 1, &control, sizeof(control), 0};
#if defined(__aarch64__)
    const int sendmsg_number = 211;
#else
    const int sendmsg_number = 370;
#endif
    if (SYS(sendmsg_number, fd, &message, 0) != sizeof(create_pool))
        finish(151);
    unsigned buffer[6] = {12, 0, width, height, stride, 0}; // ARGB8888
    wayland_request(fd, 11, 0, buffer, 6);
    unsigned attach[3] = {12, 0, 0};
    wayland_request(fd, 6, 1, attach, 3);
    wayland_request(fd, 6, 6, 0, 0);
    int released = 0;
    const word delay[2] = {0, 20000000};
    for (unsigned callback = 20; callback < 120 && !released; callback++) {
        if (SYS(nr_nanosleep, delay, 0, 0) != 0)
            finish(152);
        wayland_sync(fd, callback, 0, 0, 0, 0, &released);
    }
    if (!released)
        finish(152);
    // The compositor may no longer read this buffer. The retained frame must still be blue.
    for (unsigned i = 0; i < width * height; i++)
        pixels[i] = 0xffff0000;
}

static long open_wayland(int mapped) {
    struct {
        unsigned short family;
        char path[sizeof("/run/wayland-0")];
    } address = {1, "/run/wayland-0"};
#if defined(__aarch64__)
    const int connect_number = 203;
#else
    const int connect_number = 362;
#endif
    long fd = SYS(nr_socket, 1, 1, 0);
    if (fd < 0 || SYS(connect_number, fd, &address, sizeof(address)) != 0)
        finish(146);
    unsigned registry = 2, compositor = 0, shell = 0, shm = 0;
    wayland_request(fd, 1, 1, &registry, 1);
    wayland_sync(fd, 3, &compositor, &shell, &shm, 0, 0);
    if (!compositor || !shell)
        finish(147);
    wayland_bind(fd, compositor, "wl_compositor", sizeof("wl_compositor"), 4);
    wayland_bind(fd, shell, "xdg_wm_base", sizeof("xdg_wm_base"), 5);
    unsigned surface = 6, xdg[2] = {7, 6}, toplevel = 8;
    wayland_request(fd, 4, 0, &surface, 1);
    wayland_request(fd, 5, 2, xdg, 2);
    wayland_request(fd, 7, 1, &toplevel, 1);
    unsigned configure = 0;
    wayland_sync(fd, 9, 0, 0, 0, &configure, 0);
    if (mapped)
        present_wayland_shm(fd, shm, configure);
    return fd;
}

static void verify_wayland(long fd) {
    // The same connection and old objects must remain valid after restore.
    wayland_request(fd, 8, 0, 0, 0);
    wayland_request(fd, 7, 0, 0, 0);
    wayland_request(fd, 6, 0, 0, 0);
    wayland_request(fd, 5, 0, 0, 0);
    wayland_sync(fd, 120, 0, 0, 0, 0, 0);
    if (SYS(nr_close, fd, 0, 0) != 0)
        finish(148);
}
