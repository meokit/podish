#ifndef PODISH_WEBGPU_BUFFER_H
#define PODISH_WEBGPU_BUFFER_H

#include <cutils/native_handle.h>
#include <stdint.h>

#define PODISH_WEBGPU_DEVICE "/dev/podish-angle-webgpu"
#define PODISH_WEBGPU_BUFFER_IOCTL 0xc0185049u
#define PODISH_WEBGPU_BUFFER_ABI 1u
#define PODISH_WEBGPU_BUFFER_LIMIT 4096
#define PODISH_WEBGPU_BUFFER_MAGIC 0x31475750 // PWG1

enum podish_webgpu_buffer_field {
    PODISH_WEBGPU_BUFFER_FD,
    PODISH_WEBGPU_BUFFER_SIGNATURE,
    PODISH_WEBGPU_BUFFER_WIDTH,
    PODISH_WEBGPU_BUFFER_HEIGHT,
    PODISH_WEBGPU_BUFFER_FORMAT,
    PODISH_WEBGPU_BUFFER_FIELDS,
};

enum podish_webgpu_buffer_command {
    PODISH_WEBGPU_BUFFER_ALLOCATE = 1,
    PODISH_WEBGPU_BUFFER_PRESENT = 3,
    PODISH_WEBGPU_BUFFER_PRESENT_ASYNC = 5, // returns a retire sync-file fd in buffer
};

struct podish_webgpu_buffer_request {
    uint32_t abi;
    uint32_t op;
    uint32_t buffer;
    uint32_t width;
    uint32_t height;
    uint32_t format;
};

static inline int podish_webgpu_is_buffer(const native_handle_t* handle) {
    return handle && handle->version == sizeof(*handle) && handle->numFds == 1 &&
           handle->numInts == PODISH_WEBGPU_BUFFER_FIELDS - 1 &&
           handle->data[PODISH_WEBGPU_BUFFER_SIGNATURE] == PODISH_WEBGPU_BUFFER_MAGIC &&
           handle->data[PODISH_WEBGPU_BUFFER_FD] >= 0 && handle->data[PODISH_WEBGPU_BUFFER_WIDTH] > 0 &&
           handle->data[PODISH_WEBGPU_BUFFER_WIDTH] <= PODISH_WEBGPU_BUFFER_LIMIT &&
           handle->data[PODISH_WEBGPU_BUFFER_HEIGHT] > 0 &&
           handle->data[PODISH_WEBGPU_BUFFER_HEIGHT] <= PODISH_WEBGPU_BUFFER_LIMIT;
}

#endif
