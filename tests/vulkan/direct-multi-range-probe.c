// Independent Bionic test: actual Vulkan transfers and multi-range host sync.
#include <stddef.h>
#include <stdint.h>
#include <vulkan/vulkan.h>
extern void* dlopen(const char*, int);
extern void* dlsym(void*, const char*);
extern int dlclose(void*);
extern long write(int, const void*, unsigned long);
static void line(const char* s) {
    size_t n = 0;
    while (s[n])
        ++n;
    write(1, s, n);
    write(1, "\n", 1);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            line("FAIL: " #x);                                                                                         \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define I(name)                                                                                                        \
    PFN_##name name = (PFN_##name)get(instance, #name);                                                                \
    CHECK(name)
#define D(name)                                                                                                        \
    PFN_##name name = (PFN_##name)gdpa(device, #name);                                                                 \
    CHECK(name)
enum { N = 4, BYTES = 4096 };
int main(void) {
    void* lib = dlopen("/run/podish-vulkan-direct/libvulkan-podish.so", 2);
    CHECK(lib);
    PFN_vkGetInstanceProcAddr get = (PFN_vkGetInstanceProcAddr)dlsym(lib, "vkGetInstanceProcAddr");
    CHECK(get);
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)get(NULL, "vkCreateInstance");
    CHECK(create);
    VkInstanceCreateInfo ici = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
    VkInstance instance = VK_NULL_HANDLE;
    CHECK(create(&ici, NULL, &instance) == VK_SUCCESS && instance);
    I(vkDestroyInstance);
    I(vkEnumeratePhysicalDevices);
    I(vkGetPhysicalDeviceMemoryProperties);
    I(vkGetPhysicalDeviceQueueFamilyProperties);
    I(vkCreateDevice);
    I(vkGetDeviceProcAddr);
    uint32_t count = 1;
    VkPhysicalDevice physical = VK_NULL_HANDLE;
    CHECK(vkEnumeratePhysicalDevices(instance, &count, &physical) == VK_SUCCESS && count == 1 && physical);
    VkPhysicalDeviceMemoryProperties mp = {0};
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkQueueFamilyProperties qp[256];
    count = 256;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &count, qp);
    CHECK(count && count <= 256);
    uint32_t family = UINT32_MAX;
    for (uint32_t i = 0; i < count; ++i)
        if (qp[i].queueCount && (qp[i].queueFlags & (VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT))) {
            family = i;
            break;
        }
    CHECK(family != UINT32_MAX);
    float priority = 1;
    VkDeviceQueueCreateInfo qci = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                   .queueFamilyIndex = family,
                                   .queueCount = 1,
                                   .pQueuePriorities = &priority};
    VkDeviceCreateInfo dci = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, .queueCreateInfoCount = 1, .pQueueCreateInfos = &qci};
    VkDevice device = VK_NULL_HANDLE;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_SUCCESS && device);
    PFN_vkGetDeviceProcAddr gdpa = vkGetDeviceProcAddr;
    D(vkDestroyDevice);
    D(vkGetDeviceQueue);
    D(vkQueueWaitIdle);
    D(vkCreateBuffer);
    D(vkDestroyBuffer);
    D(vkGetBufferMemoryRequirements);
    D(vkAllocateMemory);
    D(vkFreeMemory);
    D(vkBindBufferMemory);
    D(vkMapMemory);
    D(vkUnmapMemory);
    D(vkFlushMappedMemoryRanges);
    D(vkInvalidateMappedMemoryRanges);
    D(vkCreateCommandPool);
    D(vkDestroyCommandPool);
    D(vkAllocateCommandBuffers);
    D(vkBeginCommandBuffer);
    D(vkEndCommandBuffer);
    D(vkCmdCopyBuffer);
    D(vkCmdPipelineBarrier);
    D(vkQueueSubmit);
    VkQueue queue = VK_NULL_HANDLE;
    vkGetDeviceQueue(device, family, 0, &queue);
    CHECK(queue);
    VkBuffer buffers[N] = {0};
    VkDeviceMemory memory[N] = {0};
    unsigned char* mapped[N] = {0};
    VkMappedMemoryRange ranges[N];
    for (unsigned i = 0; i < N; ++i) {
        // Coherent exposed types are import aliases. Separate usages avoid the
        // driver's restricted dual-transfer host-import combination.
#ifdef PODISH_MULTI_RANGE_DIRECT
        VkBufferUsageFlags usage = i < 2 ? VK_BUFFER_USAGE_TRANSFER_SRC_BIT : VK_BUFFER_USAGE_TRANSFER_DST_BIT;
#else
        VkBufferUsageFlags usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT;
#endif
        VkBufferCreateInfo bci = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = BYTES, .usage = usage};
        CHECK(vkCreateBuffer(device, &bci, NULL, &buffers[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetBufferMemoryRequirements(device, buffers[i], &req);
        uint32_t type = UINT32_MAX;
        VkMemoryPropertyFlags required = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT;
#ifdef PODISH_MULTI_RANGE_DIRECT
        required |= VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
#endif
        for (uint32_t j = 0; j < mp.memoryTypeCount; ++j)
            if ((req.memoryTypeBits & (1u << j)) && (mp.memoryTypes[j].propertyFlags & required) == required) {
                type = j;
                break;
            }
#ifdef PODISH_MULTI_RANGE_DIRECT
        if (type == UINT32_MAX) {
            vkDestroyBuffer(device, buffers[i], NULL);
            for (unsigned k = 0; k < i; ++k) {
                vkUnmapMemory(device, memory[k]);
                vkDestroyBuffer(device, buffers[k], NULL);
                vkFreeMemory(device, memory[k], NULL);
            }
            vkDestroyDevice(device, NULL);
            vkDestroyInstance(instance, NULL);
            dlclose(lib);
            line("SKIP: no compatible coherent host-import memory type");
            return 0;
        }
#endif
        CHECK(type != UINT32_MAX && req.size >= BYTES);
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &memory[i]) == VK_SUCCESS);
        CHECK(vkBindBufferMemory(device, buffers[i], memory[i], 0) == VK_SUCCESS);
        CHECK(vkMapMemory(device, memory[i], 0, VK_WHOLE_SIZE, 0, (void**)&mapped[i]) == VK_SUCCESS && mapped[i]);
        ranges[i] = (VkMappedMemoryRange){
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory[i], .offset = 0, .size = VK_WHOLE_SIZE};
        for (unsigned j = 0; j < BYTES; ++j)
            mapped[i][j] = i < 2 ? (unsigned char)(j * 17u + i * 71u) : 0;
    }
    CHECK(vkFlushMappedMemoryRanges(device, N, ranges) == VK_SUCCESS);
    VkCommandPoolCreateInfo pci = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
    VkCommandPool pool = VK_NULL_HANDLE;
    CHECK(vkCreateCommandPool(device, &pci, NULL, &pool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo cai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                       .commandPool = pool,
                                       .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                       .commandBufferCount = 1};
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    VkCommandBufferBeginInfo bi = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkBeginCommandBuffer(cmd, &bi) == VK_SUCCESS);
    VkBufferCopy copy = {.size = BYTES};
    vkCmdCopyBuffer(cmd, buffers[0], buffers[2], 1, &copy);
    vkCmdCopyBuffer(cmd, buffers[1], buffers[3], 1, &copy);
    VkMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                               .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                               .dstAccessMask = VK_ACCESS_HOST_READ_BIT};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &barrier, 0, NULL, 0,
                         NULL);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    CHECK(vkInvalidateMappedMemoryRanges(device, 2, &ranges[2]) == VK_SUCCESS);
    for (unsigned i = 0; i < 2; ++i)
        for (unsigned j = 0; j < BYTES; ++j)
            CHECK(mapped[i + 2][j] == (unsigned char)(j * 17u + i * 71u));
    vkDestroyCommandPool(device, pool, NULL);
    for (unsigned i = 0; i < N; ++i) {
        vkUnmapMemory(device, memory[i]);
        vkDestroyBuffer(device, buffers[i], NULL);
        vkFreeMemory(device, memory[i], NULL);
    }
    vkDestroyDevice(device, NULL);
    vkDestroyInstance(instance, NULL);
    dlclose(lib);
#ifdef PODISH_MULTI_RANGE_DIRECT
    line("PASS: direct multi-range flush and invalidate, two GPU copies, 8192 checked bytes");
#else
    line("PASS: multi-range flush and invalidate, two GPU copies, 8192 checked bytes");
#endif
    return 0;
}
