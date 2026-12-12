// Actual gralloc.podish HAL using the stock loader for its layout device;
// import its allocated PGR1 handle on the stock-created app device.
#include <hardware/gralloc.h>
#include <linux/sync_file.h>
#include <poll.h>
#include <sys/mman.h>
#ifdef PODISH_VK_STOCK_COLOR_BUFFER
#include "android-stock-native-color-draw.h"
#ifdef PODISH_VK_STOCK_PRESENT
#include "wayland.h"
#include <errno.h>
#include <pthread.h>
#include <signal.h>
#include <sys/ioctl.h>
#include <unistd.h>
#endif
#endif
#ifdef PODISH_VK_STOCK_PRESENT
struct consumer_blocked_acquire {
    VkResult (*acquire)(VkDevice, VkImage, int, VkSemaphore, VkFence);
    VkDevice device;
    VkImage image;
    int fd;
    int done;
    VkResult result;
};
static void ignore_consumer_signal(int sig) {
    (void)sig;
}
static void* consumer_acquire_worker(void* opaque) {
    struct consumer_blocked_acquire* p = opaque;
    // A pending guest dependency must not block a late prior commit.
    // Omitting it or signaling it early must not replace GPU retirement.
    p->result = p->acquire(p->device, p->image, p->fd, 0, 0);
    __atomic_store_n(&p->done, 1, __ATOMIC_RELEASE);
    return NULL;
}
#endif
#ifdef PODISH_VK_CHECKPOINT_ACTIVE_PRESENT
static int checkpoint_active_present_done;
static int checkpoint_active_present(int retire_fd, int prime_fd) {
    struct pollfd retirement = {retire_fd, POLLIN, 0};
    CHECK(retire_fd >= 0 && poll(&retirement, 1, 0) == 0);
    int fd = open("/sys/podish/checkpoint", 2);
    CHECK(fd >= 0);
    checkpoint_active_present_done = 1;
    line("READY: checkpoint with active PGR1 Wayland attachment and explicit retirement fence");
    CHECK(write(fd, "1\n", 2) == 2);
    for (;;) {
        char state[16] = {0};
        CHECK(lseek(fd, 0, SEEK_SET) == 0);
        ssize_t n = read(fd, state, sizeof(state));
        if (n == 5 && !memcmp(state, "idle\n", 5))
            break;
        if (n != 8 || memcmp(state, "pending\n", 8)) {
            line("FAIL: active presentation checkpoint rejected");
            line(state);
            return 1;
        }
        usleep(10000);
    }
    close(fd);
    CHECK(podish_wayland_test_roundtrip());
    retirement.revents = 0;
    int retirement_status = poll(&retirement, 1, 0);
    result("restored active retirement poll result", retirement_status);
    result("restored active retirement poll revents", retirement.revents);
    CHECK(retirement_status == 1 && retirement.revents == POLLIN);
    struct sync_file_info sync_info = {0};
    CHECK(ioctl(retire_fd, SYNC_IOC_FILE_INFO, &sync_info) == 0);
    CHECK(sync_info.status == -EIO);
    struct pollfd prime = {prime_fd, POLLIN, 0};
    CHECK(poll(&prime, 1, 0) == 1 && prime.revents == POLLERR);
    uint64_t sync_flags = 1; // DMA_BUF_SYNC_READ | DMA_BUF_SYNC_START
    errno = 0;
    CHECK(ioctl(prime_fd, 0x40086200UL, &sync_flags) == -1 && errno == EIO);
    line("PASS: restored pending release fence and old PGR1 PRIME report loss");
    line("PASS: restored active PGR1 Wayland connection remains usable");
    return 0;
}
#endif
static int stock_native_gralloc(void* loader, VkDevice device, uint32_t family) {
    CHECK(open("/dev/podish-vulkan", 2) < 0 && open("/dev/dri/renderD129", 2) < 0);
    int shared = open("/dev/podish-gpu", 2);
    CHECK(shared >= 0);
    close(shared);
    void* grallocLib = dlopen("/vendor/lib64/hw/gralloc.podish.so", 2);
    CHECK(grallocLib);
    gralloc_module_t* gralloc = dlsym(grallocLib, "HMI");
    alloc_device_t* allocator = NULL;
    CHECK(gralloc && gralloc->common.methods &&
          gralloc->common.methods->open(&gralloc->common, GRALLOC_HARDWARE_GPU0, (hw_device_t**)&allocator) == 0 &&
          allocator);
    buffer_handle_t handle = NULL;
    int stride = 0;
    CHECK(allocator->alloc(allocator, 32, 32, HAL_PIXEL_FORMAT_RGBA_8888, GRALLOC_USAGE_HW_RENDER, &handle, &stride) ==
              0 &&
          handle && stride >= 32);
    CHECK(handle->numFds == 1 && handle->numInts == 8 && handle->data[1] == 0x50475231 && handle->data[2] == 32 &&
          handle->data[3] == 32 && handle->data[5] == stride && handle->data[6] == stride * 4 &&
          fcntl(handle->data[0], 1) >= 0);
    line("PASS: actual backend-neutral gralloc HAL allocated deterministic PGR1");

    // The public stock loader's WSI implementation makes these private
    // driver calls itself. This fixture invokes the same generated veneers
    // on the stock-created device, with the real gralloc handle; it does not
    // fabricate an ANativeWindow or claim vkCreateSwapchainKHR has executed.
    void* halLib = dlopen("/vendor/lib64/hw/vulkan.podish-direct.so", 2);
    CHECK(halLib);
    struct hal_module* module = dlsym(halLib, "HMI");
    struct hal_device* hal = NULL;
    CHECK(module && module->methods->open(module, "vk0", (struct hal_device_common**)&hal) == 0);
    PFN_vkGetDeviceProcAddr get = (PFN_vkGetDeviceProcAddr)hal->get((VkInstance)device, "vkGetDeviceProcAddr");
    CHECK(get);
    PFN_vkCreateImage create = (PFN_vkCreateImage)get(device, "vkCreateImage");
    PFN_vkDestroyImage destroy = (PFN_vkDestroyImage)get(device, "vkDestroyImage");
    CHECK(create && destroy);
    struct {
        VkStructureType sType;
        const void* pNext;
        uint32_t usage;
    } swap = {.sType = (VkStructureType)1000010001};
    struct {
        VkStructureType sType;
        const void* pNext;
        const void* handle;
        int stride, format, usage;
        uint64_t consumer, producer;
    } native = {.sType = (VkStructureType)1000010000,
                .pNext = &swap,
                .handle = handle,
                .stride = stride,
                .format = HAL_PIXEL_FORMAT_RGBA_8888,
                .usage = GRALLOC_USAGE_HW_RENDER,
                .producer = 0x200};
    VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                            .pNext = &native,
                            .imageType = VK_IMAGE_TYPE_2D,
                            .format = VK_FORMAT_R8G8B8A8_UNORM,
                            .extent = {32, 32, 1},
                            .mipLevels = 1,
                            .arrayLayers = 1,
                            .samples = VK_SAMPLE_COUNT_1_BIT,
                            .usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT};
    VkImage image = 0;
    CHECK(create(device, &ci, NULL, &image) == VK_SUCCESS && image);
    typedef VkResult (*Acquire)(VkDevice, VkImage, int, VkSemaphore, VkFence);
    typedef VkResult (*Release)(VkQueue, uint32_t, const VkSemaphore*, VkImage, int*);
    Acquire acquire = (Acquire)get(device, "vkAcquireImageANDROID");
    Release release = (Release)get(device, "vkQueueSignalReleaseImageANDROID");
    CHECK(acquire && release && acquire(device, image, -1, 0, 0) == VK_SUCCESS);
    LOAD(vkGetDeviceQueue);
    LOAD(vkCreateCommandPool);
    LOAD(vkDestroyCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdClearColorImage);
    LOAD(vkQueueSubmit);
    VkQueue queue = NULL;
    vkGetDeviceQueue(device, family, 0, &queue);
    CHECK(queue);
    VkCommandPoolCreateInfo pci = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
    VkCommandPool pool = 0;
    CHECK(vkCreateCommandPool(device, &pci, NULL, &pool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo cai = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBuffer cmd = NULL;
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                    .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                    .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                    .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                    .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .image = image,
                                    .subresourceRange = range};
#ifdef PODISH_VK_STOCK_SYNC2_PRESENT
    PFN_vkCmdPipelineBarrier2KHR barrier2 = (PFN_vkCmdPipelineBarrier2KHR)get(device, "vkCmdPipelineBarrier2KHR");
    PFN_vkQueueSubmit2KHR submit2 = (PFN_vkQueueSubmit2KHR)get(device, "vkQueueSubmit2KHR");
    CHECK(barrier2 && submit2);
    VkImageMemoryBarrier2 imageBarrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                                          .dstStageMask = VK_PIPELINE_STAGE_2_CLEAR_BIT,
                                          .dstAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                          .oldLayout = barrier.oldLayout,
                                          .newLayout = barrier.newLayout,
                                          .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                          .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                          .image = image,
                                          .subresourceRange = range};
    VkDependencyInfo dependency = {.sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                                   .imageMemoryBarrierCount = 1,
                                   .pImageMemoryBarriers = &imageBarrier};
    barrier2(cmd, &dependency);
