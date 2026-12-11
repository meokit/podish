/* Build with the Android API 33 NDK and run as /init in Podish Browser. */
#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <unistd.h>

#define DISPLAY_IOCTL 0xc0185049u

static int display_call(int fd, uint32_t op, uint32_t first, uint32_t second, uint32_t format) {
    uint32_t packet[6] = {1, op, 0, first, second, format};
    if (ioctl(fd, DISPLAY_IOCTL, packet) == 0)
        return 0;
    fprintf(stderr, "GPU display operation %u: errno %d\n", op, errno);
    return -1;
}

int main(void) {
    int fd = open("/dev/podish-angle-webgpu", O_RDWR | O_CLOEXEC);
    if (fd < 0 || display_call(fd, 1, 128, 128, 1))
        return 1;
    // HWC receives a duplicate of the gralloc buffer FD.
    int present_fd = dup(fd);
    if (present_fd < 0)
        return 2;
    if (display_call(fd, 2, 0xff0000ff, 0xffff0000, 0) || display_call(present_fd, 3, 0, 0, 0) ||
        display_call(fd, 2, 0xff40a80c, 0xff7020db, 0))
        return 3;
    close(fd);
    if (display_call(present_fd, 3, 0, 0, 0))
        return 4;
    close(present_fd);
    puts("Android GPU presentation passed without pixel readback");
    return 0;
}
