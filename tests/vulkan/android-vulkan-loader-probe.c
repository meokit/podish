// Stock Android 13 libvulkan.so, not the direct HAL's GetInstanceProcAddr.
#include "android-loader-property-info.h"
#ifdef PODISH_VK_STOCK_WINDOW
#define VK_USE_PLATFORM_ANDROID_KHR
#endif
#include "direct-hal-abi.h"
#include <stddef.h>
#include <stdint.h>
#ifdef PODISH_VK_CHECKPOINT_PRESENT
#include <string.h>
#endif
#include <vulkan/vulkan.h>
extern void* dlopen(const char*, int);
extern void* dlsym(void*, const char*);
extern const char* dlerror(void);
extern long write(int, const void*, unsigned long);
extern int mkdir(const char*, unsigned);
extern int open(const char*, int, ...);
extern int close(int);
extern int fcntl(int, int, ...);
extern int __system_property_get(const char*, char*);
static void line(const char* text) {
    if (!text)
        return;
    size_t n = 0;
    while (text[n])
        ++n;
    write(1, text, n);
    write(1, "\n", 1);
}
static void result(const char* name, VkResult rc) {
    line(name);
    char b[24];
    unsigned i = sizeof(b) - 1;
    b[i] = 0;
    int64_t v = (int64_t)rc;
    unsigned long mag = (unsigned long)(v < 0 ? -v : v);
    do {
        b[--i] = (char)('0' + mag % 10);
        mag /= 10;
    } while (mag);
    if (v < 0)
        b[--i] = '-';
    line(b + i);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            line("FAIL: " #x);                                                                                         \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define LOAD(name)                                                                                                     \
    PFN_##name name = (PFN_##name)dlsym(loader, #name);                                                                \
    CHECK(name)
#include "android-stock-gpu-probe.h"
#ifdef PODISH_VK_STOCK_PROMOTED
#include "promoted-queries-probe.h"
#endif
#ifdef PODISH_VK_STOCK_NATIVE_BUFFER
#include "android-stock-native-buffer-probe.h"
#endif
#ifdef PODISH_VK_STOCK_WINDOW
#include "android-stock-window-probe.h"
#endif
// Stock loader selects only ro.hardware.vulkan / ro.board.platform; the
// isolated rootfs has no init/property service. Use real Bionic's property
// area APIs to create a test-only property, not an interposed loader API.
static int configure_property(void) {
    (void)mkdir("/dev/__properties__", 0711);
    int fd = open("/dev/__properties__/property_info", 0x241, 0444);
    CHECK(fd >= 0 && write(fd, property_info, sizeof(property_info)) == (long)sizeof(property_info));
    CHECK(close(fd) == 0);
    void* libc = dlopen("libc.so", 2);
    CHECK(libc);
    int (*area_init)(void) = (int (*)(void))dlsym(libc, "__system_property_area_init");
    int (*add)(const char*, unsigned, const char*, unsigned) =
        (int (*)(const char*, unsigned, const char*, unsigned))dlsym(libc, "__system_property_add");
    CHECK(area_init && add);
    (void)area_init(); // xattr may be unsupported by the fixture filesystem; verify add/get instead
    CHECK(add("ro.hardware.vulkan", 18, "podish-direct", 13) == 0);
    char value[92] = {0};
    CHECK(__system_property_get("ro.hardware.vulkan", value) == 13);
    line(value);
    line("PASS: real Bionic property area selects fixture HAL");
    return 0;
}
#ifdef PODISH_VK_CHECKPOINT_PRESENT
// The native-buffer fixture has completed a real Vulkan-to-Wayland frame and
// retired its temporary buffers. Keep the stock-loader instance/device alive
// across the checkpoint, then repeat the same presentation with fresh objects.
static int checkpoint_present_restore(void* loader, VkInstance instance, VkDevice device) {
    LOAD(vkDeviceWaitIdle);
    LOAD(vkDestroyDevice);
    LOAD(vkDestroyInstance);
    LOAD(vkCreateInstance);
    LOAD(vkEnumeratePhysicalDevices);
    LOAD(vkGetPhysicalDeviceQueueFamilyProperties);
    LOAD(vkCreateDevice);
#ifndef PODISH_VK_CHECKPOINT_ACTIVE_PRESENT
    int fd = open("/sys/podish/checkpoint", 2);
    CHECK(fd >= 0 && write(fd, "1\n", 2) == 2);
    for (;;) {
        char state[16] = {0};
        CHECK(lseek(fd, 0, SEEK_SET) == 0);
        ssize_t n = read(fd, state, sizeof(state));
        if (n == 5 && !memcmp(state, "idle\n", 5))
            break;
        if (n != 8 || memcmp(state, "pending\n", 8)) {
            line("FAIL: checkpoint request rejected");
            line(state);
            return 1;
        }
        usleep(10000);
    }
    close(fd);
#endif
    CHECK(vkDeviceWaitIdle(device) == VK_ERROR_DEVICE_LOST);
    line("PASS: restored stock Android Vulkan device reports VK_ERROR_DEVICE_LOST");
    vkDestroyDevice(device, NULL);
    vkDestroyInstance(instance, NULL);
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_0};
    VkInstanceCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app};
    VkInstance fresh = NULL;
    CHECK(vkCreateInstance(&ci, NULL, &fresh) == VK_SUCCESS && fresh);
    uint32_t count = 1;
    VkPhysicalDevice physical = NULL;
    CHECK(vkEnumeratePhysicalDevices(fresh, &count, &physical) == VK_SUCCESS && count == 1);
    VkQueueFamilyProperties families[32];
    count = 32;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &count, families);
    uint32_t family = 0;
    while (family < count && !(families[family].queueFlags & VK_QUEUE_GRAPHICS_BIT))
        family++;
    CHECK(family < count);
    float priority = 1;
    VkDeviceQueueCreateInfo qi = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                  .queueFamilyIndex = family,
                                  .queueCount = 1,
                                  .pQueuePriorities = &priority};
    const char* extensions[] = {"VK_KHR_swapchain"};
    VkDeviceCreateInfo di = {.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                             .queueCreateInfoCount = 1,
                             .pQueueCreateInfos = &qi,
                             .enabledExtensionCount = 1,
                             .ppEnabledExtensionNames = extensions};
    VkDevice replacement = NULL;
    CHECK(vkCreateDevice(physical, &di, NULL, &replacement) == VK_SUCCESS && replacement);
    CHECK(stock_native_gralloc(loader, replacement, family) == 0);
    CHECK(vkDeviceWaitIdle(replacement) == VK_SUCCESS);
    vkDestroyDevice(replacement, NULL);
    vkDestroyInstance(fresh, NULL);
    line("PASS: restored stock Android Vulkan native-buffer Wayland presentation recreated");
    return 0;
}
#endif

