#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/sync_file.h>
#include <poll.h>
#include <stdio.h>
#include <string.h>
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

static bool check_sync_merge(int render) {
    int inputs[] = {-1, -1, -1};
    int renamed = -1;
    int pair = -1;
    int merged = -1;
    bool ok = false;
    void* library = dlopen("libsync.so", RTLD_NOW | RTLD_LOCAL);
    int (*merge)(const char*, int, int) = library ? dlsym(library, "sync_merge") : NULL;
    if (!merge)
        goto done;
    for (size_t i = 0; i < sizeof(inputs) / sizeof(inputs[0]); ++i) {
        int original;
        if (ioctl(render, _IOR(0xb7, 1, int), &original) != 0)
            goto done;
        inputs[i] = dup(original);
        close(original);
        if (inputs[i] < 0)
            goto done;
    }

    struct sync_merge_data invalid = {.fd2 = inputs[1], .flags = 1};
    if (ioctl(inputs[0], SYNC_IOC_MERGE, &invalid) != -1 || errno != EINVAL)
        goto done;
    invalid.flags = 0;
    invalid.fd2 = -1;
    if (ioctl(inputs[0], SYNC_IOC_MERGE, &invalid) != -1 || errno != ENOENT)
        goto done;

    // libui uses a self-merge to rename a lone valid Android fence.
    renamed = merge("LayerRelease", inputs[0], inputs[0]);
    struct sync_file_info info = {0};
    if (renamed < 0 || ioctl(renamed, SYNC_IOC_FILE_INFO, &info) != 0 || strcmp(info.name, "LayerRelease") != 0 ||
        ioctl(render, _IOW(0xb7, 2, int), &renamed) != -1 || errno != EINVAL)
        goto done;
    pair = merge("RenderEngine", renamed, inputs[1]);
    if (pair < 0)
        goto done;
    merged = merge("BLAST", pair, inputs[2]);
    close(pair);
    pair = -1;
    close(renamed);
    renamed = -1;
    info = (struct sync_file_info){0};
    if (merged < 0 || !(fcntl(merged, F_GETFD) & FD_CLOEXEC) || ioctl(merged, SYNC_IOC_FILE_INFO, &info) != 0 ||
        strcmp(info.name, "BLAST") != 0 || info.status != 0)
        goto done;

    struct pollfd pending = {.fd = merged, .events = POLLIN};
    if (ioctl(render, _IOW(0xb7, 2, int), &inputs[0]) != 0 || ioctl(render, _IOW(0xb7, 2, int), &inputs[2]) != 0 ||
        poll(&pending, 1, 0) != 0 || ioctl(render, _IOW(0xb7, 2, int), &inputs[1]) != 0 ||
        poll(&pending, 1, 2000) != 1 || !(pending.revents & POLLIN))
        goto done;
    puts("Android libsync merged fences and retained poll readiness without granting signal rights");
    ok = true;

done:
    if (!ok)
        fprintf(stderr, "Android libsync merge failed: %s\n", strerror(errno));
    if (merged >= 0)
        close(merged);
    if (pair >= 0)
        close(pair);
    if (renamed >= 0)
        close(renamed);
    for (size_t i = 0; i < sizeof(inputs) / sizeof(inputs[0]); ++i) {
        if (inputs[i] >= 0)
            close(inputs[i]);
    }
    if (library)
        dlclose(library);
    return ok;
}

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
    if (render < 0 || !check_sync_merge(render) || ioctl(render, _IOWR(0xb7, 0x4b, struct context), &context) != 0 ||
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