#else
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &barrier);
#endif
    VkClearColorValue color = {.float32 = {1, 0, 1, 1}};
    vkCmdClearColorImage(cmd, image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &color, 1, &range);
    barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    barrier.newLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;
    barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    barrier.dstAccessMask = 0;
#ifdef PODISH_VK_STOCK_SYNC2_PRESENT
    imageBarrier.oldLayout = barrier.oldLayout;
    imageBarrier.newLayout = barrier.newLayout;
    imageBarrier.srcStageMask = VK_PIPELINE_STAGE_2_CLEAR_BIT;
    imageBarrier.srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT;
    imageBarrier.dstStageMask = VK_PIPELINE_STAGE_2_NONE;
    imageBarrier.dstAccessMask = 0;
    barrier2(cmd, &dependency);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkCommandBufferSubmitInfo command = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO, .commandBuffer = cmd};
    VkSubmitInfo2 submission = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2, .commandBufferInfoCount = 1, .pCommandBufferInfos = &command};
    CHECK(submit2(queue, 1, &submission, VK_NULL_HANDLE) == VK_SUCCESS);
    line("PASS: real gralloc sync2 explicit PRESENT transition and submit2");
#else
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, 0, 0, NULL, 0, NULL,
                         1, &barrier);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
#endif
    int fence = -1;
    CHECK(release(queue, 0, NULL, image, &fence) == VK_SUCCESS && fence >= 0);
    struct pollfd p = {.fd = fence, .events = POLLIN};
    CHECK(poll(&p, 1, 5000) == 1 && (p.revents & POLLIN));
    close(fence);
    // Test-only final readback of actual gralloc allocation. No CPU relay.
    void* mapped = mmap(NULL, (size_t)handle->data[8], PROT_READ, MAP_SHARED, handle->data[0], 0);
    CHECK(mapped != MAP_FAILED);
    for (unsigned y = 0; y < 32; ++y)
        for (unsigned x = 0; x < 32; ++x)
            CHECK(*(const uint32_t*)((const unsigned char*)mapped + y * stride * 4 + x * 4) == 0xffff00ffu);
    CHECK(munmap(mapped, (size_t)handle->data[8]) == 0);