int main(void) {
    CHECK(configure_property() == 0);
    void* log = dlopen("liblog.so", 2);
    if (log) {
        typedef void (*log_fn)(const void*);
        void (*set_logger)(log_fn) = (void (*)(log_fn))dlsym(log, "__android_log_set_logger");
        log_fn stderr_logger = (log_fn)dlsym(log, "__android_log_stderr_logger");
        int32_t (*set_priority)(int32_t) = (int32_t (*)(int32_t))dlsym(log, "__android_log_set_minimum_priority");
        if (set_logger && stderr_logger)
            set_logger(stderr_logger);
        if (set_priority)
            set_priority(2);
    }
    void* loader = dlopen("/system/lib64/libvulkan.so", 2);
    if (!loader) {
        line("BLOCKED: stock libvulkan load");
        line(dlerror());
        return 2;
    }
    line("PASS: stock Android 13 libvulkan.so loaded");
    LOAD(vkEnumerateInstanceExtensionProperties);
    LOAD(vkCreateInstance);
    LOAD(vkDestroyInstance);
    LOAD(vkEnumeratePhysicalDevices);
    LOAD(vkGetPhysicalDeviceProperties);
    LOAD(vkGetPhysicalDeviceQueueFamilyProperties);
    LOAD(vkCreateDevice);
    LOAD(vkDestroyDevice);
    LOAD(vkGetPhysicalDeviceSparseImageFormatProperties);
    uint32_t count = 0;
    VkResult rc = vkEnumerateInstanceExtensionProperties(NULL, &count, NULL);
    result("stock enumerate instance extensions", rc);
    if (rc != VK_SUCCESS)
        return 3;
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO,
                             .pApplicationName = "podish stock loader probe",
                             .apiVersion = VK_API_VERSION_1_0};
    VkInstanceCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app};
