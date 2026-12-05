// Actual Bionic linker + generated bridge. All fills/copies execute on the
// real host Vulkan queue. No guest Vulkan loader, fake driver or CPU fill fallback.
#include <stddef.h>
#include <stdint.h>
#include <vulkan/vulkan.h>
#ifdef PODISH_VK_HAL_WRAPPERS
#include "direct-hal-abi.h"
extern int mincore(void*, size_t, unsigned char*);
#endif

extern void* dlopen(const char*, int);
extern void* dlsym(void*, const char*);
extern const char* dlerror(void);
extern int dlclose(void*);
extern int ioctl(int, unsigned long, ...);
extern long write(int, const void*, unsigned long);
extern int close(int);
extern int fork(void);
extern int waitpid(int, int*, int);
extern void _exit(int) __attribute__((noreturn));

_Static_assert(sizeof(VkMemoryAllocateInfo) == 32, "LP64 allocation");
_Static_assert(sizeof(VkMappedMemoryRange) == 40, "LP64 range");
_Static_assert(sizeof(VkCommandPoolCreateInfo) == 24, "LP64 pool");
_Static_assert(sizeof(VkCommandBufferAllocateInfo) == 32, "LP64 command allocate");
_Static_assert(sizeof(VkCommandBufferBeginInfo) == 32, "LP64 command begin");
_Static_assert(sizeof(VkBufferCopy) == 24, "LP64 copy");
_Static_assert(sizeof(VkSubmitInfo) == 72, "LP64 submit");
_Static_assert(offsetof(VkSubmitInfo, pCommandBuffers) == 48, "LP64 submit commands");

static void line(const char* text) {
    if (!text)
        return;
    size_t len = 0;
    while (text[len])
        ++len;
    write(1, text, len);
    write(1, "\n", 1);
}

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            line("FAIL: " #expr);                                                                                      \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define INSTANCE(name)                                                                                                 \
    PFN_##name name = (PFN_##name)get(instance, #name);                                                                \
    CHECK(name)
#define LOAD(name)                                                                                                     \
    PFN_##name name = (PFN_##name)deviceGet(device, #name);                                                            \
    CHECK(name)

struct api {
    PFN_vkCreateBuffer createBuffer;
    PFN_vkDestroyBuffer destroyBuffer;
    PFN_vkGetBufferMemoryRequirements requirements;
    PFN_vkAllocateMemory allocate;
    PFN_vkFreeMemory freeMemory;
    PFN_vkBindBufferMemory bind;
};
struct resource {
    VkBuffer buffer;
    VkDeviceMemory memory;
    VkDeviceSize allocationSize, bindOffset;
    VkMemoryPropertyFlags flags;
};
enum { Bytes = 4096 };

static int make_resource_usage(const struct api* a, VkDevice device, const VkPhysicalDeviceMemoryProperties* mp,
                               VkDeviceSize atom, int cpu, VkBufferUsageFlags usage, struct resource* r) {
    VkBufferCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = Bytes, .usage = usage};
    CHECK(a->createBuffer(device, &ci, NULL, &r->buffer) == VK_SUCCESS && r->buffer);
    VkMemoryRequirements req = {0};
    a->requirements(device, r->buffer, &req);
    CHECK(req.size >= Bytes && req.alignment && req.memoryTypeBits);
    int best = -1, rank = -1;
    for (uint32_t i = 0; i < mp->memoryTypeCount; ++i) {
        VkMemoryPropertyFlags f = mp->memoryTypes[i].propertyFlags;
        if (!(req.memoryTypeBits & (1u << i)) || (f & ~0xfu))
            continue;
        if (cpu && !(f & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT))
            continue;
        // CPU prefers coherent, GPU prefers device-local non-host-visible.
        int cpuScore = (f & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) ? 2 : 1;
#ifdef PODISH_VK_PREFER_NONCOHERENT
        cpuScore = 3 - cpuScore;
#endif
        int score = cpu ? cpuScore
                        : ((f & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT) ? 4 : 0) +
                              ((f & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) ? 0 : 2);
        if (score > rank) {
            rank = score;
            best = (int)i;
        }
    }
    CHECK(best >= 0);
    r->flags = mp->memoryTypes[best].propertyFlags;
    r->bindOffset = req.alignment; // exercise nonzero memory binding
    r->allocationSize = (req.size + r->bindOffset + atom - 1) & ~(atom - 1);
    VkMemoryAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                               .allocationSize = r->allocationSize,
                               .memoryTypeIndex = (uint32_t)best};
    // A failed guest output pointer must not create a native allocation.
    CHECK(a->allocate(device, &ai, NULL, (VkDeviceMemory*)(uintptr_t)1) != VK_SUCCESS);
    CHECK(a->allocate(device, &ai, NULL, &r->memory) == VK_SUCCESS && r->memory);
    CHECK(a->bind(device, r->buffer, r->memory, r->bindOffset) == VK_SUCCESS);
    return 0;
}
static int make_resource(const struct api* a, VkDevice device, const VkPhysicalDeviceMemoryProperties* mp,
                         VkDeviceSize atom, int cpu, struct resource* r) {
    return make_resource_usage(a, device, mp, atom, cpu,
                               VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT, r);
}
static VkMappedMemoryRange whole_range(const struct resource* r) {
    return (VkMappedMemoryRange){
        .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = r->memory, .offset = 0, .size = VK_WHOLE_SIZE};
}

