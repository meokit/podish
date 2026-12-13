// Synthetic /init for the Android device GUI smoke test; no Android user data.
// Exercises the actual Android HWC SHM client with boot profile dimensions.
#define _GNU_SOURCE
#include "wayland.h"
#include <fcntl.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

static int property(int argc, char** argv, const char* key) {
    size_t n = strlen(key);
    for (int i = 1; i < argc; ++i)
        if (!strncmp(argv[i], key, n) && argv[i][n] == '=')
            return atoi(argv[i] + n + 1);
    return 0;
}

#ifdef PODISH_DEVICE_TOUCH
static int check_touch(int fd) {
    struct event {
        int64_t time[2];
        uint16_t type, code;
        int32_t value;
    } event;
    int down = 0, moved = 0, x = -1, y = -1, previous_x = -1, previous_y = -1;
    for (int i = 0; i < 64; ++i) {
        struct pollfd p = {.fd = fd, .events = POLLIN};
        if (poll(&p, 1, 15000) != 1 || read(fd, &event, sizeof(event)) != sizeof(event))
            break;
        if (event.type == 3 && event.code == 0)
            x = event.value;
        if (event.type == 3 && event.code == 1)
            y = event.value;
        if (event.type == 1 && event.code == 0x14a && event.value == 1)
            down = 1;
        if (event.type == 0 && down && x >= 0 && y >= 0) {
            if (previous_x < 0) {
                previous_x = x;
                previous_y = y;
            } else if (x > previous_x + 1000 && y > previous_y + 1000)
                moved = 1;
        }
        if (event.type == 1 && event.code == 0x14a && event.value == 0 && down && moved) {
            puts("TOUCH_PASS actual guest down, motion and release");
            return 0;
        }
    }
    fprintf(stderr, "TOUCH_FAIL down=%d moved=%d coordinates=%d,%d\n", down, moved, x, y);
    return 5;
}
#endif

#ifdef PODISH_DEVICE_NAVIGATION
static int check_navigation(int fd) {
    const uint16_t keys[] = {158, 172, 580};
    struct event {
        int64_t time[2];
        uint16_t type, code;
        int32_t value;
    } event;
    for (size_t i = 0; i < sizeof(keys) / sizeof(keys[0]); ++i) {
        for (int record = 0; record < 4; ++record) {
            struct pollfd p = {.fd = fd, .events = POLLIN};
            if (poll(&p, 1, 30000) != 1 || read(fd, &event, sizeof(event)) != sizeof(event))
                return 6;
            int sync = record % 2;
            if (event.type != (sync ? 0 : 1) || event.code != (sync ? 0 : keys[i]) ||
                event.value != (record == 0 ? 1 : 0))
                return 6;
        }
    }
    puts("NAVIGATION_PASS actual guest BACK, HOME and APP_SWITCH");
    return 0;
}
#endif

int main(int argc, char** argv) {
    const int w = property(argc, argv, "androidboot.redroid_width");
    const int h = property(argc, argv, "androidboot.redroid_height");
    const int fps = property(argc, argv, "androidboot.redroid_fps");
    const int dpi = property(argc, argv, "androidboot.redroid_dpi");
    if (!((w == 960 && h == 540) || (w == 540 && h == 960)) || (fps != 15 && fps != 30 && fps != 60) || dpi != 120) {
        fprintf(stderr, "Unexpected device profile %dx%d @%d dpi=%d\n", w, h, fps, dpi);
        return 1;
    }
    printf("Synthetic Android display probe %dx%d @%d dpi=%d\n", w, h, fps, dpi);
    fflush(stdout);
#ifdef PODISH_DEVICE_EXIT_ONLY
    return 0;
#endif
#ifdef PODISH_DEVICE_TOUCH
    int touch_fd = open("/dev/input/event2", O_RDONLY | O_NONBLOCK);
    if (touch_fd < 0) {
        perror("open touchscreen");
        return 5;
    }
#endif
#ifdef PODISH_DEVICE_NAVIGATION
    FILE* props = fopen("/system/build.prop", "r");
    char line[128];
    int host_navigation = 0;
    if (!props)
        return 6;
    while (fgets(line, sizeof(line), props)) {
        if (!strcmp(line, "qemu.hw.mainkeys=1\n"))
            host_navigation++;
        if (!strcmp(line, "qemu.hw.mainkeys=0\n"))
            return 6;
    }
    fclose(props);
    if (host_navigation != 1)
        return 6;
    int navigation_fd = open("/dev/input/event3", O_RDONLY | O_NONBLOCK);
    if (navigation_fd < 0) {
        perror("open navigation");
        return 6;
    }
#endif
    const int stride = w * 4, size = h * stride;
    int fd = memfd_create("podish-device-shm-probe", MFD_CLOEXEC);
    if (fd < 0 || ftruncate(fd, size) < 0) {
        perror("probe allocation");
        return 2;
    }
    puts("Probe allocated memfd.");
    fflush(stdout);
    uint32_t* pixels = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    if (pixels == MAP_FAILED) {
        perror("probe mmap");
        return 3;
    }
    puts("Probe mapped pixels.");
    fflush(stdout);
    for (int y = 0; y < h; ++y)
        for (int x = 0; x < w; ++x)
            pixels[y * w + x] = x < w / 3 ? 0xE94843 : x < w * 2 / 3 ? 0x56BF86 : 0x2B75DB;
    puts("Probe painted pixels; connecting to Wayland.");
    fflush(stdout);
    for (int attempt = 0; attempt < 20; ++attempt) {
        if (podish_wayland_ready() && podish_wayland_present_shm(fd, w, h, stride)) {
            puts("Synthetic Android Wayland frame submitted.");
            fflush(stdout);
#ifdef PODISH_DEVICE_TOUCH
            return check_touch(touch_fd);
#elif defined(PODISH_DEVICE_NAVIGATION)
            return check_navigation(navigation_fd);
#else
            sleep(90);
            return 0;
#endif
        }
        sleep(1);
    }
    perror("probe Wayland present");
    return 4;
}
