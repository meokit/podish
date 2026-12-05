#include <dlfcn.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <unistd.h>
#include <vulkan/vulkan.h>
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL: %s\n", #x);                                                                         \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)
static PFN_vkQueueSubmit submit;
static VkQueue queue;
static VkFence fence;
static VkSubmitInfo submission;
static atomic_int returned;
static VkResult submitResult;
static void* worker(void* ignored) {
    (void)ignored;
    submitResult = submit(queue, 1, &submission, fence);
    atomic_store(&returned, 1);
    return NULL;
}
int main(int argc, char** argv) {
    CHECK(argc == 2);
    void* lib = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    CHECK(lib);
    PFN_vkGetInstanceProcAddr get = (PFN_vkGetInstanceProcAddr)dlsym(lib, "vk_icdGetInstanceProcAddr");
    CHECK(get);
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)get(NULL, "vkCreateInstance");
    CHECK(create);
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_3};
    VkInstanceCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app};
    VkInstance instance;
    CHECK(create(&ci, NULL, &instance) == VK_SUCCESS);
#define I(name)                                                                                                        \
    PFN_##name name = (PFN_##name)get(instance, #name);                                                                \
    CHECK(name)
    I(vkEnumeratePhysicalDevices);
    I(vkGetPhysicalDeviceQueueFamilyProperties);
    I(vkGetPhysicalDeviceMemoryProperties);
    I(vkCreateDevice);
    I(vkGetDeviceProcAddr);
    I(vkDestroyInstance);
    VkPhysicalDevice p;
    uint32_t n = 1;
    CHECK(vkEnumeratePhysicalDevices(instance, &n, &p) == VK_SUCCESS);
    VkQueueFamilyProperties q[32];
    n = 32;
    vkGetPhysicalDeviceQueueFamilyProperties(p, &n, q);
    CHECK(n && q[0].queueFlags & VK_QUEUE_GRAPHICS_BIT);
    float priority = 1;
    VkDeviceQueueCreateInfo qi = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, .queueCount = 1, .pQueuePriorities = &priority};
    VkPhysicalDeviceTimelineSemaphoreFeatures tf = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES, .timelineSemaphore = VK_TRUE};
    VkDeviceCreateInfo di = {.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                             .pNext = &tf,
                             .queueCreateInfoCount = 1,
                             .pQueueCreateInfos = &qi};
    VkDevice d;
    CHECK(vkCreateDevice(p, &di, NULL, &d) == VK_SUCCESS);
