// Actual native timeline values, scheduler host waits, legacy and submit2
// GPU signaling. Both personalities use the same public extension calls.
extern int pthread_create(long*, const void*, void* (*)(void*), void*);
extern int pthread_join(long, void**);
extern int sched_yield(void);
extern int usleep(unsigned);
extern int pthread_kill(long, int);
extern void (*signal(int, void (*)(int)))(int);
#include <time.h>

struct timeline_wait_probe {
    PFN_vkWaitSemaphoresKHR wait;
    VkDevice device;
    VkSemaphore semaphores[2];
    uint64_t values[2];
    uint32_t count, flags;
    uint64_t timeout; // zero means infinite in this test helper
    int started, done;
    VkResult result;
};
static void* timeline_wait_worker(void* data) {
    struct timeline_wait_probe* p = data;
    VkSemaphoreWaitInfo info = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO,
                                .flags = p->flags,
                                .semaphoreCount = p->count,
                                .pSemaphores = p->semaphores,
                                .pValues = p->values};
    __atomic_store_n(&p->started, 1, __ATOMIC_RELEASE);
    p->result = p->wait(p->device, &info, p->timeout ? p->timeout : UINT64_MAX);
    __atomic_store_n(&p->done, 1, __ATOMIC_RELEASE);
    return NULL;
}
static int start_timeline_wait(struct timeline_wait_probe* p, long* thread) {
    p->started = p->done = 0;
    p->result = VK_NOT_READY;
    CHECK(!pthread_create(thread, NULL, timeline_wait_worker, p));
    while (!__atomic_load_n(&p->started, __ATOMIC_ACQUIRE))
        sched_yield();
    usleep(20000);
    CHECK(!__atomic_load_n(&p->done, __ATOMIC_ACQUIRE));
    return 0;
}
#ifdef PODISH_VK_DIRECT_PROMOTED
static void ignore_timeline_signal(int sig) {
    (void)sig;
}
#endif

struct deferred_fence_probe {
    PFN_vkWaitForFences wait;
    VkDevice device;
    VkFence fence;
    int started, done;
    VkResult result;
};
static void* deferred_fence_worker(void* data) {
    struct deferred_fence_probe* p = data;
    __atomic_store_n(&p->started, 1, __ATOMIC_RELEASE);
    p->result = p->wait(p->device, 1, &p->fence, VK_TRUE, UINT64_C(5000000000));
    __atomic_store_n(&p->done, 1, __ATOMIC_RELEASE);
    return NULL;
}

struct deferred_idle_probe {
    PFN_vkQueueWaitIdle queueWait;
    PFN_vkDeviceWaitIdle deviceWait;
    VkQueue queue;
    VkDevice device;
    int started, done;
    VkResult result;
};
static void* deferred_idle_worker(void* data) {
    struct deferred_idle_probe* p = data;
    __atomic_store_n(&p->started, 1, __ATOMIC_RELEASE);
    p->result = p->queueWait ? p->queueWait(p->queue) : p->deviceWait(p->device);
    __atomic_store_n(&p->done, 1, __ATOMIC_RELEASE);
    return NULL;
}

