// Actual Bionic + generated private Android HAL entry points. The gralloc
// fixture creates real PGR1/PRIME backing independently.
// Producer uses native GPU copy only; mmap is a test-only final observation.
#include "direct-hal-abi.h"
#include <stddef.h>
#include <stdint.h>
#include <vulkan/vulkan.h>
#ifdef PODISH_VK_NATIVE_BUFFER_PRESENT
#include "wayland.h"
#endif

extern void* dlopen(const char*, int);
extern void* dlsym(void*, const char*);
extern int dlclose(void*);
extern int open(const char*, int, ...);
extern int ioctl(int, unsigned long, ...);
extern int fcntl(int, int, ...);
extern int dup(int);
extern int close(int);
extern long write(int, const void*, unsigned long);
extern void* mmap(void*, size_t, int, int, int, long);
extern int munmap(void*, size_t);
struct pollfd {
    int fd;
    short events, revents;
};
extern int poll(struct pollfd*, unsigned long, int);

#define NB_TYPE ((VkStructureType)1000010000)
#define PRESENT_LAYOUT VK_IMAGE_LAYOUT_PRESENT_SRC_KHR
#define NATIVE_EXT "VK_ANDROID_native_buffer"
typedef struct {
    VkStructureType sType;
    const void* pNext;
    const void* handle;
    int stride, format, usage;
    struct {
        uint64_t consumer, producer;
    } usage2;
} NativeBuffer;
typedef VkResult (*PFN_vkGetSwapchainGrallocUsageANDROID)(VkDevice, VkFormat, VkImageUsageFlags, int*);
typedef VkResult (*PFN_vkGetSwapchainGrallocUsage2ANDROID)(VkDevice, VkFormat, VkImageUsageFlags, uint32_t, uint64_t*,
                                                           uint64_t*);
typedef VkResult (*PFN_vkAcquireImageANDROID)(VkDevice, VkImage, int, VkSemaphore, VkFence);
typedef VkResult (*PFN_vkQueueSignalReleaseImageANDROID)(VkQueue, uint32_t, const VkSemaphore*, VkImage, int*);
typedef long guest_pthread_t;
extern int pthread_create(guest_pthread_t*, const void*, void* (*)(void*), void*);
extern int pthread_join(guest_pthread_t, void**);
extern int pthread_kill(guest_pthread_t, int);
extern void (*signal(int, void (*)(int)))(int);
static void cancel_signal(int sig) {
    (void)sig;
}
extern int sched_yield(void);
extern int usleep(unsigned);
struct pending_acquire {
    PFN_vkAcquireImageANDROID acquire;
    VkDevice device;
    VkImage image;
    int fd;
    VkFence fence;
    VkResult result;
    int done;
};
static void* acquire_worker(void* opaque) {
    struct pending_acquire* p = opaque;
    p->result = p->acquire(p->device, p->image, p->fd, 0, p->fence);
    __atomic_store_n(&p->done, 1, __ATOMIC_RELEASE);
    return NULL;
}
struct signal_fence {
    int render, fd, result;
};
static void* signal_worker(void* opaque) {
    struct signal_fence* p = opaque;
    usleep(25000);
    p->result = ioctl(p->render, 0x4004b702UL, &p->fd);
    close(p->fd);
    return NULL;
}
struct pgr1 {
    int version, numFds, numInts, data[9];
};
_Static_assert(offsetof(NativeBuffer, handle) == 16 && offsetof(NativeBuffer, stride) == 24,
               "Android LP64 NativeBuffer");
