// Run inside a booted Android 13 service environment. Real BufferQueue from
// AImageReader; public stock libvulkan only, no HAL/ANativeWindow substitution.
#define VK_USE_PLATFORM_ANDROID_KHR
#include <android/hardware_buffer.h>
#include <dlfcn.h>
#include <errno.h>
#include <media/NdkImage.h>
#include <media/NdkImageReader.h>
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

static int run_swapchain(ANativeWindow* window, AImageReader* reader, int knownFormat) {
    void* loader = dlopen("libvulkan.so", RTLD_NOW | RTLD_LOCAL);
    CHECK(loader);
    const char* ie[] = {VK_KHR_SURFACE_EXTENSION_NAME, VK_KHR_ANDROID_SURFACE_EXTENSION_NAME};
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_0};
    VkInstanceCreateInfo ici = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO,
                                .pApplicationInfo = &app,
                                .enabledExtensionCount = 2,
                                .ppEnabledExtensionNames = ie};
    VkInstance instance = NULL;
    VK_CHECK(vkCreateInstance(&ici, NULL, &instance));
    line("PASS: stock VkInstance");
    uint32_t count = 1;
    VkPhysicalDevice physical = NULL;
    VkResult enumResult = vkEnumeratePhysicalDevices(instance, &count, &physical);
    CHECK((enumResult == VK_SUCCESS || enumResult == VK_INCOMPLETE) && count == 1 && physical);
    VkPhysicalDeviceProperties props;
    vkGetPhysicalDeviceProperties(physical, &props);
    printf("Vulkan driver: %s (API %#x)\n", props.deviceName, props.apiVersion);
    CHECK(props.apiVersion >= VK_API_VERSION_1_0);
    VkAndroidSurfaceCreateInfoKHR sci = {.sType = VK_STRUCTURE_TYPE_ANDROID_SURFACE_CREATE_INFO_KHR, .window = window};
    VkSurfaceKHR surface = 0;
    VK_CHECK(vkCreateAndroidSurfaceKHR(instance, &sci, NULL, &surface));
    line("PASS: actual Android native window stock surface");
    VkQueueFamilyProperties families[64];
    count = 64;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &count, families);
    CHECK(count > 0 && count <= 64);
    uint32_t family = 0;
    for (; family < count; ++family) {
        VkBool32 present = VK_FALSE;
        VK_CHECK(vkGetPhysicalDeviceSurfaceSupportKHR(physical, family, surface, &present));
        if ((families[family].queueFlags & VK_QUEUE_GRAPHICS_BIT) && present)
            break;
    }
    CHECK(family < count);
    const char* de[] = {VK_KHR_SWAPCHAIN_EXTENSION_NAME, VK_KHR_MAINTENANCE1_EXTENSION_NAME};
    float priority = 1;
    VkDeviceQueueCreateInfo qci = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                   .queueFamilyIndex = family,
                                   .queueCount = 1,
                                   .pQueuePriorities = &priority};
    VkDeviceCreateInfo dci = {.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                              .queueCreateInfoCount = 1,
                              .pQueueCreateInfos = &qci,
                              .enabledExtensionCount = sizeof(de) / sizeof(de[0]),
                              .ppEnabledExtensionNames = de};
    VkDevice device = NULL;
    VK_CHECK(vkCreateDevice(physical, &dci, NULL, &device));
    VkQueue queue = NULL;
    vkGetDeviceQueue(device, family, 0, &queue);
    CHECK(queue);
    VkSurfaceCapabilitiesKHR caps;
    VK_CHECK(vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical, surface, &caps));
    printf("surface min=%u max=%u extent=%ux%u usages=%#x transform=%#x\n", caps.minImageCount, caps.maxImageCount,
           caps.currentExtent.width, caps.currentExtent.height, caps.supportedUsageFlags, caps.currentTransform);
    CHECK(caps.supportedUsageFlags & VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT);
    CHECK(caps.currentTransform == VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR);
    VkSurfaceFormatKHR selected = {VK_FORMAT_R8G8B8A8_UNORM, VK_COLOR_SPACE_SRGB_NONLINEAR_KHR};
    if (!knownFormat) {
        VkSurfaceFormatKHR formats[64];
        count = 64;
        VK_CHECK(vkGetPhysicalDeviceSurfaceFormatsKHR(physical, surface, &count, formats));
        uint32_t select = 0;
        for (; select < count; ++select) {
            printf("surface format %u colorspace %u\n", formats[select].format, formats[select].colorSpace);
            if (formats[select].format == VK_FORMAT_R8G8B8A8_UNORM &&
                formats[select].colorSpace == VK_COLOR_SPACE_SRGB_NONLINEAR_KHR)
                break;
        }
        CHECK(select < count);
        selected = formats[select];
    } else {
        // Android 13's stock GetPhysicalDeviceSurfaceFormatsKHR always
        // includes RGBA8 UNORM / SRGB_NONLINEAR. The optional local-
        // BufferQueue diagnostic uses that mandated pair directly when
        // the wide-color query is blocked on a real SurfaceFlinger.
        line("Diagnostic: choosing stock Android-guaranteed RGBA8/SRGB format; no fabricated query reply");
    }
    VkExtent2D extent = caps.currentExtent.width == UINT32_MAX ? (VkExtent2D){32, 32} : caps.currentExtent;
    CHECK(extent.width == 32 && extent.height == 32 && caps.minImageCount <= 8);
    VkCompositeAlphaFlagBitsKHR alpha = caps.supportedCompositeAlpha & VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR
                                            ? VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR
                                            : VK_COMPOSITE_ALPHA_INHERIT_BIT_KHR;
    VkSwapchainCreateInfoKHR ci = {.sType = VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR,
                                   .surface = surface,
                                   .minImageCount = caps.minImageCount,
                                   .imageFormat = selected.format,
                                   .imageColorSpace = selected.colorSpace,
                                   .imageExtent = extent,
                                   .imageArrayLayers = 1,
                                   .imageUsage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT,
                                   .imageSharingMode = VK_SHARING_MODE_EXCLUSIVE,
                                   .preTransform = caps.currentTransform,
                                   .compositeAlpha = alpha,
                                   .presentMode = VK_PRESENT_MODE_FIFO_KHR,
                                   .clipped = VK_TRUE};
    VkSwapchainKHR chain = 0;
    line("Calling actual stock vkCreateSwapchainKHR");
    VK_CHECK(vkCreateSwapchainKHR(device, &ci, NULL, &chain));
    line(reader ? "PASS: stock vkCreateSwapchainKHR actual AImageReader BufferQueue"
                : "PASS: stock vkCreateSwapchainKHR actual SurfaceControl BufferQueue");
    VkImage images[8];
    count = 8;
    VK_CHECK(vkGetSwapchainImagesKHR(device, chain, &count, images));
    CHECK(count && count <= 8);
    printf("real swapchain images=%u\n", count);
    VkCommandPoolCreateInfo pci = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
    VkCommandPool pool = 0;
    VK_CHECK(vkCreateCommandPool(device, &pci, NULL, &pool));
    VkFenceCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fence = 0;
    VK_CHECK(vkCreateFence(device, &fci, NULL, &fence));
    for (unsigned frame = 0; frame < 4; ++frame) {
        uint32_t index = UINT32_MAX;
        VK_CHECK(vkAcquireNextImageKHR(device, chain, UINT64_MAX, 0, fence, &index));
        CHECK(index < count);
        VK_CHECK(vkWaitForFences(device, 1, &fence, VK_TRUE, 0));
        VK_CHECK(vkResetFences(device, 1, &fence));
        int viewportMode = frame == 1 ? 1 : frame == 2 ? 2 : 0;
        CHECK(stock_native_draw(loader, device, queue, pool, images[index], 0, frame == 1, viewportMode) == 0);
        VkPresentInfoKHR pi = {.sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR,
                               .swapchainCount = 1,
                               .pSwapchains = &chain,
                               .pImageIndices = &index};
        VK_CHECK(vkQueuePresentKHR(queue, &pi));
        if (!reader) {
            VK_CHECK(vkQueueWaitIdle(queue));
            printf("PASS: actual SurfaceControl Vulkan present frame %u\n", frame);
            usleep(300000);
            continue;
        }
        media_status_t media;
        AImage* image = NULL;
        for (unsigned tries = 0; tries < 100 && !image; ++tries) {
            media = AImageReader_acquireNextImage(reader, &image);
            if (media == AMEDIA_IMGREADER_NO_BUFFER_AVAILABLE) {
                usleep(10000);
                continue;
            }
            CHECK(media == AMEDIA_OK && image);
        }
        CHECK(image);
        int32_t width = 0, height = 0, stride = 0, pixelStride = 0, dataSize = 0;
        uint8_t* data = NULL;
        CHECK(AImage_getWidth(image, &width) == AMEDIA_OK && width == 32);
        CHECK(AImage_getHeight(image, &height) == AMEDIA_OK && height == 32);
        CHECK(AImage_getPlaneRowStride(image, 0, &stride) == AMEDIA_OK && stride >= 128);
        CHECK(AImage_getPlanePixelStride(image, 0, &pixelStride) == AMEDIA_OK && pixelStride == 4);
        CHECK(AImage_getPlaneData(image, 0, &data, &dataSize) == AMEDIA_OK && data && dataSize >= 31 * stride + 128);
        CHECK(stock_native_triangle_rows(data, stride, frame == 1, viewportMode != 0));
        printf("PASS: exact Android swapchain AImageReader triangle row order, viewport mode %d\n", viewportMode);
        AImage_delete(image);
        printf("PASS: real acquire/draw/present/AImageReader test-only readback frame %u image %u 288 red + 736 "
               "background\n",
               frame, index);
    }
    if (!reader) {
        line("READY: SurfaceControl Vulkan orientation screenshot");
        sleep(5);
    }
    vkDestroyFence(device, fence, NULL);
    vkDestroyCommandPool(device, pool, NULL);
    vkDestroySwapchainKHR(device, chain, NULL);
    vkDestroyDevice(device, NULL);
    vkDestroySurfaceKHR(instance, surface, NULL);
    vkDestroyInstance(instance, NULL);
    line("PASS: real Android stock Vulkan swapchain end-to-end");
    return 0;
}

