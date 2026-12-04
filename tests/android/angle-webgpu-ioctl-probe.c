#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <unistd.h>

struct draw_triangle {
    uint32_t abi;
    uint32_t es_major;
    uint32_t foreground;
    uint32_t background;
    uint32_t center;
    uint32_t corner;
};

#define DRAW_TRIANGLE _IOWR('P', 0x48, struct draw_triangle)
_Static_assert(DRAW_TRIANGLE == 0xc0185048, "unexpected probe wire format");

int main(void) {
    int fd = open("/dev/podish-angle-webgpu", O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        perror("open ANGLE WebGPU probe device");
        return 1;
    }

    struct draw_triangle args = {0};
    if (ioctl(fd, _IO('P', 0x48), &args) != -1 || errno != ENOTTY) {
        fprintf(stderr, "Unexpected request was not rejected with ENOTTY\n");
        return 1;
    }
    if (ioctl(fd, DRAW_TRIANGLE, NULL) != -1 || errno != EFAULT) {
        fprintf(stderr, "Null packet was not rejected with EFAULT\n");
        return 1;
    }
    if (ioctl(fd, DRAW_TRIANGLE, &args) != -1 || errno != EINVAL) {
        fprintf(stderr, "Invalid ABI version was not rejected with EINVAL\n");
        return 1;
    }
    puts("ANGLE WebGPU ioctl ABI validation passed");

    const struct draw_triangle cases[] = {
        {1, 0, 0xff0000ff, 0xffff0000, 0, 0},
        {1, 2, 0xff40a80c, 0xff7020db, 0, 0},
        {1, 3, 0xff0000ff, 0xffff0000, 0, 0},
        {1, 3, 0xff40a80c, 0xff7020db, 0, 0},
    };
    for (unsigned i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        args = cases[i];
        if (ioctl(fd, DRAW_TRIANGLE, &args) < 0) {
            if (i == 0 && errno == EOPNOTSUPP) {
                puts("ANGLE WebGPU renderer unavailable (EOPNOTSUPP)");
                return 77;
            }
            perror("ANGLE WebGPU draw ioctl");
            return 1;
        }
        printf("ANGLE WebGPU ioctl GLES%u center=%08x corner=%08x\n", args.es_major ? args.es_major : 2, args.center,
               args.corner);
        if (args.center != args.foreground || args.corner != args.background)
            return 1;
    }
    close(fd);
    puts("ANGLE WebGPU ioctl GLES2/GLES3 readback passed");
    return 0;
}
