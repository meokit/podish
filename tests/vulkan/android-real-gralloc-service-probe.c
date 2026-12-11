// Real Android service graph probe: public AHardwareBuffer allocation crosses
// registered HIDL allocator and mapper. Private native_buffer import is used
// only for this diagnostic, not a replacement for stock swapchain ownership.
#define VK_USE_PLATFORM_ANDROID_KHR
#include "direct-hal-abi.h"
#include "wayland.h"
#include <android/hardware_buffer.h>
#include <dlfcn.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>
#include <vulkan/vulkan.h>

#include "shaders/triangle-spirv.h"
static void line(const char* s) {
    puts(s);
    fflush(stdout);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL line %d: %s\n", __LINE__, #x);                                                       \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define VK_CHECK(x)                                                                                                    \
    do {                                                                                                               \
        VkResult rc = (x);                                                                                             \
        if (rc != VK_SUCCESS) {                                                                                        \
            fprintf(stderr, "FAIL line %d: %s => %d\n", __LINE__, #x, rc);                                             \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define LOAD(name)                                                                                                     \
    PFN_##name name = (PFN_##name)dlsym(loader, #name);                                                                \
    CHECK(name)
#include "android-stock-native-color-draw.h"

struct pgr1 {
    int version, numFds, numInts, data[9];
};
struct swapchain_usage {
    VkStructureType sType;
    const void* pNext;
    uint32_t usage;
};
struct native_buffer {
    VkStructureType sType;
    const void* pNext;
    const struct pgr1* handle;
    int stride, format, usage;
    uint64_t consumer, producer;
};
_Static_assert(sizeof(struct native_buffer) == 56, "Android LP64 native buffer");

struct service_buffer {
    AHardwareBuffer* ahb;
    AHardwareBuffer_Desc desc;
    const struct pgr1* handle;
    VkImage image;
    int retire;
};

static int allocate_service_buffer(struct service_buffer* buffer, int readback,
                                   const struct pgr1* (*getHandle)(const AHardwareBuffer*)) {
    buffer->desc = (AHardwareBuffer_Desc){.width = 32,
                                          .height = 32,
                                          .layers = 1,
                                          .format = AHARDWAREBUFFER_FORMAT_R8G8B8A8_UNORM,
                                          .usage = AHARDWAREBUFFER_USAGE_GPU_COLOR_OUTPUT |
                                                   AHARDWAREBUFFER_USAGE_GPU_SAMPLED_IMAGE |
                                                   (readback ? AHARDWAREBUFFER_USAGE_CPU_READ_OFTEN : 0)};
    buffer->retire = -1;
    line("Calling actual AHardwareBuffer_allocate via registered allocator/mapper");
    int rc = AHardwareBuffer_allocate(&buffer->desc, &buffer->ahb);
    printf("AHardwareBuffer_allocate=%d\n", rc);
    CHECK(!rc && buffer->ahb);
    AHardwareBuffer_describe(buffer->ahb, &buffer->desc);
    AHardwareBuffer_Desc desc = buffer->desc;
    printf("Actual allocation usage=%#llx stride=%u\n", (unsigned long long)desc.usage, desc.stride);
    CHECK(desc.width == 32 && desc.height == 32 && desc.stride >= 32 && desc.format == 1 &&
          desc.usage == (readback ? 0x303u : 0x300u));
    const struct pgr1* handle = getHandle(buffer->ahb);
    CHECK(handle && handle->version == 12 && handle->numFds == 1 && handle->numInts == 8 &&
          handle->data[1] == 0x50475231);
    CHECK(handle->data[2] == 32 && handle->data[3] == 32 && handle->data[4] == 1 &&
          handle->data[5] == (int)desc.stride && handle->data[6] == (int)desc.stride * 4 && handle->data[7] == 0 &&
          handle->data[8] > 0);
    buffer->handle = handle;
    line("PASS: real HIDL allocator and mapper transported independent PGR1");
    return 0;
}

int main(int argc, char** argv) {
    setvbuf(stdout, NULL, _IONBF, 0);
    int present = argc == 2 && strcmp(argv[1], "--present") == 0;
    int orientation = argc == 2 && strcmp(argv[1], "--orientation") == 0;
    CHECK(argc == 1 || present || orientation);
    void* nativewindow = dlopen("libnativewindow.so", RTLD_NOW | RTLD_LOCAL);
    CHECK(nativewindow);
    const struct pgr1* (*getHandle)(const AHardwareBuffer*) = dlsym(nativewindow, "AHardwareBuffer_getNativeHandle");
    CHECK(getHandle);
    struct service_buffer buffers[2] = {0};
    unsigned total = present ? 2u : 1u;
    for (unsigned i = 0; i < total; ++i)
        CHECK(!allocate_service_buffer(&buffers[i], !present, getHandle));
    void* loader = dlopen("libvulkan.so", RTLD_NOW | RTLD_LOCAL);
    CHECK(loader);
    VkInstance instance = NULL;
    const char* ie[] = {VK_KHR_SURFACE_EXTENSION_NAME, VK_KHR_ANDROID_SURFACE_EXTENSION_NAME};
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_0};
    VkInstanceCreateInfo ici = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO,
                                .pApplicationInfo = &app,
                                .enabledExtensionCount = 2,
                                .ppEnabledExtensionNames = ie};
    VK_CHECK(vkCreateInstance(&ici, NULL, &instance));
    VkPhysicalDevice physical = NULL;
    uint32_t count = 1;
    VkResult en = vkEnumeratePhysicalDevices(instance, &count, &physical);
    CHECK((en == VK_SUCCESS || en == VK_INCOMPLETE) && physical && count == 1);
    VkQueueFamilyProperties families[64];
    count = 64;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &count, families);
    CHECK(count <= 64);
    uint32_t family = 0;
    while (family < count && !(families[family].queueFlags & VK_QUEUE_GRAPHICS_BIT))
        ++family;
    CHECK(family < count);
    float pri = 1;
    const char* de = VK_KHR_SWAPCHAIN_EXTENSION_NAME;
    VkDeviceQueueCreateInfo qci = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                   .queueFamilyIndex = family,
                                   .queueCount = 1,
                                   .pQueuePriorities = &pri};
    VkDeviceCreateInfo dci = {.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                              .queueCreateInfoCount = 1,
                              .pQueueCreateInfos = &qci,
                              .enabledExtensionCount = 1,
                              .ppEnabledExtensionNames = &de};
    VkDevice device = NULL;
    VK_CHECK(vkCreateDevice(physical, &dci, NULL, &device));
    VkQueue queue = NULL;
    vkGetDeviceQueue(device, family, 0, &queue);
    CHECK(queue);
    // Use the same SP-HAL load path as Android stock hardware loader.
    void* vndk = dlopen("libvndksupport.so", RTLD_NOW | RTLD_LOCAL);
    CHECK(vndk);
    void* (*loadHal)(const char*, int) = dlsym(vndk, "android_load_sphal_library");
    CHECK(loadHal);
    void* halLib = loadHal("/vendor/lib64/hw/vulkan.podish-direct.so", RTLD_NOW | RTLD_LOCAL);
    CHECK(halLib);
    struct hal_module* module = dlsym(halLib, "HMI");
    struct hal_device* hal = NULL;
    CHECK(module && module->methods->open(module, "vk0", (struct hal_device_common**)&hal) == 0 && hal);
    PFN_vkGetDeviceProcAddr get = (PFN_vkGetDeviceProcAddr)hal->get((VkInstance)device, "vkGetDeviceProcAddr");
    CHECK(get);
    PFN_vkCreateImage create = (PFN_vkCreateImage)get(device, "vkCreateImage");
    PFN_vkDestroyImage destroy = (PFN_vkDestroyImage)get(device, "vkDestroyImage");
    typedef VkResult (*Acquire)(VkDevice, VkImage, int, VkSemaphore, VkFence);
    typedef VkResult (*Release)(VkQueue, uint32_t, const VkSemaphore*, VkImage, int*);
    Acquire acquire = (Acquire)get(device, "vkAcquireImageANDROID");
    Release release = (Release)get(device, "vkQueueSignalReleaseImageANDROID");
    CHECK(create && destroy && acquire && release);
    for (unsigned i = 0; i < total; ++i) {
        struct service_buffer* buffer = &buffers[i];
        struct swapchain_usage swap = {.sType = (VkStructureType)1000010001};
        // Actual stock GrallocUsageConversion: SW_READ_OFTEN 3 ->
        // CPU_READ_OFTEN 6 in both masks; GPU bits split.
        uint64_t read = present ? 0u : 6u;
        struct native_buffer native = {.sType = (VkStructureType)1000010000,
                                       .pNext = &swap,
                                       .handle = buffer->handle,
                                       .stride = (int)buffer->desc.stride,
                                       .format = 1,
                                       .usage = (int)buffer->desc.usage,
                                       .consumer = 0x100u | read,
                                       .producer = 0x200u | read};
        VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                                .pNext = &native,
                                .imageType = VK_IMAGE_TYPE_2D,
                                .format = VK_FORMAT_R8G8B8A8_UNORM,
                                .extent = {32, 32, 1},
                                .mipLevels = 1,
                                .arrayLayers = 1,
                                .samples = VK_SAMPLE_COUNT_1_BIT,
                                .tiling = VK_IMAGE_TILING_OPTIMAL,
                                .usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT};
        // The orientation gate is a normal render/readback only. Keep
        // the separate historical usage-validation test unchanged.
        if (!orientation) {
            VkImage invalid = 0;
            native.producer |= 0x20; // CPU_WRITE is not the read-only consumer profile
            CHECK(create(device, &ci, NULL, &invalid) != VK_SUCCESS && invalid == 0);
            native.producer &= ~0x20ULL;
            native.consumer ^= 2; // mismatched gralloc0/gralloc1 usage
            CHECK(create(device, &ci, NULL, &invalid) != VK_SUCCESS && invalid == 0);
            native.consumer ^= 2;
            line("PASS: CPU write/mismatched usage rejected");
        }
        VK_CHECK(create(device, &ci, NULL, &buffer->image));
        line("PASS: actual allocator handle imported into native optimal color image");
    }
    VkCommandPoolCreateInfo pci = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
    VkCommandPool pool = 0;
    VK_CHECK(vkCreateCommandPool(device, &pci, NULL, &pool));
    if (present)
        CHECK(podish_wayland_ready() && podish_wayland_has_dmabuf());
    for (unsigned frame = 0; frame < (present ? 3u : 1u); ++frame) {
        struct service_buffer* buffer = &buffers[frame % total];
        VK_CHECK(acquire(device, buffer->image, buffer->retire, 0, 0));
        buffer->retire = -1;
        CHECK(!stock_native_draw(loader, device, queue, pool, buffer->image, frame == 2, frame == 1, 0));
        int fd = -1;
        VK_CHECK(release(queue, 0, NULL, buffer->image, &fd));
        if (present) {
            // Genuine HWC helper and virtual sync-file, no guest pixel map.
            buffer->retire = podish_wayland_present_dmabuf(buffer->handle->data[0], 32, 32, buffer->desc.stride * 4, 0,
                                                           0x34324241, fd);
            if (fd >= 0)
                close(fd);
            CHECK(buffer->retire >= 0);
        } else {
            if (fd >= 0) {
                struct pollfd ready = {fd, POLLIN, 0};
                CHECK(poll(&ready, 1, 1000) == 1 && (ready.revents & POLLIN));
                close(fd);
            }
            // Test-only final observation through actual Android mapper,
            // after GPU release completion. No CPU relay or upload.
            void* pixels = NULL;
            CHECK(AHardwareBuffer_lock(buffer->ahb, AHARDWAREBUFFER_USAGE_CPU_READ_OFTEN, -1, NULL, &pixels) == 0 &&
                  pixels);
            CHECK(stock_native_triangle_rows(pixels, buffer->desc.stride * 4, 0, 0));
            line("PASS: exact AHardwareBuffer mapper triangle row order");
            CHECK(AHardwareBuffer_unlock(buffer->ahb, NULL) == 0);
            line("PASS: actual HIDL allocation -> public stock GPU draw -> release-copy -> actual mapper readback 288 "
                 "red/736 quadrant pixels");
        }
    }
    if (present) {
        struct pollfd retired = {buffers[1].retire, POLLIN, 0};
        CHECK(poll(&retired, 1, 5000) == 1 && (retired.revents & POLLIN));
        line("PASS: actual HIDL gralloc GPU-only producer -> HWC Wayland compositor, three frames + retire/reacquire");
        line("Holding final presented frame for screenshot");
        sleep(20);
        podish_wayland_close();
    }
    vkDestroyCommandPool(device, pool, NULL);
    for (unsigned i = 0; i < total; ++i) {
        if (buffers[i].retire >= 0)
            close(buffers[i].retire);
        destroy(device, buffers[i].image, NULL);
    }
    CHECK(hal->common.close(&hal->common) == 0);
    vkDestroyDevice(device, NULL);
    vkDestroyInstance(instance, NULL);
    for (unsigned i = 0; i < total; ++i)
        AHardwareBuffer_release(buffers[i].ahb);
    return 0;
}