#ifdef PODISH_VK_STOCK_NATIVE_BUFFER
    const char* instanceExts[] = {"VK_KHR_surface",
                                  "VK_KHR_android_surface",
                                  "VK_KHR_device_group_creation"
#ifdef PODISH_VK_STOCK_SYNC2_PRESENT
                                  ,
                                  "VK_KHR_get_physical_device_properties2",
                                  "VK_KHR_external_memory_capabilities",
                                  "VK_KHR_external_fence_capabilities",
                                  "VK_KHR_external_semaphore_capabilities"
#endif
    };
    ci.enabledExtensionCount = sizeof(instanceExts) / sizeof(instanceExts[0]);
    ci.ppEnabledExtensionNames = instanceExts;
    LOAD(vkGetInstanceProcAddr);
    LOAD(vkEnumerateDeviceExtensionProperties);
    LOAD(vkGetDeviceProcAddr);
#endif
#ifdef PODISH_VK_STOCK_PROMOTED
    const char* promotedInstance[] = {"VK_KHR_get_physical_device_properties2", "VK_KHR_device_group_creation",
                                      "VK_KHR_external_memory_capabilities", "VK_KHR_external_fence_capabilities",
                                      "VK_KHR_external_semaphore_capabilities"};
    ci.enabledExtensionCount = 5;
    ci.ppEnabledExtensionNames = promotedInstance;
    LOAD(vkGetInstanceProcAddr);
#endif
    VkInstance instance = NULL;
    rc = vkCreateInstance(&ci, NULL, &instance);
    result("stock vkCreateInstance", rc);
    if (rc != VK_SUCCESS || !instance) {
        line("BLOCKED: stock instance creation");
        return 4;
    }
    line("PASS: stock vkCreateInstance");
    count = 0;
    rc = vkEnumeratePhysicalDevices(instance, &count, NULL);
    result("stock vkEnumeratePhysicalDevices count", rc);
    if (rc != VK_SUCCESS || count == 0) {
        line("BLOCKED: stock loader no physical device");
        vkDestroyInstance(instance, NULL);
        return 5;
    }
    VkPhysicalDevice physical = NULL;
    count = 1;
    rc = vkEnumeratePhysicalDevices(instance, &count, &physical);
    if ((rc != VK_SUCCESS && rc != VK_INCOMPLETE) || !physical) {
        result("stock physical enumeration", rc);
        vkDestroyInstance(instance, NULL);
        return 6;
    }
    VkPhysicalDeviceProperties props = {0};
    vkGetPhysicalDeviceProperties(physical, &props);
    line(props.deviceName);
    CHECK(props.deviceName[0] && props.apiVersion >= VK_API_VERSION_1_0);
    uint32_t sparseCount = 99;
    vkGetPhysicalDeviceSparseImageFormatProperties(physical, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D,
                                                   VK_SAMPLE_COUNT_1_BIT, VK_IMAGE_USAGE_TRANSFER_SRC_BIT,
                                                   VK_IMAGE_TILING_OPTIMAL, &sparseCount, NULL);
    CHECK(sparseCount == 0);
    CHECK(HAL_WRAPPER_WORDS(instance)[0] && HAL_WRAPPER_WORDS(instance)[0] != PODISH_HAL_MAGIC &&
          HAL_WRAPPER_WORDS(physical)[0] && HAL_WRAPPER_WORDS(physical)[0] != PODISH_HAL_MAGIC);
    int instanceFd = HAL_WRAPPER_FD(instance);
    CHECK(instanceFd >= 0 && fcntl(instanceFd, 1) >= 0); // F_GETFD
    line("PASS: stock physical enumeration, properties, loader-written dispatch words and empty sparse format query");
    VkQueueFamilyProperties queues[256];
    count = 256;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &count, queues);
    CHECK(count > 0 && count <= 256);
    uint32_t family = 0;
    while (family < count && !(queues[family].queueFlags & VK_QUEUE_GRAPHICS_BIT))
        ++family;
    CHECK(family < count);
    float priority = 1;
    VkDeviceQueueCreateInfo qci = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                   .queueFamilyIndex = family,
                                   .queueCount = 1,
                                   .pQueuePriorities = &priority};
    VkDeviceCreateInfo dci = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, .queueCreateInfoCount = 1, .pQueueCreateInfos = &qci};
