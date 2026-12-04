#include <fcntl.h>
#include <poll.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <unistd.h>

#include "wayland.h"

struct parameter {
    uint64_t key;
    uint64_t value;
};

struct context {
    uint32_t count;
    uint32_t padding;
    uint64_t parameters;
};

struct blob {
    uint32_t memory, flags, handle, resource;
    uint64_t size;
    uint32_t padding, command_size;
    uint64_t command, id;
};

struct prime {
    uint32_t handle;
    uint32_t flags;
    int fd;
};

int main(void) {
    int result = 1;
    int render = open("/dev/podish-vulkan", O_RDWR | O_CLOEXEC);
    int acquire = -1;
    int first = -1;
    int second = -1;
    enum { width = 32, height = 32, stride = width * 4, abgr8888 = 0x34324241 };
    const struct parameter capset = {1, 4};
    const struct context context = {.count = 1, .parameters = (uintptr_t)&capset};
    struct blob blob = {.memory = 2, .flags = 1, .size = 16384};
    struct prime prime = {.flags = O_CLOEXEC | O_RDWR, .fd = -1};
    if (render < 0 || ioctl(render, _IOWR(0xb7, 0x4b, struct context), &context) != 0 ||
        ioctl(render, _IOWR(0xb7, 0x4a, struct blob), &blob) != 0 || ioctl(render, _IOR(0xb7, 1, int), &acquire) != 0) {
        perror("Set up the Podish Vulkan test buffer and acquire fence");
        goto done;
    }
    prime.handle = blob.handle;
    if (ioctl(render, _IOWR(0xb7, 0x2d, struct prime), &prime) != 0 || !podish_wayland_ready() ||
        !podish_wayland_has_dmabuf()) {
        fprintf(stderr, "Wayland DMA-BUF setup failed\n");
        goto done;
    }

    first = podish_wayland_present_dmabuf(prime.fd, width, height, stride, 0, abgr8888, acquire);
    if (first < 0) {
        fprintf(stderr, "Could not submit the frame with the pending acquire fence\n");
        goto done;
    }
    // Let the server process the commit while its acquire fence is still pending.
    usleep(600000);
    if (ioctl(render, _IOW(0xb7, 2, int), &acquire) != 0) {
        perror("Signal the pending acquire fence");
        goto done;
    }
    second = podish_wayland_present_dmabuf(prime.fd, width, height, stride, 0, abgr8888, -1);
    struct pollfd release = {.fd = first, .events = POLLIN};
    if (second < 0 || poll(&release, 1, 4000) != 1 || !(release.revents & POLLIN) || !podish_wayland_ready()) {
        fprintf(stderr, "Wayland did not release the first frame after its replacement\n");
        goto done;
    }

    puts("Wayland accepted a pending acquire fence and released its frame");
    result = 0;

done:
    podish_wayland_close();
    if (second >= 0)
        close(second);
    if (first >= 0)
        close(first);
    if (prime.fd >= 0)
        close(prime.fd);
    if (acquire >= 0)
        close(acquire);
    if (render >= 0)
        close(render);
    return result;
}