#if (defined(PODISH_VK_DRAW) && !defined(PODISH_VK_SHADER_DISABLED)) || defined(PODISH_VK_COMPUTE)
#include "direct-compute-probe.h"
#endif
#ifdef PODISH_VK_IMAGE
#include "direct-image-probe.h"
#endif

#ifdef PODISH_VK_SYNC
#include "direct-event-probe.h"
#include "direct-sync-probe.h"
#endif

static int run_plane(PFN_vkGetInstanceProcAddr get, unsigned seed) {
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)get(NULL, "vkCreateInstance");
    CHECK(create);
    VkInstanceCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
    VkInstance instance = NULL;
    CHECK(create(&ci, NULL, &instance) == VK_SUCCESS && instance);
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(HAL_WRAPPER_WORDS(instance)[0] == PODISH_HAL_MAGIC);
#endif
    INSTANCE(vkDestroyInstance);
    INSTANCE(vkEnumeratePhysicalDevices);
    INSTANCE(vkGetPhysicalDeviceProperties);
    INSTANCE(vkGetPhysicalDeviceFeatures);
    INSTANCE(vkGetPhysicalDeviceMemoryProperties);
    INSTANCE(vkGetPhysicalDeviceQueueFamilyProperties);
    INSTANCE(vkCreateDevice);
    INSTANCE(vkGetDeviceProcAddr);
    VkPhysicalDevice physical = NULL;
    uint32_t count = 1;
    CHECK(vkEnumeratePhysicalDevices(instance, &count, &physical) >= VK_SUCCESS && count == 1 && physical);
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(HAL_WRAPPER_WORDS(physical)[0] == PODISH_HAL_MAGIC);
#endif
    VkPhysicalDeviceProperties props = {0};
    VkPhysicalDeviceMemoryProperties mp = {0};
    vkGetPhysicalDeviceProperties(physical, &props);
    VkPhysicalDeviceFeatures features;
    unsigned char* featureBytes = (unsigned char*)&features;
    for (unsigned i = 0; i < sizeof(features); ++i)
        featureBytes[i] = 0xff;
    vkGetPhysicalDeviceFeatures(physical, &features);
    CHECK(features.robustBufferAccess == VK_TRUE && features.independentBlend == VK_TRUE);
    for (unsigned i = sizeof(VkBool32); i < sizeof(features); ++i)
        if (i < offsetof(VkPhysicalDeviceFeatures, independentBlend) ||
            i >= offsetof(VkPhysicalDeviceFeatures, independentBlend) + sizeof(VkBool32))
            CHECK(featureBytes[i] == 0);
    // Keep the old data-plane fixture on the feature-disabled path.
    features.independentBlend = VK_FALSE;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    CHECK(props.deviceName[0] && mp.memoryTypeCount && props.limits.nonCoherentAtomSize);
    if (seed == 0)
        line(props.deviceName);
    VkQueueFamilyProperties qp[256];
    count = 256;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &count, qp);
    CHECK(count > 0 && count <= 256);
    for (uint32_t i = 0; i < count; ++i)
        CHECK(!(qp[i].queueFlags & VK_QUEUE_SPARSE_BINDING_BIT));
    uint32_t family = UINT32_MAX;
    for (uint32_t i = 0; i < count; ++i) {
#ifdef PODISH_VK_IMAGE
        if (qp[i].queueCount && (qp[i].queueFlags & VK_QUEUE_GRAPHICS_BIT)) {
#else
        if (qp[i].queueCount && (qp[i].queueFlags & (VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT))) {
#endif
            family = i;
            break;
        }
    }
    CHECK(family != UINT32_MAX);
    float priority = 1;
    VkDeviceQueueCreateInfo qci = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                   .queueFamilyIndex = family,
                                   .queueCount = 1,
                                   .pQueuePriorities = &priority};
    VkDeviceCreateInfo dci = {.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                              .queueCreateInfoCount = 1,
                              .pQueueCreateInfos = &qci,
                              .pEnabledFeatures = &features};
    VkDevice device = NULL;
    features.robustBufferAccess = 2;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    features.robustBufferAccess = VK_FALSE;
    features.sparseBinding = VK_TRUE;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    features.sparseBinding = VK_FALSE;
    features.robustBufferAccess = VK_TRUE;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_SUCCESS && device);
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(HAL_WRAPPER_WORDS(device)[0] == PODISH_HAL_MAGIC);
#endif
    PFN_vkGetDeviceProcAddr deviceGet = vkGetDeviceProcAddr;

    LOAD(vkDestroyDevice);
    LOAD(vkGetDeviceQueue);
    LOAD(vkQueueWaitIdle);
    LOAD(vkDeviceWaitIdle);
    LOAD(vkCreateBuffer);
    LOAD(vkDestroyBuffer);
    LOAD(vkGetBufferMemoryRequirements);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkBindBufferMemory);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkFlushMappedMemoryRanges);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkCreateCommandPool);
    LOAD(vkDestroyCommandPool);
    LOAD(vkResetCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkCmdFillBuffer);
    LOAD(vkCmdCopyBuffer);
    LOAD(vkQueueSubmit);
    CHECK(deviceGet(device, "vkCreateImage") && !deviceGet(device, "vkCreateSwapchainKHR"));
    VkQueue queue = NULL;
    vkGetDeviceQueue(device, family, 1, &queue);
    CHECK(!queue);
    vkGetDeviceQueue(device, family, 0, &queue);
    CHECK(queue);
    // The new long request is recognized but may not masquerade as a
    // compact operation. Validate actual guest ioctl size/descriptor gate.