#define D(name)                                                                                                        \
    PFN_##name name = (PFN_##name)vkGetDeviceProcAddr(d, #name);                                                       \
    CHECK(name)
    D(vkGetDeviceQueue);
    D(vkCreateSemaphore);
    D(vkDestroySemaphore);
    D(vkSignalSemaphore);
    D(vkGetSemaphoreCounterValue);
    D(vkQueueSubmit);
    D(vkCreateFence);
    D(vkGetFenceStatus);
    D(vkWaitForFences);
    D(vkDestroyFence);
    D(vkCreateBuffer);
    D(vkGetBufferMemoryRequirements);
    D(vkAllocateMemory);
    D(vkBindBufferMemory);
    D(vkCreateCommandPool);
    D(vkAllocateCommandBuffers);
    D(vkBeginCommandBuffer);
    D(vkEndCommandBuffer);
    D(vkCmdFillBuffer);
    D(vkCmdPipelineBarrier);
    D(vkMapMemory);
    D(vkInvalidateMappedMemoryRanges);
    D(vkUnmapMemory);
    D(vkDestroyBuffer);
    D(vkFreeMemory);
    D(vkDestroyCommandPool);
    D(vkDestroyDevice);
    vkGetDeviceQueue(d, 0, 0, &queue);
    CHECK(queue);
    submit = vkQueueSubmit;
    VkSemaphoreTypeCreateInfo st = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                    .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE};
    VkSemaphoreCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &st};
    VkSemaphore sem;
    CHECK(vkCreateSemaphore(d, &si, NULL, &sem) == VK_SUCCESS);
    VkFenceCreateInfo fi = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    CHECK(vkCreateFence(d, &fi, NULL, &fence) == VK_SUCCESS);
    VkBufferCreateInfo bi = {
        .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = 4096, .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    VkBuffer buffer;
    CHECK(vkCreateBuffer(d, &bi, NULL, &buffer) == VK_SUCCESS);
    VkMemoryRequirements req;
    vkGetBufferMemoryRequirements(d, buffer, &req);
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(p, &mp);
    uint32_t type = 0;
    while (type < mp.memoryTypeCount && (!(req.memoryTypeBits & (1u << type)) ||
                                         !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
        type++;
    CHECK(type < mp.memoryTypeCount);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    VkDeviceMemory mem;
    CHECK(vkAllocateMemory(d, &ai, NULL, &mem) == VK_SUCCESS);
    CHECK(vkBindBufferMemory(d, buffer, mem, 0) == VK_SUCCESS);
    VkCommandPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    VkCommandPool pool;
    CHECK(vkCreateCommandPool(d, &pi, NULL, &pool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo ca = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBuffer cmd;
    CHECK(vkAllocateCommandBuffers(d, &ca, &cmd) == VK_SUCCESS);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(cmd, buffer, 0, 4096, 0xabcdef12);
    VkMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                               .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                               .dstAccessMask = VK_ACCESS_HOST_READ_BIT};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &barrier, 0, NULL, 0,
                         NULL);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    uint64_t wait = 1, signal = 2;
    VkPipelineStageFlags stage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkTimelineSemaphoreSubmitInfo ti = {.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                                        .waitSemaphoreValueCount = 1,
                                        .pWaitSemaphoreValues = &wait,
                                        .signalSemaphoreValueCount = 1,
                                        .pSignalSemaphoreValues = &signal};
    submission = (VkSubmitInfo){.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                                .pNext = &ti,
                                .waitSemaphoreCount = 1,
                                .pWaitSemaphores = &sem,
                                .pWaitDstStageMask = &stage,
                                .commandBufferCount = 1,
                                .pCommandBuffers = &cmd,
                                .signalSemaphoreCount = 1,
                                .pSignalSemaphores = &sem};
    pthread_t th;
    CHECK(!pthread_create(&th, NULL, worker, NULL));
    usleep(100000);
    printf("native submit returned prior host signal: %d, fence status=%d\n", atomic_load(&returned),
           vkGetFenceStatus(d, fence));
    fflush(stdout);
    CHECK(vkGetFenceStatus(d, fence) == VK_NOT_READY);
    VkSemaphoreSignalInfo s = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO, .semaphore = sem, .value = 1};
    CHECK(vkSignalSemaphore(d, &s) == VK_SUCCESS);
    CHECK(!pthread_join(th, NULL) && submitResult == VK_SUCCESS);
    CHECK(vkWaitForFences(d, 1, &fence, VK_TRUE, 5000000000ULL) == VK_SUCCESS);
    uint64_t value = 0;
    CHECK(vkGetSemaphoreCounterValue(d, sem, &value) == VK_SUCCESS && value == 2);
    void* map;
    CHECK(vkMapMemory(d, mem, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS);
    if (!(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {.sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = mem, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(d, 1, &r) == VK_SUCCESS);
    }
    for (int i = 0; i < 1024; i++)
        CHECK(((uint32_t*)map)[i] == 0xabcdef12);
    vkUnmapMemory(d, mem);
    vkDestroyCommandPool(d, pool, NULL);
    vkDestroyFence(d, fence, NULL);
    vkDestroyBuffer(d, buffer, NULL);
    vkFreeMemory(d, mem, NULL);
    vkDestroySemaphore(d, sem, NULL);
    vkDestroyDevice(d, NULL);
    vkDestroyInstance(instance, NULL);
    puts("PASS: actual native wait-before-host-signal GPU fill and fence readback");
    return 0;
}