_Static_assert(sizeof(struct pgr1) == 48, "PGR1 wire layout");
struct shared_allocation {
    uint64_t size;
    uint32_t flags;
    int fd;
};
#define FENCE_CREATE 0x8004b701UL
#define FENCE_SIGNAL 0x4004b702UL
enum { Width = 37, Height = 29 };
static void line(const char* s) {
    size_t n = 0;
    while (s[n])
        ++n;
    write(1, s, n);
    write(1, "\n", 1);
}
#define CHECK(c)                                                                                                       \
    do {                                                                                                               \
        if (!(c)) {                                                                                                    \
            line("FAIL: " #c);                                                                                         \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
static int check_shared_lifetime(int render, uint32_t alignment) {
    struct shared_allocation a = {0, 0, -1};
    CHECK(ioctl(render, 0xc010b801UL, &a) < 0);
    a.size = alignment + 1;
    CHECK(ioctl(render, 0xc010b801UL, &a) < 0);
    a.size = 64UL << 20;
    CHECK(ioctl(render, 0xc010b801UL, &a) < 0);
    a.size = alignment;
    a.fd = 0;
    CHECK(ioctl(render, 0xc010b801UL, &a) < 0);
    int fds[128];
    for (int i = 0; i < 128; ++i) {
        a.fd = -1;
        CHECK(!ioctl(render, 0xc010b801UL, &a) && a.fd >= 0);
        fds[i] = a.fd;
    }
    a.fd = -1;
    CHECK(ioctl(render, 0xc010b801UL, &a) < 0);
    volatile unsigned char* map = mmap(NULL, alignment, 3, 1, fds[0], 0);
    CHECK(map != (void*)-1 && map[0] == 0);
    map[0] = 42;
    close(fds[0]);
    CHECK(map[0] == 42 && ioctl(render, 0xc010b801UL, &a) < 0);
    CHECK(!munmap((void*)map, alignment));
    CHECK(!ioctl(render, 0xc010b801UL, &a) && a.fd >= 0);
    fds[0] = a.fd;
    a.fd = -1;
    CHECK(ioctl(render, 0xc010b801UL, &a) < 0);
    for (int i = 0; i < 128; ++i)
        close(fds[i]);
    line("PASS: independent allocation validation, quota, mapping survives fd close and releases budget at unmap");
    return 0;
}
static int check_shared_fences(int render, int prime) {
    int a = -1, b = -1;
    CHECK(!ioctl(render, FENCE_CREATE, &a) && !ioctl(render, FENCE_CREATE, &b));
    struct {
        char name[32];
        int input, output;
        uint32_t flags, padding;
    } merge = {.name = "two-completions", .input = b, .output = -1};
    CHECK(!ioctl(a, 0xc0303e03UL, &merge) && merge.output >= 0);
    CHECK(ioctl(render, FENCE_SIGNAL, &merge.output) < 0);
    struct {
        uint32_t flags;
        int fd;
    } sync = {3, merge.output};
    CHECK(!ioctl(prime, 0x40086203UL, &sync));
    sync.fd = -1;
    CHECK(!ioctl(prime, 0xc0086202UL, &sync) && sync.fd >= 0);
    CHECK(ioctl(render, FENCE_SIGNAL, &sync.fd) < 0);
    uint64_t flags = 1;
    CHECK(ioctl(prime, 0x40086200UL, &flags) < 0);
    struct pollfd pending = {sync.fd, 1, 0};
    CHECK(!poll(&pending, 1, 0));
    CHECK(!ioctl(render, FENCE_SIGNAL, &a) && !poll(&pending, 1, 0));
    CHECK(!ioctl(render, FENCE_SIGNAL, &b) && poll(&pending, 1, 1000) == 1 && (pending.revents & 1));
    CHECK(!ioctl(prime, 0x40086200UL, &flags));
    close(a);
    close(b);
    close(merge.output);
    close(sync.fd);
    line("PASS: neutral sync-file merge, PRIME import/export, wait and distinct signal authority");
    return 0;
}
#define INSTANCE(n)                                                                                                    \
    PFN_##n n = (PFN_##n)get(instance, #n);                                                                            \
    CHECK(n)
#define LOAD(n)                                                                                                        \
    PFN_##n n = (PFN_##n)vkGetDeviceProcAddr(device, #n);                                                              \
    CHECK(n)

static void transition(PFN_vkCmdPipelineBarrier barrier, VkCommandBuffer cmd, VkImage image, VkImageLayout old,
                       VkImageLayout next) {
    VkPipelineStageFlags src = old == VK_IMAGE_LAYOUT_UNDEFINED || old == PRESENT_LAYOUT
                                   ? VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT
                                   : VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkPipelineStageFlags dst =
        next == PRESENT_LAYOUT ? VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT : VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkImageMemoryBarrier b = {
        .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
        .srcAccessMask = old == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL   ? VK_ACCESS_TRANSFER_WRITE_BIT
                         : old == VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL ? VK_ACCESS_TRANSFER_READ_BIT
                                                                       : 0,
        .dstAccessMask = next == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL   ? VK_ACCESS_TRANSFER_WRITE_BIT
                         : next == VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL ? VK_ACCESS_TRANSFER_READ_BIT
                                                                        : 0,
        .oldLayout = old,
        .newLayout = next,
        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .image = image,
        .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    barrier(cmd, src, dst, 0, 0, NULL, 0, NULL, 1, &b);
}

static int run_native_buffer(unsigned seed) {
    void* lib = dlopen("/run/podish-vulkan-direct/vulkan.podish-direct.so", 2);
    CHECK(lib);
    struct hal_module* module = dlsym(lib, "HMI");
    struct hal_device* hal = NULL;
    CHECK(module && !module->methods->open(module, "vk0", (struct hal_device_common**)&hal));
    PFN_vkGetInstanceProcAddr get = hal->get;
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)get(NULL, "vkCreateInstance");
    VkInstanceCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
    VkInstance instance = NULL;
    CHECK(create(&ci, NULL, &instance) == VK_SUCCESS);
    INSTANCE(vkDestroyInstance);
    INSTANCE(vkEnumeratePhysicalDevices);
    INSTANCE(vkEnumerateDeviceExtensionProperties);
    INSTANCE(vkGetPhysicalDeviceQueueFamilyProperties);
    INSTANCE(vkGetPhysicalDeviceMemoryProperties);
    INSTANCE(vkCreateDevice);
    INSTANCE(vkGetDeviceProcAddr);
    uint32_t n = 1;
    VkPhysicalDevice physical = NULL;
    CHECK(vkEnumeratePhysicalDevices(instance, &n, &physical) >= VK_SUCCESS && physical);
    n = 16;
    VkExtensionProperties extensions[16] = {0};
    CHECK(vkEnumerateDeviceExtensionProperties(physical, NULL, &n, extensions) == VK_SUCCESS && n <= 16);
    int hasNative = 0;
    for (uint32_t i = 0; i < n; ++i) {
        size_t j = 0;
        while (j < sizeof(NATIVE_EXT) && extensions[i].extensionName[j] == NATIVE_EXT[j])
            ++j;
        if (j == sizeof(NATIVE_EXT) && extensions[i].specVersion == 7)
            hasNative = 1;
    }
    CHECK(hasNative);
    line("PASS: capability-gated Android native buffer extension");
    VkQueueFamilyProperties families[256];
    n = 256;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &n, families);
    uint32_t family = 0;
    while (family < n && !(families[family].queueFlags & VK_QUEUE_GRAPHICS_BIT))
        ++family;
    CHECK(family < n);
    float priority = 1;
    VkDeviceQueueCreateInfo qci = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                   .queueFamilyIndex = family,
                                   .queueCount = 1,
                                   .pQueuePriorities = &priority};
    const char* name = NATIVE_EXT;
    VkDeviceCreateInfo dci = {.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                              .queueCreateInfoCount = 1,
                              .pQueueCreateInfos = &qci,
                              .enabledExtensionCount = 1,
                              .ppEnabledExtensionNames = &name};
    VkDevice device = NULL;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_SUCCESS);
    LOAD(vkDestroyDevice);
    LOAD(vkGetDeviceQueue);
    LOAD(vkGetSwapchainGrallocUsageANDROID);
    LOAD(vkGetSwapchainGrallocUsage2ANDROID);
    LOAD(vkAcquireImageANDROID);
    LOAD(vkQueueSignalReleaseImageANDROID);
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkBindImageMemory);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    LOAD(vkCreateFence);
    LOAD(vkDestroyFence);
    LOAD(vkGetFenceStatus);
    LOAD(vkResetFences);
    LOAD(vkCreateCommandPool);
    LOAD(vkDestroyCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdClearColorImage);
    LOAD(vkCmdCopyImage);
    LOAD(vkQueueSubmit);
    VkQueue queue = NULL;
    vkGetDeviceQueue(device, family, 0, &queue);
    const VkImageUsageFlags usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    int gu = 0;
    uint64_t consumer = 0, producer = 0;
    CHECK(vkGetSwapchainGrallocUsageANDROID(device, VK_FORMAT_R8G8B8A8_UNORM, usage, &gu) == VK_SUCCESS && gu == 0x300);
    CHECK(vkGetSwapchainGrallocUsage2ANDROID(device, VK_FORMAT_R8G8B8A8_UNORM, usage, 0, &consumer, &producer) ==
              VK_SUCCESS &&
          consumer == 0x100 && producer == 0x200);
    CHECK(vkGetSwapchainGrallocUsageANDROID(device, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT,
                                            &gu) == VK_SUCCESS &&
          gu == 0x200);
    CHECK(vkGetSwapchainGrallocUsage2ANDROID(device, VK_FORMAT_R8G8B8A8_UNORM, usage, 1, &consumer, &producer) ==
          VK_ERROR_FORMAT_NOT_SUPPORTED);
    VkImageCreateInfo imageInfo = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                                   .imageType = VK_IMAGE_TYPE_2D,
                                   .format = VK_FORMAT_R8G8B8A8_UNORM,
                                   .extent = {Width, Height, 1},
                                   .mipLevels = 1,
                                   .arrayLayers = 1,
                                   .samples = VK_SAMPLE_COUNT_1_BIT,
                                   .tiling = VK_IMAGE_TILING_LINEAR,
                                   .usage = usage};
    VkSubresourceLayout layout = {.rowPitch = (Width * 4 + 255) & ~255u};
    VkMemoryRequirements req = {0};
    CHECK(open("/dev/podish-vulkan", 0x80002) < 0 && open("/dev/dri/renderD129", 0x80002) < 0);
    int render = open("/dev/podish-gpu", 0x80002);
    CHECK(render >= 0);
    uint32_t version = 0, alignment = 0;
    CHECK(!ioctl(render, 0x8004b800UL, &version) && version == 1);
    CHECK(!ioctl(render, 0x8004b802UL, &alignment) && alignment && !(alignment & (alignment - 1)));
    if (seed == 0)
        CHECK(check_shared_lifetime(render, alignment) == 0);
    uint64_t allocationSize = (layout.rowPitch * Height + alignment - 1) & ~((uint64_t)alignment - 1);
    struct shared_allocation allocation = {allocationSize, 1, -1};
    CHECK(ioctl(render, 0xc010b801UL, &allocation) < 0);
    allocation.flags = 0;
    CHECK(!ioctl(render, 0xc010b801UL, &allocation) && allocation.fd >= 0);
    int primeFd = allocation.fd;
    CHECK(check_shared_fences(render, primeFd) == 0);
    line("PASS: independent shared GPU allocator, no retired virtual GPU devices");
    struct pgr1 handle = {12,
                          1,
                          8,
                          {primeFd, 0x50475231, Width, Height, 1, (int)(layout.rowPitch / 4), (int)layout.rowPitch, 0,
                           (int)allocationSize}};
    struct {
        VkStructureType sType;
        const void* pNext;
        uint32_t usage;
    } swap = {.sType = (VkStructureType)(1000010001)};
    NativeBuffer anb = {
        .sType = NB_TYPE, .pNext = &swap, .handle = &handle, .stride = handle.data[5], .format = 1, .usage = gu};
    imageInfo.pNext = &anb;
    imageInfo.tiling = VK_IMAGE_TILING_OPTIMAL;
    VkImage image = 0, invalid = 0;
    ++handle.data[6];
    CHECK(vkCreateImage(device, &imageInfo, NULL, &invalid) != VK_SUCCESS);
    --handle.data[6];
    int realFd = handle.data[0];
    handle.data[0] = render;
    CHECK(vkCreateImage(device, &imageInfo, NULL, &invalid) != VK_SUCCESS);
    handle.data[0] = realFd;
    CHECK(vkCreateImage(device, &imageInfo, NULL, &image) == VK_SUCCESS && image);
    CHECK(vkCreateImage(device, &imageInfo, NULL, &invalid) != VK_SUCCESS); // exclusive direct producer lease
    line("PASS: actual PGR1 host-mapped buffer import with private optimal image; invalid layout/fd and duplicate "
         "producer rejected");
    VkImage images[2] = {image, 0};
    int primeFds[2] = {primeFd, -1};