#ifdef PODISH_VK_HAL_WRAPPERS
    int longFd = HAL_WRAPPER_FD(queue);
    unsigned long longRequest = 0xc0705057UL;
#else
    int longFd = (int)(uintptr_t)queue;
    unsigned long longRequest = 0xc0705056UL;
#endif
    uint64_t wrongFrame[14] = {25, (uintptr_t)queue, 0, 0, 0, 0, 0, (uint64_t)longFd};
    CHECK(ioctl(longFd, longRequest, wrongFrame) != 0 && wrongFrame[0] == 25);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(HAL_WRAPPER_WORDS(queue)[0] == PODISH_HAL_MAGIC);
    VkQueue again = NULL;
    vkGetDeviceQueue(device, family, 0, &again);
    CHECK(again == queue);
    HAL_WRAPPER_WORDS(queue)[0] = (uintptr_t)get;
    HAL_WRAPPER_WORDS(queue)[1] = 0;
#endif

    // An inherited descriptor must not grant the child access to the parent's
    // native objects. Run before worker threads start; parent remains usable.
    if (seed == 0) {
#ifdef PODISH_VK_HAL_WRAPPERS
        int queueFd = HAL_WRAPPER_FD(queue);
#endif
        int child = fork();
        CHECK(child >= 0);
        if (child == 0) {
#ifdef PODISH_VK_HAL_WRAPPERS
            uint64_t frame[8] = {25, (uint64_t)(uintptr_t)queue, 0, 0, 0, 0, 0, (uint64_t)queueFd};
            unsigned char vec = 0;
            int missing = mincore((void*)((uintptr_t)queue & ~(uintptr_t)4095), 4096, &vec) != 0;
            _exit(missing && ioctl(queueFd, PODISH_HAL_REQUEST, frame) != 0 ? 0 : 1);
#else
            _exit(vkQueueWaitIdle(queue) == VK_SUCCESS ? 1 : 0);
#endif
        }
        int status = -1;
        CHECK(waitpid(child, &status, 0) == child && status == 0);
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        line("PASS: inherited descriptor cannot dispatch outside owning guest process");
    }

    struct api api = {vkCreateBuffer,   vkDestroyBuffer, vkGetBufferMemoryRequirements,
                      vkAllocateMemory, vkFreeMemory,    vkBindBufferMemory};