#ifdef PODISH_VK_STOCK_COLOR_BUFFER
    // Actual allocator handles, two color attachments, three frames. Reuse
    // buffer 0 after its real retire fence; LOAD from PRESENT must preserve.
    buffer_handle_t colorHandles[2] = {NULL, NULL};
    VkImage colorImages[2] = {0, 0};
    int strides[2] = {0, 0};
    for (unsigned k = 0; k < 2; ++k) {
        CHECK(allocator->alloc(allocator, 32, 32, HAL_PIXEL_FORMAT_RGBA_8888, GRALLOC_USAGE_HW_RENDER, &colorHandles[k],
                               &strides[k]) == 0);
        native.handle = colorHandles[k];
        native.stride = strides[k];
        ci.usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
        CHECK(create(device, &ci, NULL, &colorImages[k]) == VK_SUCCESS);
    }
    int retire[2] = {-1, -1};
#ifdef PODISH_VK_STOCK_PRESENT
    CHECK(podish_wayland_ready() && podish_wayland_has_dmabuf());
    pthread_t consumer_waiter;
    CHECK(signal(SIGUSR1, ignore_consumer_signal) != SIG_ERR);
    struct consumer_blocked_acquire early = {acquire, device, colorImages[0], -1, 0, VK_ERROR_UNKNOWN};