static int timeline_probe(void* loader, VkDevice device, VkQueue queue, VkCommandPool pool, VkBuffer buffers[2],
                          VkDeviceMemory readback, VkMemoryPropertyFlags flags) {
    LOAD(vkGetDeviceProcAddr);
#define TL(name)                                                                                                       \
    PFN_##name name = (PFN_##name)vkGetDeviceProcAddr(device, #name);                                                  \
    CHECK(name)
    TL(vkGetSemaphoreCounterValueKHR);
    TL(vkSignalSemaphoreKHR);
    TL(vkWaitSemaphoresKHR);
    TL(vkQueueSubmit2KHR);
    LOAD(vkQueueSubmit);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    LOAD(vkCreateFence);
    LOAD(vkWaitForFences);
    LOAD(vkGetFenceStatus);
    LOAD(vkQueueWaitIdle);
    LOAD(vkDeviceWaitIdle);
    LOAD(vkDestroyFence);
#ifdef PODISH_VK_DIRECT_PROMOTED
    LOAD(vkResetFences);
#endif
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdFillBuffer);
    LOAD(vkCmdCopyBuffer);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);

    VkSemaphore timelines[2] = {VK_NULL_HANDLE, VK_NULL_HANDLE}, binary = VK_NULL_HANDLE;
    VkSemaphoreTypeCreateInfo type = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                      .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE,
                                      .initialValue = 3};
    VkSemaphoreCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &type};
    CHECK(vkCreateSemaphore(device, &ci, NULL, &timelines[0]) == VK_SUCCESS);
    type.initialValue = 0;
    CHECK(vkCreateSemaphore(device, &ci, NULL, &timelines[1]) == VK_SUCCESS);
    ci.pNext = NULL;
    CHECK(vkCreateSemaphore(device, &ci, NULL, &binary) == VK_SUCCESS);
    uint64_t value = 0;
    CHECK(vkGetSemaphoreCounterValueKHR(device, timelines[0], &value) == VK_SUCCESS && value == 3);
    CHECK(vkGetSemaphoreCounterValueKHR(device, timelines[1], &value) == VK_SUCCESS && value == 0);
    uint64_t target[2] = {5, 0};
    VkSemaphoreWaitInfo wait = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO,
                                .semaphoreCount = 2,
                                .pSemaphores = timelines,
                                .pValues = target};
    CHECK(vkWaitSemaphoresKHR(device, &wait, 0) == VK_TIMEOUT);
    wait.flags = VK_SEMAPHORE_WAIT_ANY_BIT;
    CHECK(vkWaitSemaphoresKHR(device, &wait, 0) == VK_SUCCESS);
    wait.flags = 0;
    struct timespec beginTime, endTime;
    CHECK(!clock_gettime(CLOCK_MONOTONIC, &beginTime));
    CHECK(vkWaitSemaphoresKHR(device, &wait, UINT64_C(25000000)) == VK_TIMEOUT);
    CHECK(!clock_gettime(CLOCK_MONOTONIC, &endTime));
    int64_t elapsed = (endTime.tv_sec - beginTime.tv_sec) * INT64_C(1000000000) + endTime.tv_nsec - beginTime.tv_nsec;
    CHECK(elapsed >= INT64_C(25000000));
    struct timeline_wait_probe worker = {.wait = vkWaitSemaphoresKHR,
                                         .device = device,
                                         .semaphores = {timelines[0], timelines[1]},
                                         .values = {5, 4},
                                         .count = 2,
                                         .timeout = UINT64_C(5000000000)};
    long thread;
    CHECK(!start_timeline_wait(&worker, &thread));
    VkSemaphoreSignalInfo signalInfo = {
        .sType = VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO, .semaphore = timelines[0], .value = 5};
    CHECK(vkSignalSemaphoreKHR(device, &signalInfo) == VK_SUCCESS);
    usleep(10000);
    CHECK(!__atomic_load_n(&worker.done, __ATOMIC_ACQUIRE)); // ALL still unsatisfied
    signalInfo.semaphore = timelines[1];
    signalInfo.value = 4;
    CHECK(vkSignalSemaphoreKHR(device, &signalInfo) == VK_SUCCESS);
    CHECK(!pthread_join(thread, NULL) && worker.result == VK_SUCCESS);
    worker.flags = VK_SEMAPHORE_WAIT_ANY_BIT;
    worker.values[0] = 7;
    worker.values[1] = 99;
    CHECK(!start_timeline_wait(&worker, &thread));
    signalInfo.semaphore = timelines[0];
    signalInfo.value = 7;
    CHECK(vkSignalSemaphoreKHR(device, &signalInfo) == VK_SUCCESS);
    CHECK(!pthread_join(thread, NULL) && worker.result == VK_SUCCESS);
    CHECK(vkGetSemaphoreCounterValueKHR(device, timelines[0], &value) == VK_SUCCESS && value == 7);
#ifdef PODISH_VK_DIRECT_PROMOTED
    CHECK(vkSignalSemaphoreKHR(device, &signalInfo) != VK_SUCCESS); // non-increasing
    CHECK(vkGetSemaphoreCounterValueKHR(device, binary, &value) != VK_SUCCESS);