#if (defined(PODISH_VK_DRAW) && !defined(PODISH_VK_SHADER_DISABLED)) || defined(PODISH_VK_COMPUTE)
    if (qp[family].queueFlags & VK_QUEUE_COMPUTE_BIT) {
        CHECK(run_compute(deviceGet, device, queue, family, &api, &mp, props.limits.nonCoherentAtomSize, seed, 0) == 0);
        CHECK(run_compute(deviceGet, device, queue, family, &api, &mp, props.limits.nonCoherentAtomSize, seed, 1) == 0);
    } else
        line("SKIP: selected queue has no compute support");
#endif
#ifdef PODISH_VK_IMAGE
    VkDevice foreignGraphicsDevice = NULL;
    if (seed == 0)
        CHECK(vkCreateDevice(physical, &dci, NULL, &foreignGraphicsDevice) == VK_SUCCESS && foreignGraphicsDevice);
    CHECK(run_image(get, instance, physical, deviceGet, device, queue, family, &mp, props.limits.nonCoherentAtomSize,
                    &api, seed, foreignGraphicsDevice) == 0);
    if (foreignGraphicsDevice)
        vkDestroyDevice(foreignGraphicsDevice, NULL);
#endif
    struct resource src = {0}, dst = {0}, gpu = {0};
    VkDeviceSize atom = props.limits.nonCoherentAtomSize;
    CHECK(make_resource(&api, device, &mp, atom, 1, &src) == 0);
    CHECK(make_resource(&api, device, &mp, atom, 1, &dst) == 0);
    CHECK(make_resource(&api, device, &mp, atom, 0, &gpu) == 0);
    int srcCoherent = (src.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) != 0;
    int dstCoherent = (dst.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) != 0;
    if (seed == 0) {
        line(srcCoherent && dstCoherent ? "CPU buffers: coherent staging"
                                        : "CPU buffers: explicit noncoherent flush/invalidate");
#ifdef PODISH_VK_PREFER_NONCOHERENT
        if (srcCoherent || dstCoherent)
            line("SKIP: a requested noncoherent host-visible buffer type is unavailable");
#endif
        line((gpu.flags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) ? "GPU buffer: host-visible type, never mapped"
                                                               : "GPU buffer: device-only memory, never mapped");
    }
    VkMemoryAllocateInfo oversized = {.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                                      .allocationSize = 32ULL * 1024 * 1024 + 1,
                                      .memoryTypeIndex = 0};
    // Find the type selected for src rather than assume driver type zero.
    for (uint32_t i = 0; i < mp.memoryTypeCount; ++i)
        if (mp.memoryTypes[i].propertyFlags == src.flags) {
            oversized.memoryTypeIndex = i;
            break;
        }
    VkDeviceMemory tooLarge = VK_NULL_HANDLE;
    CHECK(vkAllocateMemory(device, &oversized, NULL, &tooLarge) == VK_ERROR_OUT_OF_DEVICE_MEMORY && !tooLarge);
    void* srcMap = NULL;
    void* dstMap = NULL;
    CHECK(vkMapMemory(device, src.memory, 0, VK_WHOLE_SIZE, 0, (void**)(uintptr_t)1) != VK_SUCCESS);
    CHECK(vkMapMemory(device, src.memory, 0, VK_WHOLE_SIZE, 0, &srcMap) == VK_SUCCESS && srcMap);
    CHECK(vkMapMemory(device, dst.memory, 0, VK_WHOLE_SIZE, 0, &dstMap) == VK_SUCCESS && dstMap);
    unsigned char* source = (unsigned char*)srcMap + src.bindOffset;
    unsigned char* dest = (unsigned char*)dstMap + dst.bindOffset;
    for (unsigned i = 0; i < Bytes; ++i) {
        source[i] = (unsigned char)(i * 37 + seed * 11 + 9);
        dest[i] = 0xee;
    }
    VkMappedMemoryRange srcRange = whole_range(&src), dstRange = whole_range(&dst);
    if (!srcCoherent)
        CHECK(vkFlushMappedMemoryRanges(device, 1, &srcRange) == VK_SUCCESS);
    if (!dstCoherent)
        CHECK(vkFlushMappedMemoryRanges(device, 1, &dstRange) == VK_SUCCESS);
    VkCommandPoolCreateInfo pci = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                                   .flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                                   .queueFamilyIndex = family};
    VkCommandPool pool = VK_NULL_HANDLE;
    pci.queueFamilyIndex = UINT32_MAX;
    CHECK(vkCreateCommandPool(device, &pci, NULL, &pool) != VK_SUCCESS && !pool);
    pci.queueFamilyIndex = family;
    CHECK(vkCreateCommandPool(device, &pci, NULL, (VkCommandPool*)(uintptr_t)1) != VK_SUCCESS);
    CHECK(vkCreateCommandPool(device, &pci, NULL, &pool) == VK_SUCCESS && pool);
    VkCommandBufferAllocateInfo cai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                       .commandPool = pool,
                                       .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                       .commandBufferCount = 1};
    VkCommandBuffer command = NULL;
    cai.level = (VkCommandBufferLevel)UINT32_MAX;
    CHECK(vkAllocateCommandBuffers(device, &cai, &command) != VK_SUCCESS && !command);
    cai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    CHECK(vkAllocateCommandBuffers(device, &cai, (VkCommandBuffer*)(uintptr_t)1) != VK_SUCCESS);
    CHECK(vkAllocateCommandBuffers(device, &cai, &command) == VK_SUCCESS && command);
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(HAL_WRAPPER_WORDS(command)[0] == PODISH_HAL_MAGIC);
    uint64_t diagnosticToken = HAL_WRAPPER_WORDS(command)[1];
    HAL_WRAPPER_WORDS(command)[0] = (uintptr_t)get;
    HAL_WRAPPER_WORDS(command)[1] = 0;
    VkCommandBuffer wrong = (VkCommandBuffer)queue;
    vkFreeCommandBuffers(device, pool, 1, &wrong); // wrong kind in nested guest array
    VkCommandBuffer dup[2] = {command, command};
    vkFreeCommandBuffers(device, pool, 2, dup); // duplicate wrapper cannot free real object