#ifdef PODISH_VK_STOCK_NATIVE_BUFFER
    VkExtensionProperties exts[256];
    count = 256;
    CHECK(vkEnumerateDeviceExtensionProperties(physical, NULL, &count, exts) == VK_SUCCESS);
    int hasSwapchain = 0;
    extern int strcmp(const char*, const char*);
    for (uint32_t i = 0; i < count; ++i) {
        CHECK(strcmp(exts[i].extensionName, "VK_ANDROID_native_buffer") != 0);
        if (strcmp(exts[i].extensionName, "VK_KHR_swapchain") == 0) {
            CHECK(exts[i].specVersion >= 68);
            hasSwapchain = 1;
        }
    }
#ifdef PODISH_VK_STOCK_SYNC2_PRESENT
    PFN_vkGetPhysicalDeviceExternalBufferPropertiesKHR extBuffer =
        (PFN_vkGetPhysicalDeviceExternalBufferPropertiesKHR)vkGetInstanceProcAddr(
            instance, "vkGetPhysicalDeviceExternalBufferPropertiesKHR");
    PFN_vkGetPhysicalDeviceExternalFencePropertiesKHR extFence =
        (PFN_vkGetPhysicalDeviceExternalFencePropertiesKHR)vkGetInstanceProcAddr(
            instance, "vkGetPhysicalDeviceExternalFencePropertiesKHR");
    CHECK(extBuffer && extFence);
    VkPhysicalDeviceExternalBufferInfo extBufferIn = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_BUFFER_INFO,
        .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT,
        .handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_HOST_MAPPED_FOREIGN_MEMORY_BIT_EXT};
    VkExternalBufferProperties extBufferOut = {.sType = VK_STRUCTURE_TYPE_EXTERNAL_BUFFER_PROPERTIES};
    extBuffer(physical, &extBufferIn, &extBufferOut);
    CHECK(!extBufferOut.externalMemoryProperties.externalMemoryFeatures);
    VkPhysicalDeviceExternalFenceInfo extFenceIn = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_FENCE_INFO,
                                                    .handleType = VK_EXTERNAL_FENCE_HANDLE_TYPE_SYNC_FD_BIT};
    VkExternalFenceProperties extFenceOut = {.sType = VK_STRUCTURE_TYPE_EXTERNAL_FENCE_PROPERTIES};
    extFence(physical, &extFenceIn, &extFenceOut);
    CHECK(!extFenceOut.externalFenceFeatures);
    line("PASS: private PGR1 WSI profile still has no generic external host memory or sync-fd handle capability");
#endif
    CHECK(hasSwapchain && vkGetInstanceProcAddr(instance, "vkCreateAndroidSurfaceKHR") &&
          vkGetInstanceProcAddr(instance, "vkGetPhysicalDeviceSurfaceCapabilitiesKHR"));
    line("PASS: stock loader maps private native_buffer to public VK_KHR_swapchain and owns Android surface "
         "procedures");
    const char* swapchainExt[] = {"VK_KHR_swapchain"
#ifdef PODISH_VK_STOCK_SYNC2_PRESENT
                                  ,
                                  "VK_KHR_synchronization2"
#endif
    };
    dci.enabledExtensionCount = sizeof(swapchainExt) / sizeof(swapchainExt[0]);
    dci.ppEnabledExtensionNames = swapchainExt;
#ifdef PODISH_VK_STOCK_SYNC2_PRESENT
    VkPhysicalDeviceSynchronization2Features presentSync2 = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES, .synchronization2 = VK_TRUE};
    dci.pNext = &presentSync2;