#endif
    line("PASS: actual timeline initial/counter, zero/finite timeout, host cross-thread wait-all and wait-any signals");

    VkCommandBuffer cmd = NULL;
    VkCommandBufferAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                      .commandPool = pool,
                                      .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                      .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(cmd, buffers[0], 0, 4096, 0x7143de29);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSemaphore signalSemaphores[2] = {timelines[0], binary};
    uint64_t waitValue = 7, signalValues[2] = {8, 0x12345678}; // binary value ignored by spec
    VkTimelineSemaphoreSubmitInfo timelineSubmit = {.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                                                    .waitSemaphoreValueCount = 1,
                                                    .pWaitSemaphoreValues = &waitValue,
                                                    .signalSemaphoreValueCount = 2,
                                                    .pSignalSemaphoreValues = signalValues};
    uint32_t groupWait = 0, groupSignals[2] = {0, 0}, groupMask = 1;
    VkDeviceGroupSubmitInfo groupSubmit = {.sType = VK_STRUCTURE_TYPE_DEVICE_GROUP_SUBMIT_INFO,
                                           .pNext = &timelineSubmit,
                                           .waitSemaphoreCount = 1,
                                           .pWaitSemaphoreDeviceIndices = &groupWait,
                                           .commandBufferCount = 1,
                                           .pCommandBufferDeviceMasks = &groupMask,
                                           .signalSemaphoreCount = 2,
                                           .pSignalSemaphoreDeviceIndices = groupSignals};
    VkPipelineStageFlags stage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkSubmitInfo legacy = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                           .pNext = &groupSubmit,
                           .waitSemaphoreCount = 1,
                           .pWaitSemaphores = timelines,
                           .pWaitDstStageMask = &stage,
                           .commandBufferCount = 1,
                           .pCommandBuffers = &cmd,
                           .signalSemaphoreCount = 2,
                           .pSignalSemaphores = signalSemaphores};
#ifdef PODISH_VK_DIRECT_PROMOTED
    groupWait = 1;
    CHECK(vkQueueSubmit(queue, 1, &legacy, VK_NULL_HANDLE) != VK_SUCCESS);
    groupWait = 0;
    groupSubmit.signalSemaphoreCount = 1;
    CHECK(vkQueueSubmit(queue, 1, &legacy, VK_NULL_HANDLE) != VK_SUCCESS);
    groupSubmit.signalSemaphoreCount = 2;
    timelineSubmit.waitSemaphoreValueCount = 0;
    CHECK(vkQueueSubmit(queue, 1, &legacy, VK_NULL_HANDLE) != VK_SUCCESS);
    timelineSubmit.waitSemaphoreValueCount = 1;
    waitValue = 99;
    CHECK(vkQueueSubmit(queue, 1, &legacy, VK_NULL_HANDLE) != VK_SUCCESS); // same-semaphore signal must exceed wait
    waitValue = 7;
#endif
    worker.flags = 0;
    worker.count = 1;
    worker.values[0] = 8;
    CHECK(!start_timeline_wait(&worker, &thread));
    CHECK(vkQueueSubmit(queue, 1, &legacy, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(!pthread_join(thread, NULL) && worker.result == VK_SUCCESS);
    CHECK(vkGetSemaphoreCounterValueKHR(device, timelines[0], &value) == VK_SUCCESS && value == 8);
    legacy.pNext = &timelineSubmit;
    vkFreeCommandBuffers(device, pool, 1, &cmd);

    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    VkBufferCopy region = {.size = 4096};
    vkCmdCopyBuffer(cmd, buffers[0], buffers[1], 1, &region);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkCommandBufferSubmitInfo command = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO, .commandBuffer = cmd};
    VkSemaphoreSubmitInfo waits[2] = {{.sType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                                       .semaphore = timelines[0],
                                       .value = 8,
                                       .stageMask = VK_PIPELINE_STAGE_2_COPY_BIT},
                                      {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                                       .semaphore = binary,
                                       .value = 0xdeadbeef,
                                       .stageMask = VK_PIPELINE_STAGE_2_COPY_BIT}};
    VkSemaphoreSubmitInfo signal2 = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                                     .semaphore = timelines[0],
                                     .value = 9,
                                     .stageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT};
    VkSubmitInfo2 submit2 = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2,
                             .waitSemaphoreInfoCount = 2,
                             .pWaitSemaphoreInfos = waits,
                             .commandBufferInfoCount = 1,
                             .pCommandBufferInfos = &command,
                             .signalSemaphoreInfoCount = 1,
                             .pSignalSemaphoreInfos = &signal2};
