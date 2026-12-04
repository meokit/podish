#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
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

struct probe_memory {
    struct drm_version version;
    struct virtgpu_getparam parameter;
    struct virtgpu_get_caps caps;
    uint32_t capset_mask;
    char name[16];
    uint8_t capset[256];
};

static int check_version(int fd, struct probe_memory* memory, const char* driver) {
    memset(&memory->version, 0, sizeof(memory->version));
    memset(memory->name, 0, sizeof(memory->name));
    memory->version.name_length = sizeof(memory->name);
    memory->version.name = memory->name;
    if (ioctl(fd, _IOWR('d', 0, struct drm_version), &memory->version) < 0) {
        perror("DRM_IOCTL_VERSION");
        return 1;
    }
    if (memory->version.name_length != strlen(driver) || strcmp(memory->name, driver) != 0) {
        fputs("unexpected DRM driver name\n", stderr);
        return 1;
    }
    return 0;
}

int main(int argc, char** argv) {
#if UINTPTR_MAX > UINT32_MAX
    // Place both the ioctl arguments and their embedded pointers above 4 GiB.
    struct probe_memory* memory = mmap((void*)0x100100000ULL, 4096, PROT_READ | PROT_WRITE,
                                       MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    if (memory == MAP_FAILED) {
        perror("mmap high guest address");
        return 1;
    }
#else
    struct probe_memory local = {0};
    struct probe_memory* memory = &local;
#endif

    int fd = open("/dev/dri/renderD129", O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        perror("open renderD129");
        return 1;
    }

    if (check_version(fd, memory, "virtio_gpu") != 0)
        return 1;

    const uint32_t venus_capset = 4;
    memory->parameter.param = 7;
    memory->parameter.value = (uintptr_t)&memory->capset_mask;
    if (ioctl(fd, _IOWR('d', 0x43, struct virtgpu_getparam), &memory->parameter) < 0) {
        perror("DRM_IOCTL_VIRTGPU_GETPARAM");
        return 1;
    }
    if ((memory->capset_mask & (1u << venus_capset)) == 0) {
        fputs("Venus capset is absent\n", stderr);
        return 1;
    }

    memory->caps.capset = venus_capset;
    memory->caps.address = (uintptr_t)memory->capset;
    memory->caps.size = sizeof(memory->capset);
    if (ioctl(fd, _IOWR('d', 0x49, struct virtgpu_get_caps), &memory->caps) < 0) {
        perror("DRM_IOCTL_VIRTGPU_GET_CAPS");
        return 1;
    }

    close(fd);
    if (argc == 2 && strcmp(argv[1], "--kms") == 0) {
        fd = open("/dev/dri/card0", O_RDWR | O_CLOEXEC);
        if (fd < 0) {
            perror("open card0");
            return 1;
        }
        if (check_version(fd, memory, "podish") != 0)
            return 1;
        close(fd);
    }
#if UINTPTR_MAX > UINT32_MAX
    munmap(memory, 4096);
#endif
    puts("podish-venus-uapi-ready");
    return 0;
}