#endif
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
                                      .flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT};
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
    VkBufferCopy copy = {.srcOffset = 128, .dstOffset = 512, .size = 1024};
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdCopyBuffer(command, src.buffer, dst.buffer, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit((VkQueue)device, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
    submit.pCommandBuffers = (VkCommandBuffer*)(uintptr_t)1;
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
#ifdef PODISH_VK_HAL_WRAPPERS
    submit.pCommandBuffers = &wrong;
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
    VkCommandBuffer tokenNotWrapper = (VkCommandBuffer)(uintptr_t)diagnosticToken;
    submit.pCommandBuffers = &tokenNotWrapper;
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
#endif
    submit.pCommandBuffers = &command;
    // The same Vulkan function pointer does not grant access to another
    // device's resources or command stream.
    VkDevice otherDevice = NULL;
    CHECK(vkCreateDevice(physical, &dci, NULL, &otherDevice) == VK_SUCCESS && otherDevice);
    VkQueue otherQueue = NULL;
    vkGetDeviceQueue(otherDevice, family, 0, &otherQueue);
    CHECK(otherQueue && vkQueueSubmit(otherQueue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
    VkBufferCreateInfo otherBci = {
        .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = Bytes, .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    VkBuffer otherBuffer = VK_NULL_HANDLE;
    CHECK(vkCreateBuffer(otherDevice, &otherBci, NULL, &otherBuffer) == VK_SUCCESS && otherBuffer);
    CHECK(vkBindBufferMemory(otherDevice, otherBuffer, src.memory, 0) != VK_SUCCESS);
    vkDestroyBuffer(otherDevice, otherBuffer, NULL);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    if (!dstCoherent)
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &dstRange) == VK_SUCCESS);
    for (unsigned i = 0; i < Bytes; ++i) {
        unsigned char expected = (i >= 512 && i < 1536) ? source[i - 512 + 128] : 0xee;
        CHECK(dest[i] == expected);
    }
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS); // one-time command
    vkUnmapMemory(device, dst.memory);
    CHECK(vkMapMemory(device, dst.memory, 0, VK_WHOLE_SIZE, 0, &dstMap) == VK_SUCCESS && dstMap);
    dest = (unsigned char*)dstMap + dst.bindOffset;
    if (!dstCoherent)
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &dstRange) == VK_SUCCESS);
    for (unsigned i = 0; i < Bytes; ++i) {
        unsigned char expected = (i >= 512 && i < 1536) ? source[i - 512 + 128] : 0xee;
        CHECK(dest[i] == expected);
    }