#endif
    for (unsigned frame = 0; frame < 3; ++frame) {
        unsigned k = frame % 2;
        // Hand the actual HWC retire fd directly to the driver. It may
        // still be pending; the emulator must suspend without blocking HWC.
#ifdef PODISH_VK_STOCK_PRESENT
        if (frame == 2) {
            CHECK(!pthread_join(consumer_waiter, NULL) && early.result == VK_SUCCESS);
            struct pollfd old = {retire[0], POLLIN, 0};
            CHECK(poll(&old, 1, 5000) == 1 && (old.revents & POLLIN));
            close(retire[0]);
            line("PASS: omitted guest retire fence still waited for actual consumer GPU retirement");
        } else
#endif
            CHECK(acquire(device, colorImages[k], retire[k], 0, 0) == VK_SUCCESS);
        retire[k] = -1;
        CHECK(stock_native_draw(loader, device, queue, pool, colorImages[k], frame == 2, frame == 1, 0) == 0);
        int releaseFd = -1;
        CHECK(release(queue, 0, NULL, colorImages[k], &releaseFd) == VK_SUCCESS && releaseFd >= 0);
        struct pollfd ready = {releaseFd, POLLIN, 0};
#ifdef PODISH_VK_STOCK_PRESENT
        // Frame 1 passes the actual Vulkan release fence to Wayland before
        // the CPU waits for publication. Frame 0 preserves the separate
        // late-commit/reacquire test below.
        if (frame == 1) {
            int immediate = poll(&ready, 1, 0);
            CHECK(immediate == 0 || (immediate == 1 && (ready.revents & POLLIN) && !(ready.revents & POLLERR)));
            if (immediate == 0)
                line("PASS: Vulkan handed an unsignaled release fence to Wayland");
            retire[k] = podish_wayland_present_dmabuf(colorHandles[k]->data[0], 32, 32, strides[k] * 4, 0, 0x34324241,
                                                      releaseFd);
            CHECK(retire[k] >= 0);
        }
#endif
        CHECK(poll(&ready, 1, 5000) == 1 && (ready.revents & POLLIN) && !(ready.revents & POLLERR));
        // Test-only observation; no presentation relay.
        const unsigned char* bytes =
            mmap(NULL, colorHandles[k]->data[8], PROT_READ, MAP_SHARED, colorHandles[k]->data[0], 0);
        CHECK(bytes != MAP_FAILED);
        CHECK(stock_native_triangle_rows(bytes, strides[k] * 4, frame == 1, 0));
        CHECK(munmap((void*)bytes, colorHandles[k]->data[8]) == 0);
        line("PASS: exact Vulkan PGR1 triangle row order (wide top, narrow bottom)");
#ifdef PODISH_VK_STOCK_PRESENT
        // A managed backing already has a real published GPU epoch. Test
        // the independent virtual acquire wait without presenting uninitialized bytes.
        int pending = -1;
        int syncDevice = -1, writerSignal = -1;
        if (frame == 0) {
            syncDevice = open("/dev/podish-gpu", 2);
            CHECK(syncDevice >= 0 && !ioctl(syncDevice, 0x8004b701UL, &pending));
            CHECK(!ioctl(syncDevice, 0x8004b701UL, &early.fd));
            writerSignal = dup(early.fd);
            CHECK(writerSignal >= 0 && !pthread_create(&consumer_waiter, NULL, consumer_acquire_worker, &early));
            // Ensure the ioctl consumed the exact pending writer dependency
            // before the preceding frame even reaches Wayland.
            for (unsigned attempt = 0; attempt < 500 && fcntl(early.fd, 1) >= 0; ++attempt)
                usleep(10000);
            CHECK(fcntl(early.fd, 1) < 0 && !__atomic_load_n(&early.done, __ATOMIC_ACQUIRE));
        }
        if (frame != 1)
            retire[k] = podish_wayland_present_dmabuf(colorHandles[k]->data[0], 32, 32, strides[k] * 4, 0, 0x34324241,
                                                      pending >= 0 ? pending : releaseFd);
        CHECK(retire[k] >= 0);
        close(releaseFd);
        if (pending >= 0) {
            usleep(50000);
            CHECK(!ioctl(syncDevice, 0x4004b702UL, &pending));
            close(pending);
        }
        CHECK(podish_wayland_test_roundtrip());
#ifdef PODISH_VK_CHECKPOINT_ACTIVE_PRESENT
        if (frame == 2 && !checkpoint_active_present_done) {
            CHECK(checkpoint_active_present(retire[k], colorHandles[k]->data[0]) == 0);
            // Close the restored attachment before freeing its PGR1 backing.
            podish_wayland_close();
            for (unsigned j = 0; j < 2; ++j) {
                if (retire[j] >= 0)
                    close(retire[j]);
                destroy(device, colorImages[j], NULL);
                CHECK(allocator->free(allocator, colorHandles[j]) == 0);
            }
            vkDestroyCommandPool(device, pool, NULL);
            destroy(device, image, NULL);
            CHECK(allocator->free(allocator, handle) == 0);
            CHECK(allocator->common.close(&allocator->common) == 0);
            CHECK(hal->common.close(&hal->common) == 0);
            return 0;
        }
#endif
        if (frame == 0) {
            line("PASS: published GPU backing accepted by late Wayland commit while writer waits on guest dependency");
            CHECK(!ioctl(syncDevice, 0x4004b702UL, &writerSignal));
            close(writerSignal);
            close(syncDevice);
            usleep(50000);
            CHECK(!__atomic_load_n(&early.done, __ATOMIC_ACQUIRE));
#ifdef PODISH_VK_STOCK_ACQUIRE_TIMEOUT
            // No replacement ever arrives while this acquire waits. The
            // actual host retirement wait must return a bounded failure.
            CHECK(!pthread_join(consumer_waiter, NULL) && early.result != VK_SUCCESS);
            line("PASS: retained display consumer causes bounded acquire failure, not permanent wait");
#else
            CHECK(!pthread_kill(consumer_waiter, SIGUSR1));
            CHECK(!pthread_join(consumer_waiter, NULL) && early.result != VK_SUCCESS);
#endif
            early.fd = -1;
            early.done = 0;
            early.result = VK_ERROR_UNKNOWN;
            CHECK(!pthread_create(&consumer_waiter, NULL, consumer_acquire_worker, &early));
            usleep(50000);
            CHECK(!__atomic_load_n(&early.done, __ATOMIC_ACQUIRE));
            line("PASS: acquire cancellation did not release the actual consumer or strand the next reservation");
        }
#else
        retire[k] = releaseFd;
#endif
    }
    line("PASS: three GPU-written PGR1 frame pixel oracles (288 red / 736 background)");
