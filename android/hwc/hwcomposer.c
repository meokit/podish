/* Android 13 HWC1 display bridge for ReDroid's HWC2-on-1 service. */
#define _GNU_SOURCE
#include "pgr1_backing.h"
#include "podish_webgpu_buffer.h"
#include "vsync.h"
#include "wayland.h"

#include <android/log.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <hardware/gralloc.h>
#include <hardware/hwcomposer.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/system_properties.h>
#include <unistd.h>

#define LOG_TAG "PodishWaylandHwc"
#define PGR1 0x50475231
#define DEFAULT_GRALLOC_MAGIC 0x3141592
#define DRM_FOURCC(a, b, c, d) ((a) | ((b) << 8) | ((c) << 16) | ((d) << 24))

struct target {
    uint32_t width;
    uint32_t height;
    uint32_t stride;
    uint32_t format;
    bool prime;
    int fd;
    uint32_t offset;
    uint32_t mapped_size;
};

static void* stock_library;
static hwc_composer_device_1_t* stock_device;
static int (*stock_prepare)(hwc_composer_device_1_t*, size_t, hwc_display_contents_1_t**);
static int (*stock_set)(hwc_composer_device_1_t*, size_t, hwc_display_contents_1_t**);
static int (*stock_close)(hw_device_t*);
static const gralloc_module_t* gralloc;
static void* gralloc_library;
static unsigned frame_count;
static bool use_webgpu;
static bool direct_gpu_only;
static uint32_t pgr1_alignment;

static const gralloc_module_t* open_gralloc(void) {
    if (gralloc)
        return gralloc;
    char name[PROP_VALUE_MAX] = "redroid";
    __system_property_get("ro.hardware.gralloc", name);
    char path[256];
    snprintf(path, sizeof(path), "/vendor/lib64/hw/gralloc.%s.so", name);
    gralloc_library = dlopen(path, RTLD_NOW | RTLD_LOCAL);
    if (!gralloc_library) {
        __android_log_print(ANDROID_LOG_WARN, LOG_TAG, "Open %s: %s", path, dlerror());
        return NULL;
    }
    gralloc = dlsym(gralloc_library, HAL_MODULE_INFO_SYM_AS_STR);
    if (!gralloc || gralloc->common.tag != HARDWARE_MODULE_TAG || !gralloc->lock || !gralloc->unlock) {
        dlclose(gralloc_library);
        gralloc_library = NULL;
        gralloc = NULL;
    }
    return gralloc;
}

static bool target_info(const hwc_layer_1_t* layer, struct target* target) {
    const native_handle_t* handle = layer->handle;
    int width = layer->displayFrame.right - layer->displayFrame.left;
    int height = layer->displayFrame.bottom - layer->displayFrame.top;
    if (!handle || width <= 0 || height <= 0 || width > 8192 || height > 8192)
        return false;
    *target = (struct target){.width = (uint32_t)width,
                              .height = (uint32_t)height,
                              .stride = ((uint32_t)width + 1) / 2 * 8,
                              .format = HAL_PIXEL_FORMAT_RGBA_8888,
                              .fd = -1};
    if (handle->numFds == 1 && handle->numInts >= 8 && handle->data[1] == PGR1) {
        if (handle->version != sizeof(*handle) || handle->numInts != 8 || !pgr1_alignment || handle->data[2] < width ||
            handle->data[3] < height || handle->data[2] > 4096 || handle->data[3] > 4096 ||
            (handle->data[4] != HAL_PIXEL_FORMAT_RGBA_8888 && handle->data[4] != HAL_PIXEL_FORMAT_RGBX_8888 &&
             handle->data[4] != HAL_PIXEL_FORMAT_BGRA_8888))
            return false;
        uint64_t pitch = ((uint64_t)handle->data[2] * 4 + 255) & ~255ULL;
        uint64_t size = (pitch * handle->data[3] + pgr1_alignment - 1) & ~((uint64_t)pgr1_alignment - 1);
        struct stat st;
        if (!size || size > (32ULL << 20) || handle->data[5] != (int)(pitch / 4) || handle->data[6] != (int)pitch ||
            handle->data[7] != 0 || handle->data[8] != (int)size || fstat(handle->data[0], &st) < 0 ||
            st.st_size != (off_t)size)
            return false;
        target->format = (uint32_t)handle->data[4];
        target->stride = (uint32_t)handle->data[6];
        target->offset = (uint32_t)handle->data[7];
        target->fd = handle->data[0];
        target->mapped_size = (uint32_t)handle->data[8];
        target->prime = true;
    } else if (handle->numFds == 1 && handle->numInts >= 4 && handle->data[1] == DEFAULT_GRALLOC_MAGIC &&
               handle->data[3] > 0 && handle->data[4] >= 0) {
        target->fd = handle->data[0];
        target->mapped_size = (uint32_t)handle->data[3];
        target->offset = (uint32_t)handle->data[4];
    }
    return true;
}

