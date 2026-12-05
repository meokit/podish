// Load the experimental bridge explicitly, never replacing Android's libvulkan.
#include <stddef.h>
#include <stdint.h>
#include <vulkan/vulkan.h>
extern void* dlopen(const char*, int);
extern void* dlsym(void*, const char*);
extern const char* dlerror(void);
extern int dlclose(void*);
extern long write(int, const void*, unsigned long);

_Static_assert(sizeof(VkInstanceCreateInfo) == 64, "LP64 create info");
_Static_assert(sizeof(VkApplicationInfo) == 48, "LP64 application info");
_Static_assert(sizeof(VkPhysicalDeviceProperties) == 824, "LP64 properties");
_Static_assert(sizeof(VkPhysicalDeviceFeatures) == 220, "LP64 features");
_Static_assert(sizeof(VkPhysicalDeviceMemoryProperties) == 520, "LP64 memory");
_Static_assert(sizeof(VkQueueFamilyProperties) == 24, "LP64 queues");
_Static_assert(sizeof(VkDeviceCreateInfo) == 72, "LP64 device info");
_Static_assert(sizeof(VkDeviceQueueCreateInfo) == 40, "LP64 queue info");
_Static_assert(sizeof(VkBufferCreateInfo) == 56, "LP64 buffer info");
_Static_assert(sizeof(VkMemoryRequirements) == 24, "LP64 requirements");

