// Synthetic /init for the Android device GUI smoke test; no Android user data.
// Exercises the actual Android HWC SHM client with boot profile dimensions.
#define _GNU_SOURCE
#include "wayland.h"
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

int main(int argc, char** argv) {
    const int w = property(argc, argv, "androidboot.redroid_width");
    const int h = property(argc, argv, "androidboot.redroid_height");
    const int fps = property(argc, argv, "androidboot.redroid_fps");
    const int dpi = property(argc, argv, "androidboot.redroid_dpi");
    if (!((w == 540 && h == 320) || (w == 320 && h == 540)) || (fps != 15 && fps != 30) || dpi != 120) {
        fprintf(stderr, "Unexpected device profile %dx%d @%d dpi=%d\n", w, h, fps, dpi);
        return 1;
    }
    printf("Synthetic Android display probe %dx%d @%d dpi=%d\n", w, h, fps, dpi);
    fflush(stdout);
#ifdef PODISH_DEVICE_EXIT_ONLY
    return 0;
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
            sleep(90);
            return 0;
        }
        sleep(1);
    }
    perror("probe Wayland present");
    return 4;
}
