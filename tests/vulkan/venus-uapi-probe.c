#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>

/* DRM_IOCTL_VERSION uses the guest's native size_t and pointer width. The
 * virtio-gpu requests use fixed-width structures on both supported guests. */
struct drm_version {
    int major, minor, patchlevel;
    size_t name_length;
    char* name;
    size_t date_length;
    char* date;
    size_t description_length;
    char* description;
};

struct virtgpu_getparam {
    uint64_t param;
    uint64_t value;
};

struct virtgpu_get_caps {
    uint32_t capset;
    uint32_t version;
    uint64_t address;
    uint32_t size;
    uint32_t padding;
};

int main(void) {
    int fd = open("/dev/dri/renderD129", O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        perror("open renderD129");
        return 1;
    }

    char name[16] = {0};
    struct drm_version version = {.name_length = sizeof(name), .name = name};
#if UINTPTR_MAX > UINT32_MAX
    if ((uintptr_t)&version <= UINT32_MAX || (uintptr_t)name <= UINT32_MAX) {
        fputs("expected LP64 test arguments above 4 GiB\n", stderr);
        return 1;
    }
#endif
    if (ioctl(fd, _IOWR('d', 0, struct drm_version), &version) < 0) {
        perror("DRM_IOCTL_VERSION");
        return 1;
    }
    if (version.name_length != strlen("virtio_gpu") || strcmp(name, "virtio_gpu") != 0) {
        fputs("unexpected DRM driver name\n", stderr);
        return 1;
    }

    const uint32_t venus_capset = 4;
    uint32_t capset_mask = 0;
    struct virtgpu_getparam parameter = {.param = 7, .value = (uintptr_t)&capset_mask};
    if (ioctl(fd, _IOWR('d', 0x43, struct virtgpu_getparam), &parameter) < 0) {
        perror("DRM_IOCTL_VIRTGPU_GETPARAM");
        return 1;
    }
    if ((capset_mask & (1u << venus_capset)) == 0) {
        fputs("Venus capset is absent\n", stderr);
        return 1;
    }

    uint8_t capset[256];
    struct virtgpu_get_caps caps = {
        .capset = venus_capset,
        .address = (uintptr_t)capset,
        .size = sizeof(capset),
    };
    if (ioctl(fd, _IOWR('d', 0x49, struct virtgpu_get_caps), &caps) < 0) {
        perror("DRM_IOCTL_VIRTGPU_GET_CAPS");
        return 1;
    }

    close(fd);
    puts("podish-venus-uapi-ready");
    return 0;
}