static void message(const char* text) {
    size_t n = 0;
    if (text) {
        while (text[n])
            ++n;
        write(1, text, n);
        write(1, "\n", 1);
    }
}

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            message("FAIL: " #expr);                                                                                   \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define LOAD(type, name, instance)                                                                                     \
    PFN_##type name = (PFN_##type)get(instance, #type);                                                                \
    CHECK(name != NULL)

int main(void) {
    void* lib = dlopen("/run/podish-vulkan-direct/libvulkan-podish.so", 2);
    if (!lib) {
        message(dlerror());
        return 1;
    }
    PFN_vkGetInstanceProcAddr get = (PFN_vkGetInstanceProcAddr)dlsym(lib, "vkGetInstanceProcAddr");
    CHECK(get);
    CHECK(!get(NULL, "vkCreateDevice"));
    CHECK(!get(NULL, "vkEnumeratePhysicalDevices"));
    CHECK(!get(NULL, "vkNonexistentPodish"));
    LOAD(vkEnumerateInstanceVersion, version, NULL);
    uint32_t api = 0;
    CHECK(version(&api) == VK_SUCCESS && api == VK_API_VERSION_1_0);
    LOAD(vkEnumerateInstanceExtensionProperties, extensions, NULL);
    uint32_t count = 100;
    CHECK(extensions(NULL, &count, NULL) == VK_SUCCESS && count == 0);
    LOAD(vkCreateInstance, create, NULL);
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_0};
    VkInstanceCreateInfo info = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app};
    VkInstance instance = NULL;
    CHECK(create((const VkInstanceCreateInfo*)(uintptr_t)1, NULL, &instance) != VK_SUCCESS && !instance);
    CHECK(create(&info, (const VkAllocationCallbacks*)(uintptr_t)1, &instance) != VK_SUCCESS && !instance);
    info.pNext = &app;
    CHECK(create(&info, NULL, &instance) != VK_SUCCESS && instance == NULL);
    info.pNext = NULL;
    CHECK(create(&info, NULL, &instance) == VK_SUCCESS && instance);
    LOAD(vkEnumeratePhysicalDevices, enumerate, instance);
    LOAD(vkDestroyInstance, destroy, instance);
    LOAD(vkGetPhysicalDeviceProperties, properties, instance);
    LOAD(vkGetPhysicalDeviceFeatures, features, instance);
    LOAD(vkGetPhysicalDeviceMemoryProperties, memory, instance);
    LOAD(vkGetPhysicalDeviceQueueFamilyProperties, queues, instance);
    LOAD(vkCreateDevice, createDevice, instance);
    LOAD(vkGetDeviceProcAddr, getDevice, instance);
    count = 0;
    CHECK(enumerate(instance, &count, NULL) == VK_SUCCESS && count > 0 && count <= 64);
    VkPhysicalDevice physical[64] = {0};
    uint32_t capacity = 0;
    CHECK(enumerate(instance, &capacity, physical) == VK_INCOMPLETE && capacity == 0);
    capacity = count;
    CHECK(enumerate(instance, &capacity, physical) == VK_SUCCESS && capacity == count);
    VkPhysicalDeviceProperties p = {0};
    VkPhysicalDeviceFeatures f = {0};
    VkPhysicalDeviceMemoryProperties m = {0};
    properties(physical[0], &p);
    features(physical[0], &f);
    memory(physical[0], &m);
    CHECK(p.deviceName[0] && p.apiVersion == VK_API_VERSION_1_0 && m.memoryTypeCount > 0);
    message(p.deviceName);
    count = 0;
    queues(physical[0], &count, NULL);
    CHECK(count > 0);
    VkQueueFamilyProperties queue = {0};
    count = 1;
    queues(physical[0], &count, &queue);
    CHECK(count == 1 && queue.queueCount > 0);
    float priority = 1;
    VkDeviceQueueCreateInfo qci = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                   .queueFamilyIndex = 0,
                                   .queueCount = 1,
                                   .pQueuePriorities = &priority};
    VkDeviceCreateInfo dci = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, .queueCreateInfoCount = 1, .pQueueCreateInfos = &qci};
    VkDevice device = NULL;
    qci.queueFamilyIndex = UINT32_MAX;
    CHECK(createDevice(physical[0], &dci, NULL, &device) != VK_SUCCESS && !device);
    qci.queueFamilyIndex = 0;
    CHECK(createDevice(physical[0], &dci, NULL, &device) == VK_SUCCESS && device);
    PFN_vkCreateBuffer createBuffer = (PFN_vkCreateBuffer)getDevice(device, "vkCreateBuffer");
    PFN_vkDestroyBuffer destroyBuffer = (PFN_vkDestroyBuffer)getDevice(device, "vkDestroyBuffer");
    PFN_vkGetBufferMemoryRequirements requirements =
        (PFN_vkGetBufferMemoryRequirements)getDevice(device, "vkGetBufferMemoryRequirements");
    PFN_vkDestroyDevice destroyDevice = (PFN_vkDestroyDevice)getDevice(device, "vkDestroyDevice");
    CHECK(createBuffer && destroyBuffer && requirements && destroyDevice);
    CHECK(!getDevice(device, "vkCreateInstance") && !getDevice(device, "vkQueueSubmit"));
    VkBufferCreateInfo bci = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                              .size = 4096,
                              .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT,
                              .sharingMode = VK_SHARING_MODE_EXCLUSIVE};
    VkBuffer buffer = VK_NULL_HANDLE;
    bci.size = 0;
    CHECK(createBuffer(device, &bci, NULL, &buffer) != VK_SUCCESS && !buffer);
    bci.size = 4096;
    CHECK(createBuffer((VkDevice)instance, &bci, NULL, &buffer) != VK_SUCCESS && !buffer);
    CHECK(createBuffer(device, &bci, NULL, &buffer) == VK_SUCCESS && buffer);
    VkMemoryRequirements req = {0};
    requirements(device, buffer, &req);
    CHECK(req.size >= bci.size && req.alignment > 0 && req.memoryTypeBits != 0);
    VkDevice second = NULL;
    CHECK(createDevice(physical[0], &dci, NULL, &second) == VK_SUCCESS && second != device);
    req.size = 0;
    requirements(second, buffer, &req);
    CHECK(req.size == 0); // resource is scoped to its owning logical device
    destroyDevice(second, NULL);
    destroyBuffer(device, buffer, NULL);
    req.size = 0;
    requirements(device, buffer, &req);
    CHECK(req.size == 0); // stale resource token is not dispatched
    destroyDevice(device, NULL);
    destroy(instance, NULL);
    count = 0;
    CHECK(enumerate(instance, &count, NULL) != VK_SUCCESS);
    dlclose(lib);
    message("PASS: generated Vulkan instance/device/buffer bridge");
    return 0;
}