#ifdef PODISH_VK_SURFACECONTROL
#include <android/native_window_jni.h>
#include <jni.h>

JNIEXPORT jint JNICALL Java_VulkanSurfaceControlProbe_run(JNIEnv* env, jclass unused, jobject surface) {
    (void)unused;
    setvbuf(stdout, NULL, _IONBF, 0);
    ANativeWindow* window = ANativeWindow_fromSurface(env, surface);
    CHECK(window);
    int rc = run_swapchain(window, NULL, 0);
    ANativeWindow_release(window);
    return rc;
}
#else
int main(int argc, char** argv) {
    int knownFormat = argc == 2 && strcmp(argv[1], "--android-guaranteed-rgba8") == 0;
    CHECK(argc == 1 || knownFormat);
    setvbuf(stdout, NULL, _IONBF, 0);
    AImageReader* reader = NULL;
    ANativeWindow* window = NULL;
    media_status_t media = AImageReader_newWithUsage(
        32, 32, AIMAGE_FORMAT_RGBA_8888, AHARDWAREBUFFER_USAGE_CPU_READ_OFTEN | AHARDWAREBUFFER_USAGE_GPU_SAMPLED_IMAGE,
        3, &reader);
    printf("AImageReader_newWithUsage=%d\n", media);
    CHECK(media == AMEDIA_OK && reader);
    media = AImageReader_getWindow(reader, &window);
    printf("AImageReader_getWindow=%d\n", media);
    CHECK(media == AMEDIA_OK && window);
    int rc = run_swapchain(window, reader, knownFormat);
    AImageReader_delete(reader);
    return rc;
}
#endif