#endif
#endif
#ifdef PODISH_VK_STOCK_PROMOTED
    CHECK(promoted_queries(vkGetInstanceProcAddr, instance, physical) == 0);
    const char* promotedExts[] = {"VK_KHR_get_memory_requirements2",
                                  "VK_KHR_bind_memory2",
                                  "VK_KHR_map_memory2",
                                  "VK_KHR_driver_properties",
                                  "VK_KHR_copy_commands2",
                                  "VK_KHR_maintenance3",
                                  "VK_KHR_synchronization2",
                                  "VK_KHR_timeline_semaphore",
                                  "VK_KHR_maintenance1",
                                  "VK_KHR_maintenance2",
                                  "VK_KHR_multiview",
                                  "VK_KHR_create_renderpass2",
                                  "VK_KHR_depth_stencil_resolve",
                                  "VK_KHR_dynamic_rendering",
                                  "VK_KHR_dedicated_allocation",
                                  "VK_KHR_descriptor_update_template",
                                  "VK_KHR_device_group",
                                  "VK_KHR_storage_buffer_storage_class",
                                  "VK_KHR_16bit_storage",
                                  "VK_KHR_relaxed_block_layout",
                                  "VK_KHR_shader_draw_parameters",
                                  "VK_EXT_shader_viewport_index_layer"};
    dci.enabledExtensionCount = 22;
    dci.ppEnabledExtensionNames = promotedExts;
    VkPhysicalDevice16BitStorageFeatures storage16 = {.sType =
                                                          VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_16BIT_STORAGE_FEATURES};
    VkPhysicalDeviceDynamicRenderingFeatures dynamicRendering = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES,
        .pNext = &storage16,
        .dynamicRendering = VK_TRUE};
    VkPhysicalDeviceMultiviewFeatures multiview = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MULTIVIEW_FEATURES,
                                                   .pNext = &dynamicRendering,
                                                   .multiview = VK_TRUE};
    VkPhysicalDeviceTimelineSemaphoreFeatures timeline = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES,
        .pNext = &multiview,
        .timelineSemaphore = VK_TRUE};
    VkPhysicalDeviceSynchronization2Features sync2 = {.sType =
                                                          VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES,
                                                      .pNext = &timeline,
                                                      .synchronization2 = VK_TRUE};
    VkPhysicalDeviceFeatures2 requested = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, .pNext = &sync2};
    requested.features.robustBufferAccess = VK_TRUE;
    requested.features.independentBlend = VK_TRUE;
    storage16.storageBuffer16BitAccess = VK_TRUE;
    PFN_vkEnumeratePhysicalDeviceGroupsKHR groups =
        (PFN_vkEnumeratePhysicalDeviceGroupsKHR)vkGetInstanceProcAddr(instance, "vkEnumeratePhysicalDeviceGroupsKHR");
    CHECK(groups);
    VkPhysicalDeviceGroupProperties group = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_GROUP_PROPERTIES};
    uint32_t groupCount = 1;
    CHECK(groups(instance, &groupCount, &group) == VK_SUCCESS && groupCount == 1 && group.physicalDeviceCount == 1 &&
          group.physicalDevices[0] == physical);
    VkDeviceGroupDeviceCreateInfo groupCreate = {.sType = VK_STRUCTURE_TYPE_DEVICE_GROUP_DEVICE_CREATE_INFO,
                                                 .pNext = &requested,
                                                 .physicalDeviceCount = 1,
                                                 .pPhysicalDevices = group.physicalDevices};
    dci.pNext = &groupCreate;
#endif
    VkDevice device = NULL;
    rc = vkCreateDevice(physical, &dci, NULL, &device);
    result("stock vkCreateDevice", rc);
    if (rc != VK_SUCCESS || !device) {
        line("BLOCKED: stock logical device creation");
        vkDestroyInstance(instance, NULL);
        CHECK(fcntl(instanceFd, 1) < 0);
        line("PASS: stock failed device dispatch cleanup permits instance destruction and closes fd");
        return 7;
    }
    line("PASS: stock logical device creation");
#ifdef PODISH_VK_STOCK_PROMOTED
    line("PASS: stock singleton native group enumeration and group device creation");
#endif
    CHECK(HAL_WRAPPER_WORDS(device)[0] && HAL_WRAPPER_WORDS(device)[0] != PODISH_HAL_MAGIC);
#ifdef PODISH_VK_STOCK_NATIVE_BUFFER
    CHECK(vkGetDeviceProcAddr(device, "vkCreateSwapchainKHR") && vkGetDeviceProcAddr(device, "vkAcquireNextImageKHR") &&
          vkGetDeviceProcAddr(device, "vkQueuePresentKHR"));
    CHECK(stock_native_gralloc(loader, device, family) == 0);
#ifdef PODISH_VK_CHECKPOINT_PRESENT
    return checkpoint_present_restore(loader, instance, device);
#endif
#endif
    int gpuResult = stock_gpu(loader, physical, device, family, instanceFd);
#ifdef PODISH_VK_STOCK_WINDOW
    int windowResult = stock_real_window(loader, instance, physical, device, family);
#endif
    vkDestroyDevice(device, NULL);
    vkDestroyInstance(instance, NULL);
    CHECK(fcntl(instanceFd, 1) < 0);
    CHECK(gpuResult == 0);
    line("PASS: stock successful device/instance destruction closes descriptor");
#ifdef PODISH_VK_STOCK_WINDOW
    return windowResult;
#else
    return 0;
#endif
}
