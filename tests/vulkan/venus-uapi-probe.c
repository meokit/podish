#include <errno.h>
#include <fcntl.h>
#include <poll.h>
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

struct context_parameter {
    uint64_t key, value;
};
struct context_init {
    uint32_t count, padding;
    uint64_t parameters;
};
struct resource_blob {
    uint32_t memory, flags, handle, resource;
    uint64_t size;
    uint32_t padding, command_size;
    uint64_t command, blob_id;
    uint32_t hints, padding2;
};
struct resource_map {
    uint64_t offset;
    uint32_t handle, padding;
};
struct execbuffer {
    uint32_t flags, size;
    uint64_t command, handles;
    uint32_t handle_count;
    int32_t fence_fd;
    uint32_t ring, padding;
};

#define PODISH_VULKAN 0xb7
#define PODISH_VULKAN_VERSION _IOR(PODISH_VULKAN, 0, uint32_t)
#define PODISH_VULKAN_CREATE_RELEASE_FENCE _IOR(PODISH_VULKAN, 1, int32_t)
#define PODISH_VULKAN_SIGNAL_RELEASE_FENCE _IOW(PODISH_VULKAN, 2, int32_t)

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

static int check_direct(struct probe_memory* memory) {
    const int fd = open("/dev/podish-vulkan", O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        perror("open podish-vulkan");
        return 1;
    }
    uint32_t version = 0;
    if (ioctl(fd, PODISH_VULKAN_VERSION, &version) != 0 || version != 1) {
        fputs("could not negotiate Podish Vulkan transport version 1\n", stderr);
        return 1;
    }
    errno = 0;
    if (ioctl(fd, _IOWR('d', 0x49, struct virtgpu_get_caps), &memory->caps) != -1 || errno != ENOTTY) {
        fputs("Podish Vulkan device accepted a DRM request\n", stderr);
        return 1;
    }
    memset(memory->capset, 0, sizeof(memory->capset));
    if (ioctl(fd, _IOWR(PODISH_VULKAN, 0x49, struct virtgpu_get_caps), &memory->caps) != 0 || memory->capset[0] == 0) {
        fputs("could not obtain the Podish Vulkan Venus capset\n", stderr);
        return 1;
    }
    const struct context_parameter parameter = {1, 4}; // Venus capset
    struct context_init context = {1, 0, (uintptr_t)&parameter};
    if (ioctl(fd, _IOWR(PODISH_VULKAN, 0x4b, struct context_init), &context) != 0) {
        perror("initialize Podish Vulkan context");
        return 1;
    }
    uint32_t blob_alignment = 0;
    struct virtgpu_getparam alignment = {9, (uintptr_t)&blob_alignment};
    if (ioctl(fd, _IOWR(PODISH_VULKAN, 0x43, struct virtgpu_getparam), &alignment) != 0 || blob_alignment < 4096 ||
        (blob_alignment & (blob_alignment - 1)) != 0) {
        fputs("could not obtain the Podish Vulkan blob alignment\n", stderr);
        return 1;
    }
    struct resource_blob blob = {
        .memory = 2, .flags = 1, .size = blob_alignment}; // Host3D shared memory with blob ID zero
    if (ioctl(fd, _IOWR(PODISH_VULKAN, 0x4a, struct resource_blob), &blob) != 0) {
        perror("create Podish Vulkan shared blob");
        return 1;
    }
    struct resource_map map = {.handle = blob.handle};
    if (ioctl(fd, _IOWR(PODISH_VULKAN, 0x41, struct resource_map), &map) != 0) {
        perror("get Podish Vulkan mapping offset");
        return 1;
    }
    volatile uint32_t* shared = mmap(NULL, blob.size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, map.offset);
    if (shared == MAP_FAILED) {
        perror("map Podish Vulkan shared blob");
        return 1;
    }
    const volatile uint32_t* view = mmap(NULL, blob.size, PROT_READ, MAP_SHARED, fd, map.offset);
    shared[0] = 0x12345678u;
    if (view == MAP_FAILED || view[0] != 0x12345678u) {
        fputs("Podish Vulkan mappings did not share their backing\n", stderr);
        return 1;
    }
    struct execbuffer submit = {.flags = 2, .fence_fd = -1}; // Request an output fence on the control ring.
    if (ioctl(fd, _IOWR(PODISH_VULKAN, 0x42, struct execbuffer), &submit) != 0) {
        perror("submit Podish Vulkan fence");
        return 1;
    }
    struct pollfd fence = {.fd = submit.fence_fd, .events = POLLIN};
    if (poll(&fence, 1, 5000) != 1 || !(fence.revents & POLLIN)) {
        fputs("Podish Vulkan renderer did not retire the fence\n", stderr);
        return 1;
    }
    errno = 0;
    if (ioctl(fd, PODISH_VULKAN_SIGNAL_RELEASE_FENCE, &submit.fence_fd) != -1 || errno != EINVAL) {
        fputs("Podish allowed the guest to signal a renderer fence\n", stderr);
        return 1;
    }
    close(submit.fence_fd);
    int32_t release_fd;
    if (ioctl(fd, PODISH_VULKAN_CREATE_RELEASE_FENCE, &release_fd) != 0) {
        perror("create Podish release fence");
        return 1;
    }
    int32_t writer = dup(release_fd);
    fence = (struct pollfd){.fd = release_fd, .events = POLLIN};
    if (writer == -1 || poll(&fence, 1, 0) != 0 || ioctl(fd, PODISH_VULKAN_SIGNAL_RELEASE_FENCE, &writer) != 0 ||
        poll(&fence, 1, 0) != 1 || !(fence.revents & POLLIN)) {
        fputs("Podish release fence did not signal through its duplicate FD\n", stderr);
        return 1;
    }
    close(writer);
    close(release_fd);
    munmap((void*)view, blob.size);
    munmap((void*)shared, blob.size);
    close(fd);
    puts("podish-vulkan-direct-ready");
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

    uint32_t direct_version = 0;
    errno = 0;
    if (ioctl(fd, PODISH_VULKAN_VERSION, &direct_version) != -1 || errno != ENOTTY) {
        fputs("virtio-gpu device accepted the private transport request\n", stderr);
        return 1;
    }
    close(fd);
    for (int option = 1; option < argc; ++option) {
        if (strcmp(argv[option], "--direct") == 0) {
            if (check_direct(memory) != 0)
                return 1;
            continue;
        }
        if (strcmp(argv[option], "--kms") != 0) {
            fputs("expected --kms or --direct\n", stderr);
            return 1;
        }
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
