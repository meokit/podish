// Independent host-side capability check against the trusted KosmicKrisp ICD.
// clang -I/path/to/Vulkan-Headers/include native-shared-capability-probe.c -o capability
#include <dlfcn.h>
#include <stdio.h>
#include <string.h>
#include <vulkan/vulkan.h>
int main(int argc, char** argv) {
    if (argc != 2)
        return 1;
    void* lib = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    if (!lib) {
        puts(dlerror());
        return 2;
    }
    PFN_vkGetInstanceProcAddr get = (PFN_vkGetInstanceProcAddr)dlsym(lib, "vk_icdGetInstanceProcAddr");
    if (!get)
        return 2;
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)get(0, "vkCreateInstance");
    if (!create)
        return 2;
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_2};
    VkInstanceCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app};
    VkInstance instance = 0;
    VkResult rc = create(&ci, 0, &instance);
    printf("instance=%d\n", rc);
    if (rc != VK_SUCCESS)
        return 3;
    PFN_vkEnumeratePhysicalDevices enumerate =
        (PFN_vkEnumeratePhysicalDevices)get(instance, "vkEnumeratePhysicalDevices");
    PFN_vkEnumerateDeviceExtensionProperties ext =
        (PFN_vkEnumerateDeviceExtensionProperties)get(instance, "vkEnumerateDeviceExtensionProperties");
    PFN_vkGetPhysicalDeviceImageFormatProperties2 q =
        (PFN_vkGetPhysicalDeviceImageFormatProperties2)get(instance, "vkGetPhysicalDeviceImageFormatProperties2");
    PFN_vkGetPhysicalDeviceProperties2 props =
        (PFN_vkGetPhysicalDeviceProperties2)get(instance, "vkGetPhysicalDeviceProperties2");
    if (!enumerate || !ext || !q || !props)
        return 4;
    VkPhysicalDevice p[8];
    uint32_t count = 8;
    if (enumerate(instance, &count, p) != VK_SUCCESS)
        return 4;
    if (count == 0)
        return 4;
    for (unsigned x = 0; x < count; x++) {
        VkPhysicalDeviceDriverProperties driver = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES};
        VkPhysicalDeviceProperties2 identity = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,
                                                .pNext = &driver};
        props(p[x], &identity);
        if (driver.driverID != VK_DRIVER_ID_MESA_KOSMICKRISP) {
            puts("Only KosmicKrisp is supported.");
            return 5;
        }
        VkExtensionProperties e[512];
        uint32_t n = 512;
        rc = ext(p[x], 0, &n, e);
        printf("extensions=%u rc=%d\n", n, rc);
        if (rc != VK_SUCCESS || n > 512)
            return 4;
        int hostMemory = 0;
        for (unsigned i = 0; i < n; i++) {
            if (strstr(e[i].extensionName, "external_memory") || strstr(e[i].extensionName, "metal_objects"))
                puts(e[i].extensionName);
            if (!strcmp(e[i].extensionName, VK_EXT_EXTERNAL_MEMORY_HOST_EXTENSION_NAME))
                hostMemory = 1;
        }
        if (!hostMemory)
            continue;
        VkPhysicalDeviceExternalMemoryHostPropertiesEXT align = {
            .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_MEMORY_HOST_PROPERTIES_EXT};
        VkPhysicalDeviceProperties2 properties = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,
                                                  .pNext = &align};
        props(p[x], &properties);
        printf("alignment=%llu\n", (unsigned long long)align.minImportedHostPointerAlignment);
        VkPhysicalDeviceExternalImageFormatInfo handle = {
            .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_IMAGE_FORMAT_INFO,
            .handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_HOST_MAPPED_FOREIGN_MEMORY_BIT_EXT};
        for (int fm = 0; fm < 2; fm++)
            for (int domain = 0; domain < 3; domain++) {
                VkPhysicalDeviceImageFormatInfo2 info = {
                    .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_IMAGE_FORMAT_INFO_2,
                    .pNext = &handle,
                    .format = fm ? VK_FORMAT_B8G8R8A8_UNORM : VK_FORMAT_R8G8B8A8_UNORM,
                    .type = VK_IMAGE_TYPE_2D,
                    .tiling = VK_IMAGE_TILING_LINEAR,
                    .usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT |
                             VK_IMAGE_USAGE_TRANSFER_DST_BIT | (domain == 1 ? VK_IMAGE_USAGE_SAMPLED_BIT : 0)};
                if (domain == 2)
                    info.usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
                VkExternalImageFormatProperties external = {.sType =
                                                                VK_STRUCTURE_TYPE_EXTERNAL_IMAGE_FORMAT_PROPERTIES};
                VkImageFormatProperties2 out = {.sType = VK_STRUCTURE_TYPE_IMAGE_FORMAT_PROPERTIES_2,
                                                .pNext = &external};
                rc = q(p[x], &info, &out);
                printf("fmt=%u usage=0x%x rc=%d external=0x%x compatible=0x%x maxWidth=%u\n", info.format, info.usage,
                       rc, external.externalMemoryProperties.externalMemoryFeatures,
                       external.externalMemoryProperties.compatibleHandleTypes,
                       out.imageFormatProperties.maxExtent.width);
            }
    }
    ((PFN_vkDestroyInstance)get(instance, "vkDestroyInstance"))(instance, 0);
    dlclose(lib);
    return 0;
}