#ifdef PODISH_VK_DIRECT_PROMOTED
    waits[0].value = 99;
    CHECK(vkQueueSubmit2KHR(queue, 1, &submit2, VK_NULL_HANDLE) != VK_SUCCESS);
    waits[0].value = 8;
#endif
    VkFenceCreateInfo fi = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fence = VK_NULL_HANDLE;
    CHECK(vkCreateFence(device, &fi, NULL, &fence) == VK_SUCCESS);
    worker.values[0] = 9;
    CHECK(!start_timeline_wait(&worker, &thread));
    CHECK(vkQueueSubmit2KHR(queue, 1, &submit2, fence) == VK_SUCCESS);
    CHECK(!pthread_join(thread, NULL) && worker.result == VK_SUCCESS);
    CHECK(vkWaitForFences(device, 1, &fence, VK_TRUE, UINT64_MAX) == VK_SUCCESS);
    CHECK(vkGetSemaphoreCounterValueKHR(device, timelines[0], &value) == VK_SUCCESS && value == 9);
    void* mapped = NULL;
    CHECK(vkMapMemory(device, readback, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS && mapped);
    if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange range = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = readback, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    }
    for (unsigned i = 0; i < 1024; ++i)
        CHECK(((const uint32_t*)mapped)[i] == 0x7143de29);
    vkUnmapMemory(device, readback);
    vkDestroyFence(device, fence, NULL);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    line("PASS: actual mixed legacy/submit2 timeline+binary GPU signal/wait, cross-thread wake and 4096-byte readback");
    // Ordinary semaphore-only submits are real native queue operations,
    // not host counter shortcuts.
    legacy.commandBufferCount = 0;
    legacy.pCommandBuffers = NULL;
    legacy.waitSemaphoreCount = 0;
    legacy.pWaitSemaphores = NULL;
    legacy.pWaitDstStageMask = NULL;
    legacy.signalSemaphoreCount = 1;
    legacy.pSignalSemaphores = timelines;
    timelineSubmit.waitSemaphoreValueCount = 0;
    timelineSubmit.pWaitSemaphoreValues = NULL;
    timelineSubmit.signalSemaphoreValueCount = 1;
    signalValues[0] = 10;
    worker.values[0] = 10;
    CHECK(!start_timeline_wait(&worker, &thread));
    CHECK(vkQueueSubmit(queue, 1, &legacy, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(!pthread_join(thread, NULL) && worker.result == VK_SUCCESS);
    submit2.commandBufferInfoCount = 0;
    submit2.pCommandBufferInfos = NULL;
    submit2.waitSemaphoreInfoCount = 0;
    submit2.pWaitSemaphoreInfos = NULL;
    signal2.value = 11;
    worker.values[0] = 11;
    CHECK(!start_timeline_wait(&worker, &thread));
    CHECK(vkQueueSubmit2KHR(queue, 1, &submit2, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(!pthread_join(thread, NULL) && worker.result == VK_SUCCESS);
    CHECK(vkGetSemaphoreCounterValueKHR(device, timelines[0], &value) == VK_SUCCESS && value == 11);
    line("PASS: real commandless legacy and Submit2 timeline queue signals");

    // Two FIFO submissions admitted before the host signal. Actual native
    // transfer retirement, not just timeline counters, proves ordering.
    VkCommandBuffer deferred[2];
    CHECK(vkAllocateCommandBuffers(device, &ai, &deferred[0]) == VK_SUCCESS);
    CHECK(vkAllocateCommandBuffers(device, &ai, &deferred[1]) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(deferred[0], &begin) == VK_SUCCESS);
    vkCmdFillBuffer(deferred[0], buffers[0], 0, 4096, 0xb5827da4);
    CHECK(vkEndCommandBuffer(deferred[0]) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(deferred[1], &begin) == VK_SUCCESS);
    vkCmdCopyBuffer(deferred[1], buffers[0], buffers[1], 1, &region);
    CHECK(vkEndCommandBuffer(deferred[1]) == VK_SUCCESS);
    VkFence fences[2];
    CHECK(vkCreateFence(device, &fi, NULL, &fences[0]) == VK_SUCCESS);
    CHECK(vkCreateFence(device, &fi, NULL, &fences[1]) == VK_SUCCESS);
    waitValue = 12;
    signalValues[0] = 13;
    timelineSubmit.waitSemaphoreValueCount = 1;
    timelineSubmit.pWaitSemaphoreValues = &waitValue;
    legacy.waitSemaphoreCount = 1;
    legacy.pWaitSemaphores = timelines;
    legacy.pWaitDstStageMask = &stage;
    legacy.commandBufferCount = 1;
    legacy.pCommandBuffers = &deferred[0];
    groupSubmit.signalSemaphoreCount = 1;
    legacy.pNext = &groupSubmit;
    CHECK(vkQueueSubmit(queue, 1, &legacy, fences[0]) == VK_SUCCESS);
    waits[0].value = 13;
    signal2.value = 14;
    command.commandBuffer = deferred[1];
    command.deviceMask = 1;
    submit2.waitSemaphoreInfoCount = 1;
    submit2.pWaitSemaphoreInfos = waits;
    submit2.commandBufferInfoCount = 1;
    submit2.pCommandBufferInfos = &command;
    CHECK(vkQueueSubmit2KHR(queue, 1, &submit2, fences[1]) == VK_SUCCESS);
    CHECK(vkGetFenceStatus(device, fences[0]) == VK_NOT_READY);
    CHECK(vkGetFenceStatus(device, fences[1]) == VK_NOT_READY);
    CHECK(vkWaitForFences(device, 2, fences, VK_FALSE, 0) == VK_TIMEOUT);
    CHECK(vkWaitForFences(device, 2, fences, VK_TRUE, UINT64_C(25000000)) == VK_TIMEOUT);
#ifdef PODISH_VK_DIRECT_PROMOTED
    CHECK(vkQueueSubmit(queue, 1, &legacy, fences[0]) != VK_SUCCESS);
    CHECK(vkResetFences(device, 1, &fences[0]) != VK_SUCCESS);
    mapped = NULL;
    CHECK(vkMapMemory(device, readback, 0, VK_WHOLE_SIZE, 0, &mapped) != VK_SUCCESS && !mapped);
    signalInfo.semaphore = timelines[0];
    signalInfo.value = 13;
    CHECK(vkSignalSemaphoreKHR(device, &signalInfo) != VK_SUCCESS); // must not overtake pending GPU signal
#endif
    struct deferred_fence_probe fenceWorker = {.wait = vkWaitForFences, .device = device, .fence = fences[1]};
    CHECK(!pthread_create(&thread, NULL, deferred_fence_worker, &fenceWorker));
    while (!__atomic_load_n(&fenceWorker.started, __ATOMIC_ACQUIRE))
        sched_yield();
    usleep(20000);
    CHECK(!__atomic_load_n(&fenceWorker.done, __ATOMIC_ACQUIRE));
#ifdef PODISH_VK_DIRECT_PROMOTED
    CHECK(signal(10, ignore_timeline_signal) != (void (*)(int))-1);
    CHECK(!pthread_kill(thread, 10));
    CHECK(!pthread_join(thread, NULL) && fenceWorker.result != VK_SUCCESS);
    CHECK(vkGetFenceStatus(device, fences[1]) == VK_NOT_READY);
    fenceWorker.started = fenceWorker.done = 0;
    CHECK(!pthread_create(&thread, NULL, deferred_fence_worker, &fenceWorker));
    while (!__atomic_load_n(&fenceWorker.started, __ATOMIC_ACQUIRE))
        sched_yield();
    usleep(20000);
    CHECK(!__atomic_load_n(&fenceWorker.done, __ATOMIC_ACQUIRE));
#endif
    signalInfo.semaphore = timelines[0];
    signalInfo.value = 12;
    CHECK(vkSignalSemaphoreKHR(device, &signalInfo) == VK_SUCCESS);
    CHECK(!pthread_join(thread, NULL) && fenceWorker.result == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    CHECK(vkDeviceWaitIdle(device) == VK_SUCCESS);
    CHECK(vkGetFenceStatus(device, fences[0]) == VK_SUCCESS);
    CHECK(vkGetFenceStatus(device, fences[1]) == VK_SUCCESS);
    CHECK(vkGetSemaphoreCounterValueKHR(device, timelines[0], &value) == VK_SUCCESS && value == 14);
    mapped = NULL;
    CHECK(vkMapMemory(device, readback, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS && mapped);
    if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange range = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = readback, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    }
    for (unsigned i = 0; i < 1024; ++i)
        CHECK(((const uint32_t*)mapped)[i] == 0xb5827da4);
    vkUnmapMemory(device, readback);
    vkDestroyFence(device, fences[0], NULL);
    vkDestroyFence(device, fences[1], NULL);
    vkFreeCommandBuffers(device, pool, 1, &deferred[0]);
    vkFreeCommandBuffers(device, pool, 1, &deferred[1]);
    legacy.pNext = &timelineSubmit;
    line("PASS: future host signal, FIFO group-chain legacy+Submit2 asynchronous native GPU fence retirement, "
         "4096-byte readback");
    // Private native fence, separately exercising queue and device idle.
    // Do not overlap externally-synchronized queue/device waits.
    legacy.commandBufferCount = 0;
    legacy.pCommandBuffers = NULL;
    for (unsigned i = 0; i < 2; ++i) {
        waitValue = 15 + 2 * i;
        signalValues[0] = waitValue + 1;
        CHECK(vkQueueSubmit(queue, 1, &legacy, VK_NULL_HANDLE) == VK_SUCCESS);
        struct deferred_idle_probe idle = {.queueWait = i == 0 ? vkQueueWaitIdle : NULL,
                                           .deviceWait = vkDeviceWaitIdle,
                                           .queue = queue,
                                           .device = device};
        CHECK(!pthread_create(&thread, NULL, deferred_idle_worker, &idle));
        while (!__atomic_load_n(&idle.started, __ATOMIC_ACQUIRE))
            sched_yield();
        usleep(20000);
        CHECK(!__atomic_load_n(&idle.done, __ATOMIC_ACQUIRE));
        signalInfo.value = waitValue;
        CHECK(vkSignalSemaphoreKHR(device, &signalInfo) == VK_SUCCESS);
        CHECK(!pthread_join(thread, NULL) && idle.result == VK_SUCCESS);
        CHECK(vkGetSemaphoreCounterValueKHR(device, timelines[0], &value) == VK_SUCCESS && value == waitValue + 1);
    }
    line("PASS: private native fence, pending queue/device idle, host signal and actual retirement");

#ifdef PODISH_VK_DIRECT_PROMOTED
    // Deliberate invalid concurrent lifetime exercise of the host bridge,
    // never forwarded to a native wait on a destroyed handle.
    worker.values[0] = 100;
    worker.timeout = UINT64_C(10000000000);
    CHECK(!start_timeline_wait(&worker, &thread));
    vkDestroySemaphore(device, timelines[0], NULL);
    CHECK(!pthread_join(thread, NULL) && worker.result != VK_SUCCESS);
    timelines[0] = VK_NULL_HANDLE;
    CHECK(signal(10, ignore_timeline_signal) != (void (*)(int))-1);
    worker.semaphores[0] = timelines[1];
    worker.values[0] = 100;
    CHECK(!start_timeline_wait(&worker, &thread));
    CHECK(!pthread_kill(thread, 10));
    CHECK(!pthread_join(thread, NULL) && worker.result != VK_SUCCESS);
    signalInfo.semaphore = timelines[1];
    signalInfo.value = 100;
    CHECK(vkSignalSemaphoreKHR(device, &signalInfo) == VK_SUCCESS);
    CHECK(vkGetSemaphoreCounterValueKHR(device, timelines[1], &value) == VK_SUCCESS && value == 100);
    line("PASS: timeline finite pending wait cancellation on semaphore destruction and guest signal, late signal safe");
#endif
    vkDestroySemaphore(device, timelines[0], NULL);
    vkDestroySemaphore(device, timelines[1], NULL);
    vkDestroySemaphore(device, binary, NULL);
#undef TL
    return 0;
}