static uint32_t fourcc(uint32_t format) {
    switch (format) {
    case HAL_PIXEL_FORMAT_RGBA_8888:
        return DRM_FOURCC('A', 'B', '2', '4');
    case HAL_PIXEL_FORMAT_RGBX_8888:
        return DRM_FOURCC('X', 'B', '2', '4');
    case HAL_PIXEL_FORMAT_BGRA_8888:
        return DRM_FOURCC('A', 'R', '2', '4');
    default:
        return 0;
    }
}

static bool wait_acquire(int fd) {
    if (fd < 0)
        return true;
    struct pollfd fence = {.fd = fd, .events = POLLIN};
    int rc;
    do {
        rc = poll(&fence, 1, 3000);
    } while (rc < 0 && errno == EINTR);
    return rc > 0 && (fence.revents & POLLIN) && !(fence.revents & (POLLERR | POLLNVAL));
}

/* The SHM path detaches the Android buffer's lifetime by making a copy after
 * its acquire fence. The Wayland buffer may then outlive this HWC set call. */
static bool present_shm(const hwc_layer_1_t* layer, const struct target* target) {
    if (!fourcc(target->format) || !wait_acquire(layer->acquireFenceFd))
        return false;
    const uint32_t width = target->width;
    const uint32_t height = target->height;
    uint32_t dst_stride = width * 4;
    size_t size = (size_t)dst_stride * height;
    int fd = memfd_create("podish-android-frame", MFD_CLOEXEC);
    if (fd < 0)
        return false;
    bool ok = false;
    if (ftruncate(fd, (off_t)size) != 0)
        goto done;
    void* dst = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    if (dst == MAP_FAILED)
        goto done;

    const void* src = NULL;
    void* mapping = MAP_FAILED;
    const gralloc_module_t* module = NULL;
    if (target->fd >= 0) {
        uint64_t end = (uint64_t)target->offset + (uint64_t)(height - 1) * target->stride + dst_stride;
        if (end > target->mapped_size)
            goto unmap;
        mapping = mmap(NULL, target->mapped_size, PROT_READ, MAP_SHARED, target->fd, 0);
        if (mapping != MAP_FAILED)
            src = (const uint8_t*)mapping + target->offset;
    } else if ((module = open_gralloc()) != NULL) {
        void* locked = NULL;
        int rc =
            module->lock(module, layer->handle, GRALLOC_USAGE_SW_READ_OFTEN, 0, 0, (int)width, (int)height, &locked);
        if (!rc)
            src = locked;
    }
    if (!src) {
        __android_log_print(ANDROID_LOG_WARN, LOG_TAG, "Could not map Android client target");
        goto unmap;
    }
    for (uint32_t y = 0; y < height; ++y) {
        const uint8_t* from = (const uint8_t*)src + (size_t)y * target->stride;
        uint8_t* to = (uint8_t*)dst + (size_t)y * dst_stride;
        if (target->format == HAL_PIXEL_FORMAT_BGRA_8888) {
            memcpy(to, from, dst_stride);
            continue;
        }
        for (uint32_t x = 0; x < width; ++x) {
            to[x * 4] = from[x * 4 + 2];
            to[x * 4 + 1] = from[x * 4 + 1];
            to[x * 4 + 2] = from[x * 4];
            to[x * 4 + 3] = 0xff;
        }
    }
    if (module)
        module->unlock(module, layer->handle);
    if (mapping != MAP_FAILED)
        munmap(mapping, target->mapped_size);
    ok = podish_wayland_present_shm(fd, width, height, dst_stride);

unmap:
    munmap(dst, size);
done:
    close(fd);
    return ok;
}

