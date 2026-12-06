#include "android-window.h"
#include "podish_webgpu_buffer.h"
#include "transport.h"

#include <errno.h>
#include <hardware/gralloc.h>
#include <poll.h>
#include <stdlib.h>
#include <system/window.h>
#include <unistd.h>

struct pg_android_window {
    struct ANativeWindow* handle;
    struct ANativeWindowBuffer* acquired;
    int width;
    int height;
    int linear_format;
    bool native_fence;
};

struct pg_android_window* pg_android_window_open(void* native, int* width, int* height, int linear_format,
                                                 bool native_fence) {
    struct ANativeWindow* window = native;
    if (!window || window->common.magic != ANDROID_NATIVE_WINDOW_MAGIC || !window->common.incRef ||
        !window->common.decRef || !window->dequeueBuffer || !window->queueBuffer || !window->cancelBuffer ||
        !window->query || !window->perform || !window->setSwapInterval)
        return NULL;
    if (window->query(window, NATIVE_WINDOW_WIDTH, width) != 0 ||
        window->query(window, NATIVE_WINDOW_HEIGHT, height) != 0 || *width <= 0 || *height <= 0 ||
        *width > PODISH_WEBGPU_BUFFER_LIMIT || *height > PODISH_WEBGPU_BUFFER_LIMIT)
        return NULL;
    if (native_window_set_usage(window, GRALLOC_USAGE_HW_RENDER | GRALLOC_USAGE_HW_TEXTURE) != 0)
        return NULL;

    if (linear_format && native_window_set_buffers_format(window, linear_format) != 0)
        return NULL;

    struct pg_android_window* state = calloc(1, sizeof(*state));
    if (!state)
        return NULL;
    window->common.incRef(&window->common);
    state->handle = window;
    state->width = *width;
    state->height = *height;
    state->linear_format = linear_format;
    state->native_fence = native_fence;
    return state;
}

void pg_android_window_close(struct pg_android_window* window) {
    if (!window)
        return;
    if (window->acquired)
        window->handle->cancelBuffer(window->handle, window->acquired, -1);
    window->handle->common.decRef(&window->handle->common);
    free(window);
}

int pg_android_image_fd(const void* native) {
    const struct ANativeWindowBuffer* buffer = native;
    if (!buffer || buffer->common.magic != ANDROID_NATIVE_BUFFER_MAGIC || !podish_webgpu_is_buffer(buffer->handle) ||
        buffer->width != buffer->handle->data[PODISH_WEBGPU_BUFFER_WIDTH] ||
        buffer->height != buffer->handle->data[PODISH_WEBGPU_BUFFER_HEIGHT])
        return -EINVAL;
    return buffer->handle->data[PODISH_WEBGPU_BUFFER_FD];
}

int pg_android_import_linear_image(const void* native) {
    const struct ANativeWindowBuffer* buffer = native;
    const native_handle_t* h = buffer ? buffer->handle : NULL;
    if (!buffer || buffer->common.magic != ANDROID_NATIVE_BUFFER_MAGIC || !h || h->version != sizeof(*h) ||
        h->numFds != 1 || h->numInts != 8)
        return -EINVAL;
    return pg_gl(PG_IMPORT_ANDROID_BUFFER, pg_ptr(h), buffer->width, buffer->height, buffer->stride, buffer->format);
}

static int wait_acquire(int fd) {
    struct pollfd fence = {.fd = fd, .events = POLLIN};
    int ready;
    do {
        ready = poll(&fence, 1, 3000);
    } while (ready < 0 && errno == EINTR);
    return ready < 0                                                                             ? -errno
           : (ready == 1 && !(fence.revents & (POLLERR | POLLNVAL)) && (fence.revents & POLLIN)) ? 0
                                                                                                 : -ETIMEDOUT;
}

int pg_android_window_acquire(struct pg_android_window* window, uint32_t surface, int* width, int* height) {
    if (!window->acquired) {
        struct ANativeWindowBuffer* buffer;
        int fence = -1;
        int result = window->handle->dequeueBuffer(window->handle, &buffer, &fence);
        if (result < 0)
            return result;
        result = fence < 0 ? 0 : wait_acquire(fence);
        if (result < 0) {
            window->handle->cancelBuffer(window->handle, buffer, fence);
            return result;
        }
        if (fence >= 0)
            close(fence);

        if (window->linear_format) {
            // Forward only guest metadata and a handle address. The shared
            // C# PGR1 parser snapshots it through the guest MMU.
            const native_handle_t* h = buffer ? buffer->handle : NULL;
            if (!buffer || buffer->common.magic != ANDROID_NATIVE_BUFFER_MAGIC || !h || h->version != sizeof(*h) ||
                h->numFds != 1 || h->numInts != 8 || buffer->format != window->linear_format)
                result = -EINVAL;
            else
                result = pg_gl(PG_BIND_ANDROID_BUFFER, surface, pg_ptr(h), buffer->width, buffer->height,
                               buffer->stride, buffer->format);
        } else {
            const int fd = pg_android_image_fd(buffer);
            result = fd < 0 ? fd : pg_gl(PG_BIND_ANDROID_BUFFER, surface, fd);
        }
        if (result < 0) {
            window->handle->cancelBuffer(window->handle, buffer, -1);
            return result;
        }
        window->acquired = buffer;
        window->width = buffer->width;
        window->height = buffer->height;
    }
    *width = window->width;
    *height = window->height;
    return 0;
}

int pg_android_window_enqueue(struct pg_android_window* window, uint32_t surface) {
    if (!window->acquired)
        return -EINVAL;
    const int result = pg_gl(PG_FINISH_ANDROID_BUFFER, surface);
    if (result < 0)
        return result;
    struct ANativeWindowBuffer* buffer = window->acquired;
    window->acquired = NULL;
    // Both native and negotiated WebGPU submission return a typed fence.
    // Older synchronous Browser glue returns zero and queues -1.
    return window->handle->queueBuffer(window->handle, buffer,
                                       window->linear_format || window->native_fence ? result : -1);
}

int pg_android_window_swap_interval(struct pg_android_window* window, int interval) {
    return window->handle->setSwapInterval(window->handle, interval);
}
