#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/sync_file.h>
#include <poll.h>
#include <stdio.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>

#include <stdbool.h>
#include <stdint.h>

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
    int render = open("/dev/podish-gpu", O_RDWR | O_CLOEXEC);
    if (render < 0)
        return 1;
    bool ok = check_sync_merge(render);
    close(render);
    return ok ? 0 : 1;
}
