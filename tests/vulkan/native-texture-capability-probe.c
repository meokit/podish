// Independent diagnostic against the trusted native KosmicKrisp ICD.
// clang -I/path/to/Vulkan-Headers/include native-texture-capability-probe.c -o capability
#include <dlfcn.h>
#include <stdio.h>
#include <vulkan/vulkan.h>
int main(int argc, char** argv) {
    if (argc != 2)
        return 1;
    void* lib = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    if (!lib)
        return 2;
    PFN_vkGetInstanceProcAddr get = (PFN_vkGetInstanceProcAddr)dlsym(lib, "vk_icdGetInstanceProcAddr");
    if (!get)
        return 3;
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)get(0, "vkCreateInstance");
    VkApplicationInfo a = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_1};
    VkInstanceCreateInfo c = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &a};
    VkInstance instance;
    if (create(&c, 0, &instance) != VK_SUCCESS)
        return 4;
    PFN_vkEnumeratePhysicalDevices enumPhysical =
        (PFN_vkEnumeratePhysicalDevices)get(instance, "vkEnumeratePhysicalDevices");
    PFN_vkGetPhysicalDeviceImageFormatProperties query =
        (PFN_vkGetPhysicalDeviceImageFormatProperties)get(instance, "vkGetPhysicalDeviceImageFormatProperties");
    PFN_vkGetPhysicalDeviceProperties2 props =
        (PFN_vkGetPhysicalDeviceProperties2)get(instance, "vkGetPhysicalDeviceProperties2");
    VkPhysicalDevice p;
    uint32_t n = 1;
    VkResult r = enumPhysical(instance, &n, &p);
    if ((r != VK_SUCCESS && r != VK_INCOMPLETE) || n != 1)
        return 5;
    VkPhysicalDeviceDriverProperties d = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES};
    VkPhysicalDeviceProperties2 pp = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2, .pNext = &d};
    props(p, &pp);
    printf("driver=%u\n", d.driverID);
    if (d.driverID != VK_DRIVER_ID_MESA_KOSMICKRISP)
        return 6;
    PFN_vkGetPhysicalDeviceFeatures featureQuery =
        (PFN_vkGetPhysicalDeviceFeatures)get(instance, "vkGetPhysicalDeviceFeatures");
    PFN_vkGetPhysicalDeviceFormatProperties formatQuery =
        (PFN_vkGetPhysicalDeviceFormatProperties)get(instance, "vkGetPhysicalDeviceFormatProperties");
    VkPhysicalDeviceFeatures features;
    featureQuery(p, &features);
    printf("compression ETC2=%u ASTC_LDR=%u BC=%u\n", features.textureCompressionETC2,
           features.textureCompressionASTC_LDR, features.textureCompressionBC);
    const VkFormat formats[] = {VK_FORMAT_R8G8B8A8_UNORM,
                                VK_FORMAT_R8G8B8A8_SRGB,
                                VK_FORMAT_B8G8R8A8_UNORM,
                                VK_FORMAT_B8G8R8A8_SRGB,
                                VK_FORMAT_ETC2_R8G8B8_UNORM_BLOCK,
                                VK_FORMAT_ETC2_R8G8B8_SRGB_BLOCK,
                                VK_FORMAT_ETC2_R8G8B8A1_UNORM_BLOCK,
                                VK_FORMAT_ETC2_R8G8B8A1_SRGB_BLOCK,
                                VK_FORMAT_ETC2_R8G8B8A8_UNORM_BLOCK,
                                VK_FORMAT_ETC2_R8G8B8A8_SRGB_BLOCK,
                                VK_FORMAT_EAC_R11_UNORM_BLOCK,
                                VK_FORMAT_EAC_R11_SNORM_BLOCK,
                                VK_FORMAT_EAC_R11G11_UNORM_BLOCK,
                                VK_FORMAT_EAC_R11G11_SNORM_BLOCK,
                                VK_FORMAT_ASTC_4x4_UNORM_BLOCK,
                                VK_FORMAT_ASTC_4x4_SRGB_BLOCK,
                                VK_FORMAT_ASTC_5x4_UNORM_BLOCK,
                                VK_FORMAT_ASTC_5x4_SRGB_BLOCK,
                                VK_FORMAT_ASTC_5x5_UNORM_BLOCK,
                                VK_FORMAT_ASTC_5x5_SRGB_BLOCK,
                                VK_FORMAT_ASTC_6x5_UNORM_BLOCK,
                                VK_FORMAT_ASTC_6x5_SRGB_BLOCK,
                                VK_FORMAT_ASTC_6x6_UNORM_BLOCK,
                                VK_FORMAT_ASTC_6x6_SRGB_BLOCK,
                                VK_FORMAT_ASTC_8x5_UNORM_BLOCK,
                                VK_FORMAT_ASTC_8x5_SRGB_BLOCK,
                                VK_FORMAT_ASTC_8x6_UNORM_BLOCK,
                                VK_FORMAT_ASTC_8x6_SRGB_BLOCK,
                                VK_FORMAT_ASTC_8x8_UNORM_BLOCK,
                                VK_FORMAT_ASTC_8x8_SRGB_BLOCK,
                                VK_FORMAT_ASTC_10x5_UNORM_BLOCK,
                                VK_FORMAT_ASTC_10x5_SRGB_BLOCK,
                                VK_FORMAT_ASTC_10x6_UNORM_BLOCK,
                                VK_FORMAT_ASTC_10x6_SRGB_BLOCK,
                                VK_FORMAT_ASTC_10x8_UNORM_BLOCK,
                                VK_FORMAT_ASTC_10x8_SRGB_BLOCK,
                                VK_FORMAT_ASTC_10x10_UNORM_BLOCK,
                                VK_FORMAT_ASTC_10x10_SRGB_BLOCK,
                                VK_FORMAT_ASTC_12x10_UNORM_BLOCK,
                                VK_FORMAT_ASTC_12x10_SRGB_BLOCK,
                                VK_FORMAT_ASTC_12x12_UNORM_BLOCK,
                                VK_FORMAT_ASTC_12x12_SRGB_BLOCK,
                                VK_FORMAT_BC1_RGBA_UNORM_BLOCK,
                                VK_FORMAT_BC3_UNORM_BLOCK};
    for (unsigned i = 0; i < sizeof(formats) / sizeof(formats[0]); i++) {
        VkFormatProperties fp = {0};
        formatQuery(p, formats[i], &fp);
        printf("format=%u linear=%#x optimal=%#x buffer=%#x\n", formats[i], fp.linearTilingFeatures,
               fp.optimalTilingFeatures, fp.bufferFeatures);
        for (unsigned a = 0; a < 2; a++) {
            VkImageFormatProperties f = {0};
            VkImageUsageFlags u = VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT |
                                  VK_IMAGE_USAGE_SAMPLED_BIT | (a ? VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT : 0);
            r = query(p, formats[i], VK_IMAGE_TYPE_2D, VK_IMAGE_TILING_OPTIMAL, u, 0, &f);
            printf("  usage=%#x result=%d mip=%u samples=%#x extent=%ux%u\n", u, r, f.maxMipLevels, f.sampleCounts,
                   f.maxExtent.width, f.maxExtent.height);
        }
    }
    for (unsigned t = 0; t < 2; t++)
        for (unsigned u = 0; u < 2; u++) {
            VkImageUsageFlags usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT |
                                      (u ? VK_IMAGE_USAGE_SAMPLED_BIT : 0);
            VkImageFormatProperties f = {0};
            r = query(p, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D, t, usage, 0, &f);
            printf("tiling=%u usage=%u result=%d mipLevels=%u arrayLayers=%u maxExtent=%ux%u\n", t, usage, r,
                   f.maxMipLevels, f.maxArrayLayers, f.maxExtent.width, f.maxExtent.height);
        }
    ((PFN_vkDestroyInstance)get(instance, "vkDestroyInstance"))(instance, 0);
    return 0;
}