#ifdef PODISH_VK_NATIVE_BUFFER_PRESENT
    allocation.fd = -1;
    CHECK(!ioctl(render, 0xc010b801UL, &allocation) && allocation.fd >= 0);
    int secondPrimeFd = allocation.fd;
    handle.data[0] = secondPrimeFd;
    CHECK(vkCreateImage(device, &imageInfo, NULL, &images[1]) == VK_SUCCESS);
    primeFds[1] = secondPrimeFd;
    CHECK(podish_wayland_ready() && podish_wayland_has_dmabuf());
#endif
    imageInfo.pNext = NULL;
    VkImage source = 0;
    CHECK(vkCreateImage(device, &imageInfo, NULL, &source) == VK_SUCCESS);
    vkGetImageMemoryRequirements(device, source, &req);
    VkPhysicalDeviceMemoryProperties mp = {0};
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    uint32_t type = 0;
    while (type < mp.memoryTypeCount &&
           (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
        ++type;
    CHECK(type < mp.memoryTypeCount);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    VkDeviceMemory memory = 0;
    CHECK(vkAllocateMemory(device, &ai, NULL, &memory) == VK_SUCCESS &&
          vkBindImageMemory(device, source, memory, 0) == VK_SUCCESS);
    CHECK(vkBindImageMemory(device, image, memory, 0) != VK_SUCCESS);
    VkSemaphoreCreateInfo sci = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO};
    VkSemaphore available = 0, complete = 0;
    CHECK(vkCreateSemaphore(device, &sci, NULL, &available) == VK_SUCCESS &&
          vkCreateSemaphore(device, &sci, NULL, &complete) == VK_SUCCESS);
    VkFenceCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fence = 0;
    CHECK(vkCreateFence(device, &fci, NULL, &fence) == VK_SUCCESS);
    VkCommandPoolCreateInfo pci = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                                   .flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                                   .queueFamilyIndex = family};
    VkCommandPool pool = 0;
    CHECK(vkCreateCommandPool(device, &pci, NULL, &pool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo cai = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBuffer cmd = NULL;
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    // Reject use before acquire.
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    transition(vkCmdPipelineBarrier, cmd, image, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
    CHECK(vkEndCommandBuffer(cmd) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(cmd, 0) == VK_SUCCESS);
    if (seed == 0) {
        // No renderer/native CPU wait: the ioctl must suspend this worker
        // while another guest thread signals or destroys the reservation.
        CHECK(signal(10, cancel_signal) != (void (*)(int))-1); // SIGUSR1
        for (unsigned cancel = 0; cancel < 4; ++cancel) {
            int pending = -1;
            CHECK(!ioctl(render, FENCE_CREATE, &pending));
            int signal = dup(pending);
            CHECK(signal >= 0);
            struct pending_acquire request = {vkAcquireImageANDROID, device, image, pending, fence, VK_NOT_READY, 0};
            guest_pthread_t waiter;
            CHECK(!pthread_create(&waiter, NULL, acquire_worker, &request));
            while (fcntl(pending, 1) >= 0 && !__atomic_load_n(&request.done, __ATOMIC_ACQUIRE))
                sched_yield();
            CHECK(!__atomic_load_n(&request.done, __ATOMIC_ACQUIRE));
            CHECK(vkGetFenceStatus(device, fence) == VK_NOT_READY);
            CHECK(vkAcquireImageANDROID(device, image, -1, 0, 0) != VK_SUCCESS);
            if (cancel == 1)
                vkDestroyImage(device, image, NULL);
            else if (cancel == 2)
                vkDestroyFence(device, fence, NULL);
            else if (cancel == 3)
                CHECK(!pthread_kill(waiter, 10));
            else
                CHECK(!ioctl(render, FENCE_SIGNAL, &signal));
            CHECK(!pthread_join(waiter, NULL));
            if (cancel) {
                CHECK(request.result != VK_SUCCESS);
                if (cancel == 2)
                    CHECK(vkCreateFence(device, &fci, NULL, &fence) == VK_SUCCESS);
                if (cancel != 1)
                    vkDestroyImage(device, image, NULL);
                CHECK(vkGetFenceStatus(device, fence) == VK_NOT_READY);
                CHECK(!ioctl(render, FENCE_SIGNAL, &signal)); // late completion cannot resurrect image
            } else {
                CHECK(request.result == VK_SUCCESS && vkGetFenceStatus(device, fence) == VK_SUCCESS);
                CHECK(vkResetFences(device, 1, &fence) == VK_SUCCESS);
                vkDestroyImage(device, image, NULL);
            }
            close(signal);
            handle.data[0] = primeFd;
            imageInfo.pNext = &anb;
            CHECK(vkCreateImage(device, &imageInfo, NULL, &image) == VK_SUCCESS);
            imageInfo.pNext = NULL;
            images[0] = image;
        }
        line("PASS: pending acquire suspends guest worker, signals actual native fence, rejects duplicate and cancels "
             "on signal/image/fence destruction");
    }
    int invalidFence = -1;
    CHECK(!ioctl(render, FENCE_CREATE, &invalidFence) && !ioctl(render, FENCE_SIGNAL, &invalidFence));
    CHECK(vkAcquireImageANDROID(device, source, invalidFence, available, fence) != VK_SUCCESS);
    if (seed == 0)
        CHECK(fcntl(invalidFence, 1) < 0); // even failed image validation consumes the input
    int nonFence = dup(primeFd);
    CHECK(nonFence >= 0 && vkAcquireImageANDROID(device, image, nonFence, available, fence) != VK_SUCCESS);
    if (seed == 0)
        CHECK(fcntl(nonFence, 1) < 0);
    CHECK(fcntl(primeFd, 1) >= 0);
    int release = -1;
#ifdef PODISH_VK_NATIVE_BUFFER_PRESENT
    int retire[2] = {-1, -1};
    const unsigned frames = 3;
#else
    const unsigned frames = 2;
#endif
    for (unsigned frame = 0; frame < frames; ++frame) {
        unsigned buffer = 0, reused = frame != 0;
        int ready = -1;
#ifdef PODISH_VK_NATIVE_BUFFER_PRESENT
        buffer = frame % 2;
        reused = frame >= 2;
        if (reused) {
            ready = retire[buffer];
            struct pollfd p = {ready, 1, 0};
            CHECK(poll(&p, 1, 5000) == 1 && (p.revents & 1));
        }
#endif
        image = images[buffer];
        struct signal_fence delayed = {render, -1, -1};
        guest_pthread_t signaller;
        if (ready < 0) {
            CHECK(!ioctl(render, FENCE_CREATE, &ready));
            if (frame == 0) {
                delayed.fd = dup(ready);
                CHECK(delayed.fd >= 0 && !pthread_create(&signaller, NULL, signal_worker, &delayed));
            } else
                CHECK(!ioctl(render, FENCE_SIGNAL, &ready));
        }

        CHECK(vkAcquireImageANDROID(device, image, ready, available, fence) == VK_SUCCESS);
        if (delayed.fd >= 0)
            CHECK(!pthread_join(signaller, NULL) && delayed.result == 0);
        if (seed == 0)
            CHECK(fcntl(ready, 1) < 0);
        CHECK(vkGetFenceStatus(device, fence) == VK_SUCCESS);
        CHECK(vkAcquireImageANDROID(device, image, -1, 0, 0) != VK_SUCCESS);
        CHECK(vkResetFences(device, 1, &fence) == VK_SUCCESS);
        if (frame != 0) {
            VkSubmitInfo stale = {
                .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
            CHECK(vkQueueSubmit(queue, 1, &stale, 0) != VK_SUCCESS); // previous acquisition epoch/ownership
            CHECK(vkResetCommandBuffer(cmd, 0) == VK_SUCCESS);
        }
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        transition(vkCmdPipelineBarrier, cmd, source,
                   frame ? VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL : VK_IMAGE_LAYOUT_UNDEFINED,
                   VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
        VkClearColorValue color = {.float32 = {frame == 0 ? 1 : 0, frame == 1 ? 1 : 0, frame == 2 ? 1 : 0, 1}};
        VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdClearColorImage(cmd, source, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &color, 1, &range);
        transition(vkCmdPipelineBarrier, cmd, source, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                   VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
        transition(vkCmdPipelineBarrier, cmd, image, reused ? PRESENT_LAYOUT : VK_IMAGE_LAYOUT_UNDEFINED,
                   VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
        VkImageCopy copy = {.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                            .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                            .extent = {Width, Height, 1}};
        vkCmdCopyImage(cmd, source, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                       1, &copy);
        transition(vkCmdPipelineBarrier, cmd, image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, PRESENT_LAYOUT);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkPipelineStageFlags stage = VK_PIPELINE_STAGE_TRANSFER_BIT;
        VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                               .waitSemaphoreCount = 1,
                               .pWaitSemaphores = &available,
                               .pWaitDstStageMask = &stage,
                               .commandBufferCount = 1,
                               .pCommandBuffers = &cmd,
                               .signalSemaphoreCount = 1,
                               .pSignalSemaphores = &complete};
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        CHECK(vkQueueSignalReleaseImageANDROID(queue, 1, &complete, image, &release) == VK_SUCCESS && release >= 0);
        struct pollfd p = {release, 1, 0};
        CHECK(poll(&p, 1, 0) == 1 && (p.revents & 1));
        int badRelease = -1;
        CHECK(vkQueueSignalReleaseImageANDROID(queue, 1, &complete, image, &badRelease) != VK_SUCCESS);
#ifndef PODISH_VK_NATIVE_BUFFER_PRESENT
        // Final test-only observation of shared backing. A renderer never reads
        // these bytes via CPU; HWC forwards fd/fence to the GPU compositor.
        void* map = mmap(NULL, allocationSize, 1, 1, primeFds[buffer], 0);
        CHECK(map != (void*)-1);
        for (unsigned y = 0; y < Height; ++y)
            for (unsigned x = 0; x < Width; ++x)
                CHECK(*(const uint32_t*)((const unsigned char*)map + y * layout.rowPitch + x * 4) ==
                      (frame == 0   ? 0xff0000ffu
                       : frame == 1 ? 0xff00ff00u
                                    : 0xffff0000u));
        CHECK(!munmap(map, allocationSize));
#endif
#ifdef PODISH_VK_NATIVE_BUFFER_PRESENT
        // The first frame's GPU completion is merged with an independent
        // pending gate. Wayland must defer presentation until the gate signals.
        int gate = -1;
        int acquire = release;
        if (frame == 0) {
            CHECK(!ioctl(render, FENCE_CREATE, &gate));
            struct {
                char name[32];
                int input, output;
                uint32_t flags, padding;
            } merge = {.name = "GPU-and-gate", .input = gate, .output = -1};
            CHECK(!ioctl(release, 0xc0303e03UL, &merge) && merge.output >= 0);
            acquire = merge.output;
        }
        retire[buffer] = podish_wayland_present_dmabuf(primeFds[buffer], Width, Height, (uint32_t)layout.rowPitch, 0,
                                                       0x34324241, acquire);
        CHECK(retire[buffer] >= 0);
        if (gate >= 0) {
            struct pollfd waiting = {acquire, 1, 0};
            CHECK(!poll(&waiting, 1, 50));
            CHECK(!ioctl(render, FENCE_SIGNAL, &gate));
            CHECK(poll(&waiting, 1, 1000) == 1 && (waiting.revents & 1));
            close(gate);
            close(acquire);
            line("PASS: independent pending acquire gate delivered to Wayland and signaled");
        }
#endif
        close(release);
        release = -1;
    }
#ifdef PODISH_VK_NATIVE_BUFFER_PRESENT
    struct pollfd retired = {retire[1], 1, 0};
    CHECK(poll(&retired, 1, 5000) == 1 && (retired.revents & 1));
    CHECK(podish_wayland_ready());
    line("PASS: native producer -> existing HWC Wayland dmabuf/explicit-sync path, two buffers, compositor retirement "
         "and reacquire");
    podish_wayland_close();
    for (unsigned i = 0; i < 2; ++i)
        if (retire[i] >= 0)
            close(retire[i]);
#else
    line("PASS: native optimal-to-PGR1 buffer copy, 37x29, two acquisitions, actual semaphore/fence, 1073 red then "
         "green pixels");
    if (seed == 0) {
        // Destroy the previous import, then reacquire the exact same
        // already-published backing with a new private optimal image.
        // Without a real buffer->image preservation copy, the final
        // image->buffer publication cannot retain the previous green.
        vkDestroyImage(device, images[0], NULL);
        images[0] = VK_NULL_HANDLE;
        handle.data[0] = primeFds[0];
        imageInfo.pNext = &anb;
        CHECK(vkCreateImage(device, &imageInfo, NULL, &images[0]) == VK_SUCCESS);
        image = images[0];
        CHECK(vkAcquireImageANDROID(device, image, -1, 0, 0) == VK_SUCCESS);
        CHECK(vkResetCommandBuffer(cmd, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        transition(vkCmdPipelineBarrier, cmd, image, PRESENT_LAYOUT, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
        transition(vkCmdPipelineBarrier, cmd, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, PRESENT_LAYOUT);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo preserve = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &preserve, 0) == VK_SUCCESS);
        CHECK(vkQueueSignalReleaseImageANDROID(queue, 0, NULL, image, &release) == VK_SUCCESS && release >= 0);
        close(release);
        void* map = mmap(NULL, allocationSize, 1, 1, primeFds[0], 0);
        CHECK(map != (void*)-1);
        for (unsigned y = 0; y < Height; ++y)
            for (unsigned x = 0; x < Width; ++x)
                CHECK(*(const uint32_t*)((const unsigned char*)map + y * layout.rowPitch + x * 4) == 0xff00ff00u);
        CHECK(!munmap(map, allocationSize));
        line("PASS: previously published PGR1 reimport GPU buffer-to-optimal and release-copy preserves 1073 green "
             "pixels");
    }
#endif
#ifdef PODISH_VK_SMP
    if (seed == 4) {
        // All PRIME descriptor/context owners are dropped; only the native
        // image lease still holds backing. Close owner with live native objects.
        int pending = -1;
        CHECK(!ioctl(render, FENCE_CREATE, &pending));
        int signal = dup(pending);
        CHECK(signal >= 0);
        struct pending_acquire abandoned = {vkAcquireImageANDROID, device, image, pending, fence, VK_NOT_READY, 0};
        guest_pthread_t waiter;
        CHECK(!pthread_create(&waiter, NULL, acquire_worker, &abandoned));
        usleep(25000);
        CHECK(!__atomic_load_n(&abandoned.done, __ATOMIC_ACQUIRE));
        close(primeFds[0]);
        CHECK(close(HAL_WRAPPER_FD(instance)) == 0);
        CHECK(!pthread_join(waiter, NULL) && abandoned.result != VK_SUCCESS);
        CHECK(!ioctl(render, FENCE_SIGNAL, &signal));
        close(signal);
        close(render);
        CHECK(vkGetFenceStatus(device, fence) != VK_SUCCESS);
        CHECK(!hal->common.close(&hal->common));
        dlclose(lib);
        line("PASS: SMP owner close cancels pending acquire, releases abandoned imported native image and independent "
             "backing");
        return 0;
    }
#endif
    vkDestroyCommandPool(device, pool, NULL);
    vkDestroyFence(device, fence, NULL);
    vkDestroySemaphore(device, available, NULL);
    vkDestroySemaphore(device, complete, NULL);
    vkDestroyImage(device, source, NULL);
    vkFreeMemory(device, memory, NULL);
    for (unsigned i = 0; i < 2; ++i) {
        if (images[i])
            vkDestroyImage(device, images[i], NULL);
        if (primeFds[i] >= 0)
            close(primeFds[i]);
    }
    close(render);
    vkDestroyDevice(device, NULL);
    vkDestroyInstance(instance, NULL);
    CHECK(!hal->common.close(&hal->common));
    dlclose(lib);
    return 0;
}

#ifdef PODISH_VK_SMP
static int workers_ready;
static void* worker(void* arg) {
    __atomic_fetch_add(&workers_ready, 1, __ATOMIC_SEQ_CST);
    while (__atomic_load_n(&workers_ready, __ATOMIC_SEQ_CST) != 4)
        sched_yield();
    return (void*)(uintptr_t)run_native_buffer((unsigned)(uintptr_t)arg);
}
#endif
int main(void) {
    CHECK(run_native_buffer(0) == 0);
#ifdef PODISH_VK_SMP
    guest_pthread_t threads[4];
    for (unsigned i = 0; i < 4; ++i)
        CHECK(pthread_create(&threads[i], NULL, worker, (void*)(uintptr_t)(i + 1)) == 0);
    for (unsigned i = 0; i < 4; ++i) {
        void* result = (void*)1;
        CHECK(pthread_join(threads[i], &result) == 0 && !result);
    }
    line("PASS: four concurrent PGR1 import/acquire/release lifetimes");
#endif
    return 0;
}