#ifdef PODISH_VK_SYNC
    CHECK(run_gpu_events(deviceGet, device, otherDevice, queue, command, gpu.buffer, src.buffer, dst.buffer, source,
                         dest, srcRange, dstRange, srcCoherent, dstCoherent, seed) == 0);
    CHECK(run_sync(deviceGet, device, otherDevice, queue, command, dst.buffer, dest, dstRange, dstCoherent,
                   qp[family].timestampValidBits, seed) == 0);
    if (!dstCoherent)
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &dstRange) == VK_SUCCESS);
    for (unsigned i = 0; i < Bytes / 4; ++i)
        CHECK(((uint32_t*)dest)[i] == 0x17283940);
    line("PASS: fenced GPU fill and semaphore-ordered readback (4096 bytes)");
#endif
    vkDestroyDevice(otherDevice, NULL);

    // The source of the second copy is an allocation never mapped by this guest.
    // A CPU upload path cannot produce the expected GPU fill contents.
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    uint32_t pattern = 0x7251ac39u ^ seed;
    vkCmdFillBuffer(command, gpu.buffer, 0, VK_WHOLE_SIZE, pattern);
    copy = (VkBufferCopy){.size = Bytes};
    vkCmdCopyBuffer(command, gpu.buffer, dst.buffer, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkDeviceWaitIdle(device) == VK_SUCCESS);
    if (!dstCoherent)
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &dstRange) == VK_SUCCESS);
    for (unsigned i = 0; i < Bytes / 4; ++i)
        CHECK(((uint32_t*)dest)[i] == pattern);

    // Repeat GPU fill and copy in different submissions. The driver-side
    // transfer barrier also orders subsequent work on the same queue.
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    pattern ^= 0x1188ee55;
    vkCmdFillBuffer(command, gpu.buffer, 0, VK_WHOLE_SIZE, pattern);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdCopyBuffer(command, gpu.buffer, dst.buffer, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    if (!dstCoherent)
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &dstRange) == VK_SUCCESS);
    for (unsigned i = 0; i < Bytes / 4; ++i)
        CHECK(((uint32_t*)dest)[i] == pattern);

    // A partial coherent mapping receives only its overlapping destination.
    vkUnmapMemory(device, dst.memory);
    dstMap = NULL;
    if (dstCoherent) {
        VkDeviceSize partial = dst.bindOffset + 512;
        CHECK(vkMapMemory(device, dst.memory, partial, 512, 0, &dstMap) == VK_SUCCESS && dstMap);
        CHECK(vkResetCommandPool(device, pool, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdFillBuffer(command, dst.buffer, 256, 1024, 0x31415926);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
        for (unsigned i = 0; i < 512 / 4; ++i)
            CHECK(((uint32_t*)dstMap)[i] == 0x31415926);
        vkUnmapMemory(device, dst.memory);
        CHECK(vkMapMemory(device, dst.memory, 0, VK_WHOLE_SIZE, 0, &dstMap) == VK_SUCCESS);
        dest = (unsigned char*)dstMap + dst.bindOffset;
        for (unsigned i = 0; i < Bytes / 4; ++i) {
            uint32_t expected = (i >= 256 / 4 && i < (256 + 1024) / 4) ? 0x31415926 : pattern;
            CHECK(((uint32_t*)dest)[i] == expected);
        }
        vkUnmapMemory(device, dst.memory);
    }
    vkUnmapMemory(device, src.memory);

    // Rejected void command must poison the recording rather than send a
    // malformed native command. Reset recovers the original native object.
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(command, gpu.buffer, 1, 4, 0);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdCopyBuffer(command, src.buffer, dst.buffer, 1, NULL);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(command, gpu.buffer, 0, 4, 0);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    vkDestroyBuffer(device, gpu.buffer, NULL);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
    vkFreeMemory(device, gpu.memory, NULL);
#ifdef PODISH_VK_SMP
    if (seed == 4) {
        void* abandonedMap = NULL;
        CHECK(vkMapMemory(device, src.memory, 0, VK_WHOLE_SIZE, 0, &abandonedMap) == VK_SUCCESS && abandonedMap);
#ifdef PODISH_VK_HAL_WRAPPERS
        CHECK(close(HAL_WRAPPER_FD(instance)) == 0);
#else
        CHECK(close((int)(uintptr_t)instance) == 0);
#endif
        CHECK(vkQueueWaitIdle(queue) != VK_SUCCESS);
        line("PASS: SMP abandoned descriptor cleans live command pool, bound memory and mapping");
        return 0;
    }
#endif
    vkFreeCommandBuffers(device, pool, 1, &command);
    vkFreeCommandBuffers(device, pool, 1, &command);
    CHECK(vkBeginCommandBuffer(command, &begin) != VK_SUCCESS);
    command = NULL;
    CHECK(vkAllocateCommandBuffers(device, &cai, &command) == VK_SUCCESS);
    vkDestroyCommandPool(device, pool, NULL); // implicitly frees remaining command
    CHECK(vkBeginCommandBuffer(command, &begin) != VK_SUCCESS);
    vkDestroyBuffer(device, src.buffer, NULL);
    vkDestroyBuffer(device, dst.buffer, NULL);
    vkFreeMemory(device, src.memory, NULL);
    vkFreeMemory(device, dst.memory, NULL);
    vkDestroyDevice(device, NULL);
    vkDestroyInstance(instance, NULL);
    return 0;
}

#ifdef PODISH_VK_SMP
typedef long guest_pthread_t;
extern int pthread_create(guest_pthread_t*, const void*, void* (*)(void*), void*);
extern int pthread_join(guest_pthread_t, void**);
extern int sched_yield(void);
struct worker {
    PFN_vkGetInstanceProcAddr get;
    unsigned seed;
    int* ready;
};
static void* worker_run(void* argument) {
    struct worker* worker = argument;
    __atomic_fetch_add(worker->ready, 1, __ATOMIC_SEQ_CST);
    while (__atomic_load_n(worker->ready, __ATOMIC_SEQ_CST) != 4)
        sched_yield();
    return (void*)(uintptr_t)run_plane(worker->get, worker->seed);
}
#endif

int main(void) {
#ifdef PODISH_VK_HAL_WRAPPERS
    void* lib = dlopen("/run/podish-vulkan-direct/vulkan.podish-direct.so", 2);
#else
    void* lib = dlopen("/run/podish-vulkan-direct/libvulkan-podish.so", 2);
#endif
    if (!lib) {
        line(dlerror());
        return 1;
    }
#ifdef PODISH_VK_HAL_WRAPPERS
    struct hal_module* module = dlsym(lib, "HMI");
    struct hal_device* hal = NULL;
    CHECK(module && module->methods->open(module, "vk0", (struct hal_device_common**)&hal) == 0 && hal);
    PFN_vkGetInstanceProcAddr get = hal->get;
#else
    PFN_vkGetInstanceProcAddr get = (PFN_vkGetInstanceProcAddr)dlsym(lib, "vkGetInstanceProcAddr");
#endif
    CHECK(get);
    CHECK(run_plane(get, 0) == 0);
    line("PASS: real Vulkan GPU copy 1024 bytes, GPU fill/copy 4096 bytes, mapped readback and lifetime checks");
#ifdef PODISH_VK_SMP
    int ready = 0;
    guest_pthread_t threads[4];
    struct worker workers[4];
    for (int i = 0; i < 4; ++i) {
        workers[i] = (struct worker){get, (unsigned)i + 1, &ready};
        CHECK(pthread_create(&threads[i], NULL, worker_run, &workers[i]) == 0);
    }
    for (int i = 0; i < 4; ++i) {
        void* result = (void*)1;
        CHECK(pthread_join(threads[i], &result) == 0 && !result);
    }
    line("PASS: 4 concurrent independent Vulkan GPU data-plane lifetimes");
#endif
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(hal->common.close(&hal->common) == 0);
    line("PASS: HAL dispatch wrappers and nested command handles on real GPU data plane");
#endif
    dlclose(lib);
    return 0;
}
