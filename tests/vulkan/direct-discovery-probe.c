// Load the experimental bridge explicitly, never replacing Android's libvulkan.
#include <stddef.h>
#include <stdint.h>
#include <vulkan/vulkan.h>
#ifdef PODISH_VK_HAL_WRAPPERS
#include "direct-hal-abi.h"
extern int close(int);
extern int madvise(void*, size_t, int);
#endif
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
_Static_assert(sizeof(VkMemoryAllocateInfo) == 32, "LP64 memory allocate info");
_Static_assert(sizeof(VkMappedMemoryRange) == 40, "LP64 mapped range");
_Static_assert(offsetof(VkPhysicalDeviceProperties, limits.minMemoryMapAlignment) == 600, "LP64 map alignment");
_Static_assert(offsetof(VkPhysicalDeviceProperties, limits.nonCoherentAtomSize) == 792, "LP64 atom size");
_Static_assert(offsetof(VkPhysicalDeviceMemoryProperties, memoryHeaps) == 264, "LP64 memory heaps");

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

#ifdef PODISH_VK_SMP
typedef long guest_pthread_t;
extern int pthread_create(guest_pthread_t*, const void*, void* (*)(void*), void*);
extern int pthread_join(guest_pthread_t, void**);
extern int sched_yield(void);
extern int close(int);

struct worker_context {
    PFN_vkCreateInstance create;
    PFN_vkGetInstanceProcAddr get;
    PFN_vkCreateBuffer createBuffer;
    PFN_vkGetBufferMemoryRequirements requirements;
    PFN_vkDestroyBuffer destroyBuffer;
    VkDevice shared;
    int ready;
};

static void* worker(void* pointer) {
    struct worker_context* context = pointer;
    __atomic_fetch_add(&context->ready, 1, __ATOMIC_SEQ_CST);
    while (__atomic_load_n(&context->ready, __ATOMIC_SEQ_CST) != 4)
        sched_yield();
    for (int i = 0; i < 8; ++i) {
        VkInstanceCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
        VkInstance instance = NULL;
        if (context->create(&ci, NULL, &instance) != VK_SUCCESS || !instance)
            return (void*)1;
        PFN_vkEnumeratePhysicalDevices enumerate =
            (PFN_vkEnumeratePhysicalDevices)context->get(instance, "vkEnumeratePhysicalDevices");
        PFN_vkDestroyInstance destroy = (PFN_vkDestroyInstance)context->get(instance, "vkDestroyInstance");
        uint32_t count = 0;
        if (!enumerate || !destroy || enumerate(instance, &count, NULL) != VK_SUCCESS || count == 0)
            return (void*)2;
        destroy(instance, NULL);
        VkBufferCreateInfo bci = {
            .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = 4096, .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT};
        VkBuffer buffer = VK_NULL_HANDLE;
        VkMemoryRequirements req = {0};
        if (context->createBuffer(context->shared, &bci, NULL, &buffer) != VK_SUCCESS || !buffer)
            return (void*)3;
        context->requirements(context->shared, buffer, &req);
        if (req.size < bci.size || !req.memoryTypeBits)
            return (void*)4;
        context->destroyBuffer(context->shared, buffer, NULL);
    }
    return NULL;
}
#endif

