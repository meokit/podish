/* SPDX-License-Identifier: Apache-2.0 */
#include <errno.h>
#include <fcntl.h>
#include <hardware/gralloc.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>

#include "podish_webgpu_buffer.h"

_Static_assert(sizeof(struct podish_webgpu_buffer_request) == 24, "WebGPU buffer ioctl ABI");

static int validate_handle(const gralloc_module_t* module, buffer_handle_t handle) {
    (void)module;
    if (!podish_webgpu_is_buffer(handle))
        return -EINVAL;
    return fcntl(handle->data[PODISH_WEBGPU_BUFFER_FD], F_GETFD) < 0 ? -errno : 0;
}

static int validate_buffer_size(const gralloc_module_t* module, buffer_handle_t handle, uint32_t width, uint32_t height,
                                int32_t format, int usage, uint32_t stride) {
    const int result = validate_handle(module, handle);
    if (result)
        return result;
    if (format == HAL_PIXEL_FORMAT_IMPLEMENTATION_DEFINED)
        format = HAL_PIXEL_FORMAT_RGBA_8888;
    const int* data = handle->data;
    if (width > (uint32_t)data[PODISH_WEBGPU_BUFFER_WIDTH] || height > (uint32_t)data[PODISH_WEBGPU_BUFFER_HEIGHT] ||
        stride != (uint32_t)data[PODISH_WEBGPU_BUFFER_WIDTH] || format != data[PODISH_WEBGPU_BUFFER_FORMAT] ||
        (usage & (GRALLOC_USAGE_SW_READ_MASK | GRALLOC_USAGE_SW_WRITE_MASK | GRALLOC_USAGE_PROTECTED)))
        return -EINVAL;
    return 0;
}

static int transport_size(const gralloc_module_t* module, buffer_handle_t handle, uint32_t* fds, uint32_t* ints) {
    if (!fds || !ints)
        return -EINVAL;
    const int result = validate_handle(module, handle);
    if (result)
        return result;
    *fds = handle->numFds;
    *ints = handle->numInts;
    return 0;
}

static int allocate(alloc_device_t* dev, int width, int height, int format, int usage, buffer_handle_t* out,
                    int* stride) {
    (void)dev;
    if (!out || !stride || width <= 0 || height <= 0 || width > PODISH_WEBGPU_BUFFER_LIMIT ||
        height > PODISH_WEBGPU_BUFFER_LIMIT)
        return -EINVAL;
    if (usage & (GRALLOC_USAGE_SW_READ_MASK | GRALLOC_USAGE_SW_WRITE_MASK | GRALLOC_USAGE_PROTECTED))
        return -EOPNOTSUPP;
    if (format == HAL_PIXEL_FORMAT_IMPLEMENTATION_DEFINED)
        format = HAL_PIXEL_FORMAT_RGBA_8888;
    if (format != HAL_PIXEL_FORMAT_RGBA_8888 && format != HAL_PIXEL_FORMAT_RGBX_8888)
        return -EOPNOTSUPP;

    native_handle_t* handle = calloc(1, sizeof(*handle) + PODISH_WEBGPU_BUFFER_FIELDS * sizeof(int));
    if (!handle)
        return -ENOMEM;
    const int fd = open(PODISH_WEBGPU_DEVICE, O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        const int error = -errno;
        free(handle);
        return error;
    }
    struct podish_webgpu_buffer_request request = {
        .abi = PODISH_WEBGPU_BUFFER_ABI,
        .op = PODISH_WEBGPU_BUFFER_ALLOCATE,
        .width = width,
        .height = height,
        .format = format,
    };
    if (ioctl(fd, PODISH_WEBGPU_BUFFER_IOCTL, &request) < 0) {
        const int error = -errno;
        close(fd);
        free(handle);
        return error;
    }

    handle->version = sizeof(*handle);
    handle->numFds = 1;
    handle->numInts = PODISH_WEBGPU_BUFFER_FIELDS - 1;
    handle->data[PODISH_WEBGPU_BUFFER_FD] = fd;
    handle->data[PODISH_WEBGPU_BUFFER_SIGNATURE] = PODISH_WEBGPU_BUFFER_MAGIC;
    handle->data[PODISH_WEBGPU_BUFFER_WIDTH] = width;
    handle->data[PODISH_WEBGPU_BUFFER_HEIGHT] = height;
    handle->data[PODISH_WEBGPU_BUFFER_FORMAT] = format;
    *out = handle;
    *stride = width;
    return 0;
}

static int deallocate(alloc_device_t* dev, buffer_handle_t handle) {
    (void)dev;
    if (!podish_webgpu_is_buffer(handle))
        return -EINVAL;
    close(handle->data[PODISH_WEBGPU_BUFFER_FD]);
    free((native_handle_t*)handle);
    return 0;
}

static int lock_buffer(const gralloc_module_t* module, buffer_handle_t handle, int usage, int left, int top, int width,
                       int height, void** address) {
    (void)module;
    (void)handle;
    (void)usage;
    (void)left;
    (void)top;
    (void)width;
    (void)height;
    (void)address;
    return -EOPNOTSUPP;
}

static int unlock_buffer(const gralloc_module_t* module, buffer_handle_t handle) {
    (void)module;
    (void)handle;
    return -EOPNOTSUPP;
}

static int close_device(hw_device_t* dev) {
    free(dev);
    return 0;
}

static int open_device(const hw_module_t* module, const char* name, hw_device_t** out) {
    if (!out || !name || strcmp(name, GRALLOC_HARDWARE_GPU0) != 0)
        return -EINVAL;
    alloc_device_t* dev = calloc(1, sizeof(*dev));
    if (!dev)
        return -ENOMEM;
    dev->common.tag = HARDWARE_DEVICE_TAG;
    dev->common.version = GRALLOC_DEVICE_API_VERSION_0_1;
    dev->common.module = (hw_module_t*)module;
    dev->common.close = close_device;
    dev->alloc = allocate;
    dev->free = deallocate;
    *out = &dev->common;
    return 0;
}

static hw_module_methods_t methods = {.open = open_device};

__attribute__((visibility("default"))) gralloc_module_t HAL_MODULE_INFO_SYM = {
    .common =
        {
            .tag = HARDWARE_MODULE_TAG,
            .module_api_version = GRALLOC_MODULE_API_VERSION_0_2,
            .hal_api_version = HARDWARE_HAL_API_VERSION,
            .id = GRALLOC_HARDWARE_MODULE_ID,
            .name = "Podish WebGPU gralloc",
            .author = "Podish",
            .methods = &methods,
        },
    .registerBuffer = validate_handle,
    .unregisterBuffer = validate_handle,
    .lock = lock_buffer,
    .unlock = unlock_buffer,
    .getTransportSize = transport_size,
    .validateBufferSize = validate_buffer_size,
};
