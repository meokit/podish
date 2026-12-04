#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <unistd.h>

struct draw_triangle {
    uint32_t abi;
    uint32_t reserved;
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

    args.abi = 1;
    args.foreground = 0xff0000ff;
    args.background = 0xffff0000;
    if (ioctl(fd, DRAW_TRIANGLE, &args) < 0) {
        if (errno == EOPNOTSUPP) {
            puts("ANGLE WebGPU renderer unavailable (EOPNOTSUPP)");
            return 77;
        }
        perror("ANGLE WebGPU draw ioctl");
        return 1;
    }
    close(fd);

    printf("ANGLE WebGPU ioctl center=%08x corner=%08x\n", args.center, args.corner);
    return args.center == args.foreground && args.corner == args.background ? 0 : 1;
}