static int prepare(hwc_composer_device_1_t* device, size_t count, hwc_display_contents_1_t** displays) {
    int rc = stock_prepare(device, count, displays);
    hwc_display_contents_1_t* display = count > 0 ? displays[HWC_DISPLAY_PRIMARY] : NULL;
    if (!rc && display) {
        for (size_t i = 0; i < display->numHwLayers; ++i) {
            hwc_layer_1_t* layer = &display->hwLayers[i];
            if (layer->compositionType != HWC_FRAMEBUFFER_TARGET)
                layer->compositionType = HWC_FRAMEBUFFER;
        }
    }
    return rc;
}

static int present_webgpu(size_t count, hwc_display_contents_1_t** displays) {
    hwc_display_contents_1_t* primary = count > HWC_DISPLAY_PRIMARY ? displays[HWC_DISPLAY_PRIMARY] : NULL;
    int result = 0, retire = -1;
    if (primary && primary->numHwLayers) {
        const hwc_layer_1_t* target = &primary->hwLayers[primary->numHwLayers - 1];
        if (target->compositionType != HWC_FRAMEBUFFER_TARGET || !podish_webgpu_is_buffer(target->handle))
            result = -EINVAL;
        else if (!wait_acquire(target->acquireFenceFd))
            result = -ETIMEDOUT;
        else {
            struct podish_webgpu_buffer_request request = {.abi = PODISH_WEBGPU_BUFFER_ABI,
                                                           .op = PODISH_WEBGPU_BUFFER_PRESENT_ASYNC};
            const int fd = target->handle->data[PODISH_WEBGPU_BUFFER_FD];
            if (ioctl(fd, PODISH_WEBGPU_BUFFER_IOCTL, &request) == 0)
                retire = (int)request.buffer;
            else if (errno == EINVAL || errno == ENOTTY) {
                // Older WebGPU hosts finish synchronously.
                request.op = PODISH_WEBGPU_BUFFER_PRESENT;
                if (ioctl(fd, PODISH_WEBGPU_BUFFER_IOCTL, &request) < 0)
                    result = -errno;
            } else
                result = -errno;
            if (!result && (++frame_count == 1 || frame_count % 120 == 0))
                __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "Presented Android frame %u via WebGPU", frame_count);
        }
    }

    // The new WebGPU path returns the actual canvas sampling completion.
    for (size_t i = 0; i < count; ++i) {
        hwc_display_contents_1_t* display = displays[i];
        if (!display)
            continue;
        display->retireFenceFd = display == primary ? retire : -1;
        for (size_t j = 0; j < display->numHwLayers; ++j) {
            hwc_layer_1_t* layer = &display->hwLayers[j];
            if (layer->acquireFenceFd >= 0)
                close(layer->acquireFenceFd);
            layer->acquireFenceFd = -1;
            layer->releaseFenceFd = -1;
        }
    }
    return result;
}

static int present(hwc_composer_device_1_t* device, size_t count, hwc_display_contents_1_t** displays) {
    if (use_webgpu)
        return present_webgpu(count, displays);
    hwc_display_contents_1_t* display = count > 0 ? displays[HWC_DISPLAY_PRIMARY] : NULL;
    int retire = -1;
    bool submitted = false;
    bool lost_target = false;
    if (display && display->numHwLayers > 0) {
        hwc_layer_1_t* target_layer = &display->hwLayers[display->numHwLayers - 1];
        struct target target;
        if (target_layer->compositionType == HWC_FRAMEBUFFER_TARGET && target_info(target_layer, &target)) {
            uint32_t format = fourcc(target.format);
            lost_target = target.prime && podish_pgr1_backing_lost(target.fd);
            bool wayland_ready = !lost_target && podish_wayland_ready();
            if (!lost_target && wayland_ready && target.prime && format && podish_wayland_has_dmabuf()) {
                retire = podish_wayland_present_hwc_dmabuf(target.fd, target.width, target.height, target.stride,
                                                           target.offset, format, target_layer->acquireFenceFd);
                if (retire >= 0) {
                    if (target_layer->acquireFenceFd >= 0)
                        close(target_layer->acquireFenceFd);
                    // The guest fd already went to the Wayland consumer.
                    target_layer->acquireFenceFd = -1;
                    submitted = true;
                }
            }
            if (!submitted && wayland_ready && !direct_gpu_only && !target.prime)
                submitted = present_shm(target_layer, &target);
            if (submitted && (++frame_count == 1 || frame_count % 120 == 0))
                __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "Presented Android frame %u via %s %ux%u", frame_count,
                                    retire >= 0 ? "dma-buf" : "wl_shm", target.width, target.height);
        }
    }
    int rc = stock_set(device, count, displays);
    if (lost_target && !rc)
        rc = -EIO;
    if (direct_gpu_only && display && display->numHwLayers && !submitted) {
        // The direct profile has no CPU presentation relay. Preserve the
        // stock HWC descriptor cleanup, but report the failed GPU path.
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "Shared GPU target was not submitted via GPU dma-buf");
        if (!rc)
            rc = -EIO;
    }
    if (display) {
        if (display->retireFenceFd >= 0)
            close(display->retireFenceFd);
        // The stock HWC2-on-1 adapter defers this fence by one frame and
        // uses it for client-target reuse. The host completes it only for
        // the next attachment's physical outcome AND old BO safety.
        // Unavailable (including SHM fallback) is -1, not a fake timestamp.
        display->retireFenceFd = retire;
    }
    return rc;
}