#ifdef PODISH_VK_STOCK_PRESENT
    struct pollfd retired = {retire[1], POLLIN, 0};
    CHECK(poll(&retired, 1, 5000) == 1 && (retired.revents & POLLIN));
#ifdef PODISH_VK_STOCK_ORIENTATION_CAPTURE
    // Keep the actual last GPU frame visible for a host-window screenshot.
    // No extra publication, buffer write, or change to retirement ordering.
    line("READY: Vulkan orientation screenshot (wide red top, blue/green above yellow/cyan)");
    sleep(5);
#endif
    podish_wayland_close();
    line("PASS: stock public Vulkan render into private optimal image -> GPU release copy -> three Wayland frames, "
         "retirement/reacquire");
#else
    line("PASS: stock color attachment GPU triangle, 288 red/736 quadrant pixels, preserved LOAD after reacquire");
    // A new private optimal image has no prior contents. Import the same
    // published PGR1 into it, LOAD without drawing, then republish. This
    // exercises the reverse buffer-to-image copy as well as release-copy.
    close(retire[0]);
    retire[0] = -1;
    destroy(device, colorImages[0], NULL);
    colorImages[0] = VK_NULL_HANDLE;
    native.handle = colorHandles[0];
    native.stride = strides[0];
    CHECK(create(device, &ci, NULL, &colorImages[0]) == VK_SUCCESS);
    CHECK(acquire(device, colorImages[0], -1, 0, 0) == VK_SUCCESS);
    CHECK(stock_native_draw(loader, device, queue, pool, colorImages[0], 1, 0, 0) == 0);
    CHECK(release(queue, 0, NULL, colorImages[0], &retire[0]) == VK_SUCCESS && retire[0] >= 0);
    struct pollfd republished = {retire[0], POLLIN, 0};
    CHECK(poll(&republished, 1, 5000) == 1 && (republished.revents & POLLIN) && !(republished.revents & POLLERR));
    const unsigned char* rows =
        mmap(NULL, colorHandles[0]->data[8], PROT_READ, MAP_SHARED, colorHandles[0]->data[0], 0);
    CHECK(rows != MAP_FAILED);
    CHECK(stock_native_triangle_rows(rows, strides[0] * 4, 0, 0));
    CHECK(munmap((void*)rows, colorHandles[0]->data[8]) == 0);
    line("PASS: published PGR1 reimport buffer-to-optimal and release-copy preserve every asymmetric pixel");
#endif
    for (unsigned k = 0; k < 2; ++k) {
        if (retire[k] >= 0)
            close(retire[k]);
        destroy(device, colorImages[k], NULL);
        CHECK(allocator->free(allocator, colorHandles[k]) == 0);
    }
#endif
    vkDestroyCommandPool(device, pool, NULL);
    destroy(device, image, NULL);
    CHECK(allocator->free(allocator, handle) == 0);
    CHECK(allocator->common.close(&allocator->common) == 0);
    CHECK(hal->common.close(&hal->common) == 0);
    line("PASS: actual allocator native_handle imported on stock-created device; public stock GPU clear, private "
         "release fence and 1024 magenta pixels");
    return 0;
}
