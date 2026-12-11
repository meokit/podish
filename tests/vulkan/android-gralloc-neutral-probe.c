// Actual Bionic gralloc without a Vulkan loader, HAL, or /dev Vulkan.
// Shared allocator is the only native graphics device needed here.
#include <dlfcn.h>
#include <fcntl.h>
#include <hardware/gralloc.h>
#include <stdint.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/stat.h>
#include <unistd.h>

static void line(const char* text) {
    write(1, text, strlen(text));
    write(1, "\n", 1);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            line("FAIL: " #x);                                                                                         \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
int main(void) {
    CHECK(open("/dev/podish-vulkan-direct", O_RDWR) < 0);
    CHECK(!dlopen("libvulkan.so", RTLD_NOW));
    int gpu = open("/dev/podish-gpu", O_RDWR);
    CHECK(gpu >= 0);
    uint32_t alignment = 0;
    CHECK(ioctl(gpu, 0x8004b802UL, &alignment) == 0 && alignment && !(alignment & (alignment - 1)));
    close(gpu);
    void* lib = dlopen("/vendor/lib64/hw/gralloc.podish.so", RTLD_NOW);
    CHECK(lib);
    gralloc_module_t* module = dlsym(lib, "HMI");
    alloc_device_t* device = NULL;
    CHECK(module && module->common.methods->open(&module->common, GRALLOC_HARDWARE_GPU0, (hw_device_t**)&device) == 0 &&
          device);
    const int formats[] = {HAL_PIXEL_FORMAT_RGBA_8888, HAL_PIXEL_FORMAT_RGBX_8888, HAL_PIXEL_FORMAT_BGRA_8888,
                           HAL_PIXEL_FORMAT_IMPLEMENTATION_DEFINED};
    const int widths[] = {1, 65, 37, 101};
    const int heights[] = {3, 19, 129, 7};
    for (unsigned i = 0; i < 4; ++i) {
        buffer_handle_t handle = NULL;
        int stride = 0;
        int width = widths[i], height = heights[i], format = formats[i];
        CHECK(!device->alloc(device, width, height, format,
                             GRALLOC_USAGE_HW_RENDER | GRALLOC_USAGE_HW_TEXTURE | GRALLOC_USAGE_SW_READ_OFTEN, &handle,
                             &stride));
        CHECK(handle && handle->version == sizeof(*handle) && handle->numFds == 1 && handle->numInts == 8);
        uint32_t pitch = ((uint32_t)width * 4 + 255) & ~255u;
        uint32_t size = (pitch * height + alignment - 1) & ~(alignment - 1);
        CHECK(handle->data[1] == 0x50475231 && handle->data[2] == width && handle->data[3] == height);
        CHECK(handle->data[4] ==
              (format == HAL_PIXEL_FORMAT_IMPLEMENTATION_DEFINED ? HAL_PIXEL_FORMAT_RGBA_8888 : format));
        CHECK(stride == (int)pitch / 4 && handle->data[5] == stride && handle->data[6] == (int)pitch &&
              handle->data[7] == 0 && handle->data[8] == (int)size);
        struct stat st;
        CHECK(!fstat(handle->data[0], &st) && st.st_size == (off_t)size);
        CHECK(!module->registerBuffer(module, handle));
        CHECK(module->validateBufferSize &&
              !module->validateBufferSize(module, handle, width, height, format, GRALLOC_USAGE_SW_READ_OFTEN, stride));
        CHECK(module->validateBufferSize(module, handle, width, height, format, GRALLOC_USAGE_SW_WRITE_OFTEN, stride) <
              0);
        void* p = NULL;
        CHECK(module->lock(module, handle, GRALLOC_USAGE_SW_WRITE_OFTEN, 0, 0, width, height, &p) < 0);
        CHECK(!module->lock(module, handle, GRALLOC_USAGE_SW_READ_OFTEN, 0, 0, width, height, &p) && p);
        const unsigned char* bytes = p;
        for (unsigned y = 0; y < (unsigned)height; ++y)
            for (unsigned x = 0; x < (unsigned)width * 4; ++x)
                CHECK(bytes[y * pitch + x] == 0);
        CHECK(!module->unlock(module, handle));
        CHECK(!module->unregisterBuffer(module, handle));
        // Metadata cannot retain a non-canonical driver-specific pitch.
        native_handle_t* writable = (native_handle_t*)handle;
        writable->data[6] += 4;
        CHECK(module->registerBuffer(module, handle) < 0);
        writable->data[6] -= 4;
        CHECK(!device->free(device, handle));
    }
    buffer_handle_t invalid = NULL;
    int stride = 0;
    CHECK(device->alloc(device, 4097, 1, HAL_PIXEL_FORMAT_RGBA_8888, GRALLOC_USAGE_HW_RENDER, &invalid, &stride) < 0);
    CHECK(device->alloc(device, 4096, 4096, HAL_PIXEL_FORMAT_RGBA_8888, GRALLOC_USAGE_HW_RENDER, &invalid, &stride) <
          0);
    CHECK(device->alloc(device, 32, 32, HAL_PIXEL_FORMAT_RGB_565, GRALLOC_USAGE_HW_RENDER, &invalid, &stride) < 0);
    CHECK(device->alloc(device, 32, 32, HAL_PIXEL_FORMAT_RGBA_8888, GRALLOC_USAGE_SW_WRITE_OFTEN, &invalid, &stride) <
          0);
    CHECK(!device->common.close(&device->common));
    line("PASS: actual no-Vulkan Bionic gralloc: RGBA/RGBX/BGRA/IMPLEMENTATION_DEFINED odd sizes, canonical "
         "pitch/size, read-only mapping and limits");
    return 0;
}