static int device_close(hw_device_t* device) {
    podish_vsync_stop(stock_device);
    podish_wayland_close();
    if (gralloc_library)
        dlclose(gralloc_library);
    gralloc_library = NULL;
    gralloc = NULL;
    int rc = stock_close(device);
    stock_device = NULL;
    if (stock_library)
        dlclose(stock_library);
    stock_library = NULL;
    return rc;
}

static int device_open(const hw_module_t* module, const char* id, hw_device_t** device) {
    (void)module;
    if (stock_device)
        return -EBUSY;
    stock_library = dlopen("/vendor/lib64/hw/hwcomposer.redroid.so", RTLD_NOW | RTLD_LOCAL);
    if (!stock_library)
        return -ENOENT;
    const hw_module_t* stock_module = dlsym(stock_library, HAL_MODULE_INFO_SYM_AS_STR);
    if (!stock_module || !stock_module->methods || !stock_module->methods->open) {
        dlclose(stock_library);
        stock_library = NULL;
        return -EINVAL;
    }
    int rc = stock_module->methods->open(stock_module, id, device);
    if (rc) {
        dlclose(stock_library);
        stock_library = NULL;
        return rc;
    }
    uint32_t version = (*device)->version;
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "Opened ReDroid HWC version %#x", version);
    if ((version >> 24) != 1 || ((version >> 16) & 0xff) < 1) {
        (*device)->close(*device);
        dlclose(stock_library);
        stock_library = NULL;
        return -ENOTSUP;
    }
    stock_device = (hwc_composer_device_1_t*)*device;
    char gralloc_name[PROP_VALUE_MAX] = "";
    __system_property_get("ro.hardware.gralloc", gralloc_name);
    use_webgpu = strcmp(gralloc_name, "podish_webgpu") == 0;
    // PGR1 is backend-neutral: GL-only and Direct Vulkan use the exact
    // same no-CPU-relay display path.
    direct_gpu_only = strcmp(gralloc_name, "podish") == 0;
    pgr1_alignment = 0;
    if (direct_gpu_only) {
        int gpu = open("/dev/podish-gpu", O_RDWR | O_CLOEXEC);
        if (gpu >= 0) {
            if (ioctl(gpu, 0x8004b802UL, &pgr1_alignment) < 0 || (pgr1_alignment & (pgr1_alignment - 1)))
                pgr1_alignment = 0;
            close(gpu);
        }
    }
    stock_prepare = stock_device->prepare;
    stock_set = stock_device->set;
    stock_close = stock_device->common.close;
    stock_device->prepare = prepare;
    stock_device->set = present;
    stock_device->common.close = device_close;
    podish_vsync_start(stock_device);
    return 0;
}

static hw_module_methods_t methods = {.open = device_open};

__attribute__((visibility("default"))) hwc_module_t HAL_MODULE_INFO_SYM = {
    .common =
        {
            .tag = HARDWARE_MODULE_TAG,
            .module_api_version = HWC_MODULE_API_VERSION_0_1,
            .hal_api_version = HARDWARE_HAL_API_VERSION,
            .id = HWC_HARDWARE_MODULE_ID,
            .name = "Podish Wayland Hardware Composer",
            .author = "Podish",
            .methods = &methods,
        },
};