static int memory_probe(PFN_vkGetDeviceProcAddr get, VkDevice device, VkBuffer buffer, VkMemoryRequirements req,
                        const VkPhysicalDeviceMemoryProperties* memory, const VkPhysicalDeviceProperties* props,
                        uint32_t family) {
    PFN_vkAllocateMemory allocate = (PFN_vkAllocateMemory)get(device, "vkAllocateMemory");
    PFN_vkFreeMemory freeMemory = (PFN_vkFreeMemory)get(device, "vkFreeMemory");
    PFN_vkBindBufferMemory bind = (PFN_vkBindBufferMemory)get(device, "vkBindBufferMemory");
    PFN_vkMapMemory map = (PFN_vkMapMemory)get(device, "vkMapMemory");
    PFN_vkUnmapMemory unmap = (PFN_vkUnmapMemory)get(device, "vkUnmapMemory");
    PFN_vkFlushMappedMemoryRanges flush = (PFN_vkFlushMappedMemoryRanges)get(device, "vkFlushMappedMemoryRanges");
    PFN_vkInvalidateMappedMemoryRanges invalidate =
        (PFN_vkInvalidateMappedMemoryRanges)get(device, "vkInvalidateMappedMemoryRanges");
    PFN_vkGetDeviceQueue getQueue = (PFN_vkGetDeviceQueue)get(device, "vkGetDeviceQueue");
    PFN_vkQueueWaitIdle queueWait = (PFN_vkQueueWaitIdle)get(device, "vkQueueWaitIdle");
    PFN_vkDeviceWaitIdle deviceWait = (PFN_vkDeviceWaitIdle)get(device, "vkDeviceWaitIdle");
    CHECK(allocate && freeMemory && bind && map && unmap && flush && invalidate && getQueue && queueWait && deviceWait);
    VkQueue queue = VK_NULL_HANDLE, again = VK_NULL_HANDLE;
    getQueue(device, family, 0, &queue);
    getQueue(device, family, 0, &again);
    CHECK(queue && queue == again && queueWait(queue) == VK_SUCCESS && deviceWait(device) == VK_SUCCESS);
    uint32_t type = UINT32_MAX;
    for (uint32_t i = 0; i < memory->memoryTypeCount; ++i) {
        const uint32_t flags = memory->memoryTypes[i].propertyFlags;
        if ((req.memoryTypeBits & (1u << i)) && (flags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) && !(flags & ~0xfu)) {
            type = i;
            if (flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)
                break;
        }
    }
    CHECK(type != UINT32_MAX);
    const VkDeviceSize atom = props->limits.nonCoherentAtomSize;
    const VkDeviceSize alignment = props->limits.minMemoryMapAlignment;
    CHECK(atom && alignment);
    VkMemoryAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                               .allocationSize = (req.size + atom - 1) & ~(atom - 1),
                               .memoryTypeIndex = type};
    VkDeviceMemory allocation = VK_NULL_HANDLE;
    ai.memoryTypeIndex = UINT32_MAX;
    CHECK(allocate(device, &ai, NULL, &allocation) != VK_SUCCESS && !allocation);
    ai.memoryTypeIndex = type;
    CHECK(allocate(device, &ai, NULL, &allocation) == VK_SUCCESS && allocation);
    CHECK(bind(device, buffer, allocation, ai.allocationSize) != VK_SUCCESS);
    CHECK(bind(device, buffer, allocation, 0) == VK_SUCCESS);
    CHECK(bind(device, buffer, allocation, 0) != VK_SUCCESS);

    void* pointer = NULL;
    CHECK(map(device, allocation, ai.allocationSize, 1, 0, &pointer) != VK_SUCCESS && !pointer);
    CHECK(map(device, allocation, 0, VK_WHOLE_SIZE, 0, &pointer) == VK_SUCCESS && pointer);
    CHECK(((uintptr_t)pointer & (alignment - 1)) == 0);
    void* other = NULL;
    CHECK(map(device, allocation, 0, 16, 0, &other) != VK_SUCCESS && !other);
    unsigned char* bytes = pointer;
    for (unsigned i = 0; i < 257; ++i)
        bytes[i] = (unsigned char)(i * 13 + 7);
    VkMappedMemoryRange range = {
        .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = allocation, .offset = 0, .size = VK_WHOLE_SIZE};
    CHECK(flush(device, 1, &range) == VK_SUCCESS);
    range.offset = ai.allocationSize;
    CHECK(flush(device, 1, &range) != VK_SUCCESS);
    range.offset = 0;
    unmap(device, allocation);
    pointer = NULL;
    CHECK(map(device, allocation, 0, VK_WHOLE_SIZE, 0, &pointer) == VK_SUCCESS && pointer);
    CHECK(invalidate(device, 1, &range) == VK_SUCCESS);
    bytes = pointer;
    for (unsigned i = 0; i < 257; ++i)
        CHECK(bytes[i] == (unsigned char)(i * 13 + 7));
    unmap(device, allocation);

    // Partial map honors pointer-offset alignment and rejects a flush that
    // extends outside the mapped interval. Coherent unmap must retain writes.
    const VkDeviceSize partialOffset = 3;
    CHECK(map(device, allocation, partialOffset, 128, 0, &pointer) == VK_SUCCESS);
    CHECK((((uintptr_t)pointer - partialOffset) & (alignment - 1)) == 0);
    CHECK(flush(device, 1, &range) != VK_SUCCESS);
    const int coherent = (memory->memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) != 0;
    if (coherent)
        ((unsigned char*)pointer)[0] = 0xb7;
    unmap(device, allocation);
    CHECK(map(device, allocation, 0, VK_WHOLE_SIZE, 0, &pointer) == VK_SUCCESS);
    if (coherent)
        CHECK(((unsigned char*)pointer)[3] == 0xb7);
    if (coherent) {
        ((unsigned char*)pointer)[0] = 0x4c;
        CHECK(invalidate(device, 1, &range) == VK_SUCCESS);
        CHECK(((unsigned char*)pointer)[0] == 0x4c);
    }
    unmap(device, allocation);
    // Caller owns buffer; explicit free while still bound is not supported.
    PFN_vkDestroyBuffer destroyBuffer = (PFN_vkDestroyBuffer)get(device, "vkDestroyBuffer");
    CHECK(destroyBuffer);
    destroyBuffer(device, buffer, NULL);
    freeMemory(device, allocation, NULL);
    freeMemory(device, allocation, NULL); // stale token cannot double-free native memory
    message(coherent ? "PASS: coherent buffer memory map/flush/invalidate/unmap, queue retrieval"
                     : "PASS: noncoherent buffer memory map/flush/invalidate/unmap, queue retrieval");
    return 0;
}

int main(void) {
#ifdef PODISH_VK_HAL_WRAPPERS
    void* lib = dlopen("/run/podish-vulkan-direct/vulkan.podish-direct.so", 2);
#else
    void* lib = dlopen("/run/podish-vulkan-direct/libvulkan-podish.so", 2);
#endif
    if (!lib) {
        message(dlerror());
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
    CHECK(!get(NULL, "vkCreateDevice"));
    CHECK(!get(NULL, "vkEnumeratePhysicalDevices"));
    CHECK(!get(NULL, "vkNonexistentPodish"));
    LOAD(vkEnumerateInstanceVersion, version, NULL);
    uint32_t api = 0;
    CHECK(version(&api) == VK_SUCCESS && api == VK_API_VERSION_1_0);
    LOAD(vkEnumerateInstanceExtensionProperties, extensions, NULL);
    uint32_t count = 100;
    CHECK(extensions(NULL, &count, NULL) == VK_SUCCESS && count == 5);
    VkExtensionProperties ep[5] = {0};
    CHECK(extensions(NULL, &count, ep) == VK_SUCCESS && count == 5);
    unsigned version2 = 0;
    for (unsigned i = 0; i < count; i++) {
        CHECK(ep[i].specVersion == 1 || ep[i].specVersion == 2);
        version2 += ep[i].specVersion == 2;
    }
    CHECK(version2 == 1);
    count = 0;
    CHECK(extensions(NULL, &count, ep) == VK_INCOMPLETE && count == 0);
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
    CHECK(!get(instance, "vkEnumeratePhysicalDeviceGroupsKHR"));
    CHECK(!get(instance, "vkGetPhysicalDeviceExternalBufferPropertiesKHR"));
    CHECK(!get(instance, "vkGetPhysicalDeviceExternalFencePropertiesKHR"));
    CHECK(!get(instance, "vkGetPhysicalDeviceExternalSemaphorePropertiesKHR"));
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(HAL_WRAPPER_WORDS(instance)[0] == PODISH_HAL_MAGIC);
    // Emulate the loader's writable dispatch word and deliberately change
    // the diagnostic token; neither is authorization for native dispatch.
    HAL_WRAPPER_WORDS(instance)[0] = (uintptr_t)get;
    HAL_WRAPPER_WORDS(instance)[1] = 0;
#endif
    LOAD(vkEnumeratePhysicalDevices, enumerate, instance);
    LOAD(vkDestroyInstance, destroy, instance);
    LOAD(vkGetPhysicalDeviceProperties, properties, instance);
    LOAD(vkGetPhysicalDeviceFeatures, features, instance);
    LOAD(vkGetPhysicalDeviceMemoryProperties, memory, instance);
    LOAD(vkGetPhysicalDeviceQueueFamilyProperties, queues, instance);
    LOAD(vkCreateDevice, createDevice, instance);
    LOAD(vkGetDeviceProcAddr, getDevice, instance);
    LOAD(vkGetPhysicalDeviceSparseImageFormatProperties, sparseFormat, instance);
    LOAD(vkEnumerateDeviceLayerProperties, deviceLayers, instance);
    count = 0;
    CHECK(enumerate(instance, &count, NULL) == VK_SUCCESS && count > 0 && count <= 64);
    VkPhysicalDevice physical[64] = {0};
    uint32_t capacity = 0;
    CHECK(enumerate(instance, &capacity, physical) == VK_INCOMPLETE && capacity == 0);
    capacity = count;
    CHECK(enumerate(instance, &capacity, physical) == VK_SUCCESS && capacity == count);
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(HAL_WRAPPER_WORDS(physical[0])[0] == PODISH_HAL_MAGIC);
    VkPhysicalDevice again[64] = {0};
    capacity = count;
    CHECK(enumerate(instance, &capacity, again) == VK_SUCCESS && again[0] == physical[0]);
    HAL_WRAPPER_WORDS(physical[0])[0] = (uintptr_t)get;
    HAL_WRAPPER_WORDS(physical[0])[1] = 0;
    VkInstance foreign = NULL;
    CHECK(create(&info, NULL, &foreign) == VK_SUCCESS && foreign != instance);
    int fd = HAL_WRAPPER_FD(instance);
    HAL_WRAPPER_FD(instance) = HAL_WRAPPER_FD(foreign);
    capacity = 0;
    CHECK(enumerate(instance, &capacity, NULL) != VK_SUCCESS);
    HAL_WRAPPER_FD(instance) = fd;
    CHECK(enumerate(foreign, &capacity, NULL) == VK_SUCCESS && capacity > 0);
    destroy(foreign, NULL);
    message("PASS: guest dispatch/token words ignored; exact wrapper/session identity and stable physical wrappers");
#endif
    VkPhysicalDeviceProperties p = {0};
    VkPhysicalDeviceFeatures f = {0};
    VkPhysicalDeviceMemoryProperties m = {0};
    properties(physical[0], &p);
    features(physical[0], &f);
    memory(physical[0], &m);
    uint32_t sparseCount = 99, layerCount = 99;
    sparseFormat(physical[0], VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D, VK_SAMPLE_COUNT_1_BIT,
                 VK_IMAGE_USAGE_TRANSFER_SRC_BIT, VK_IMAGE_TILING_OPTIMAL, &sparseCount, NULL);
    CHECK(sparseCount == 0 && deviceLayers(physical[0], &layerCount, NULL) == VK_SUCCESS && layerCount == 0);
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
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(HAL_WRAPPER_WORDS(device)[0] == PODISH_HAL_MAGIC);
    HAL_WRAPPER_WORDS(device)[0] = (uintptr_t)get;
    HAL_WRAPPER_WORDS(device)[1] = 0;
#endif
    PFN_vkCreateBuffer createBuffer = (PFN_vkCreateBuffer)getDevice(device, "vkCreateBuffer");
    PFN_vkDestroyBuffer destroyBuffer = (PFN_vkDestroyBuffer)getDevice(device, "vkDestroyBuffer");
    PFN_vkGetBufferMemoryRequirements requirements =
        (PFN_vkGetBufferMemoryRequirements)getDevice(device, "vkGetBufferMemoryRequirements");
    PFN_vkDestroyDevice destroyDevice = (PFN_vkDestroyDevice)getDevice(device, "vkDestroyDevice");
    CHECK(createBuffer && destroyBuffer && requirements && destroyDevice);
    CHECK(!getDevice(device, "vkCreateInstance") && getDevice(device, "vkQueueSubmit"));
    CHECK(!get(instance, "vkGetPhysicalDeviceFeatures2KHR") && !getDevice(device, "vkMapMemory2KHR"));
    CHECK(!get(instance, "vkCmdCopyImage2KHR") && !get(instance, "vkGetDescriptorSetLayoutSupportKHR"));
    CHECK(!get(instance, "vkQueueSubmit2KHR") && !getDevice(device, "vkQueueSubmit2KHR"));
    CHECK(!get(instance, "vkWaitSemaphoresKHR") && !getDevice(device, "vkWaitSemaphoresKHR"));
    CHECK(!getDevice(device, "vkCmdCopyBuffer2KHR") && !getDevice(device, "vkGetDescriptorSetLayoutSupportKHR"));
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
    VkBuffer memoryBuffer = VK_NULL_HANDLE;
    CHECK(createBuffer(device, &bci, NULL, &memoryBuffer) == VK_SUCCESS && memoryBuffer);
    requirements(device, memoryBuffer, &req);
    CHECK(memory_probe(getDevice, device, memoryBuffer, req, &m, &p, 0) == 0);
#ifdef PODISH_VK_SMP
    struct worker_context context = {create, get, createBuffer, requirements, destroyBuffer, device, 0};
    guest_pthread_t threads[4];
    for (int i = 0; i < 4; ++i)
        CHECK(pthread_create(&threads[i], NULL, worker, &context) == 0);
    for (int i = 0; i < 4; ++i) {
        void* result = (void*)1;
        CHECK(pthread_join(threads[i], &result) == 0 && !result);
    }
    message("PASS: 4 concurrent Vulkan threads, 32 instance and buffer lifetimes");
    // File-description teardown is intentionally exercised independently of
    // vkDestroy*. The guest process is allowed to close its own descriptor.
    VkInstance abandoned = NULL;
    CHECK(create(&info, NULL, &abandoned) == VK_SUCCESS && abandoned);
    VkPhysicalDevice abandonedPhysical = NULL;
    uint32_t abandonedCount = 1;
    CHECK(enumerate(abandoned, &abandonedCount, &abandonedPhysical) >= VK_SUCCESS && abandonedPhysical);
    VkDevice abandonedDevice = NULL;
    CHECK(createDevice(abandonedPhysical, &dci, NULL, &abandonedDevice) == VK_SUCCESS && abandonedDevice);
    VkBuffer abandonedBuffer = VK_NULL_HANDLE;
    CHECK(createBuffer(abandonedDevice, &bci, NULL, &abandonedBuffer) == VK_SUCCESS && abandonedBuffer);
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(close(HAL_WRAPPER_FD(abandoned)) == 0);
#else
    CHECK(close((int)(uintptr_t)abandoned) == 0);
#endif
    abandonedCount = 0;
    CHECK(enumerate(abandoned, &abandonedCount, NULL) != VK_SUCCESS);
    VkInstance replacement = NULL;
    CHECK(create(&info, NULL, &replacement) == VK_SUCCESS && replacement != abandoned);
    destroy(replacement, NULL);
    message("PASS: descriptor release with live descendants and stale token rejection");

#endif
    destroyDevice(device, NULL);
    destroy(instance, NULL);
    count = 0;
    CHECK(enumerate(instance, &count, NULL) != VK_SUCCESS);
#ifdef PODISH_VK_HAL_WRAPPERS
    // Deliberate guest VMA flag change must invalidate the original arena
    // identity (no guest writable fd/header can reauthorize it).
    VkInstance detached = NULL;
    CHECK(create(&info, NULL, &detached) == VK_SUCCESS && detached != instance);
    int detachedFd = HAL_WRAPPER_FD(detached), controlFd = HAL_DEVICE_FD(hal);
    CHECK(madvise((void*)((uintptr_t)detached & ~(uintptr_t)4095), 4096, 11) == 0); // MADV_DOFORK
    count = 0;
    CHECK(enumerate(detached, &count, NULL) != VK_SUCCESS);
    CHECK(close(detachedFd) == 0 && close(controlFd) == 0);
    VkInstance denied = NULL;
    CHECK(create(&info, NULL, &denied) != VK_SUCCESS && !denied);
    message("PASS: modified guest arena rejected; no replacement wrappers at stale addresses");
#endif
    dlclose(lib);
    message("PASS: generated Vulkan instance/device/buffer bridge");
    return 0;
}
