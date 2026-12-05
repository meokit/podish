// Invoked inside each data-plane lifetime, including four native SMP workers.
_Static_assert(sizeof(VkFenceCreateInfo) == 24, "LP64 fence");
_Static_assert(sizeof(VkSemaphoreCreateInfo) == 24, "LP64 semaphore");
_Static_assert(sizeof(VkEventCreateInfo) == 24, "LP64 event");
_Static_assert(sizeof(VkQueryPoolCreateInfo) == 32, "LP64 query pool");
_Static_assert(offsetof(VkSubmitInfo, pSignalSemaphores) == 64, "LP64 submit signal");

#ifdef PODISH_VK_SMP
extern int pthread_create(long*, const void*, void* (*)(void*), void*);
extern int pthread_join(long, void**);
extern int sched_yield(void);

struct sync_worker {
    PFN_vkGetDeviceProcAddr get;
    VkDevice device;
    int* ready;
};
static int run_shared_sync(struct sync_worker* w) {
    VkDevice device = w->device;
    PFN_vkGetDeviceProcAddr deviceGet = w->get;
    LOAD(vkCreateFence);
    LOAD(vkDestroyFence);
    LOAD(vkGetFenceStatus);
    LOAD(vkResetFences);
    LOAD(vkCreateEvent);
    LOAD(vkDestroyEvent);
    LOAD(vkGetEventStatus);
    LOAD(vkSetEvent);
    LOAD(vkResetEvent);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    __atomic_fetch_add(w->ready, 1, __ATOMIC_SEQ_CST);
    while (__atomic_load_n(w->ready, __ATOMIC_SEQ_CST) != 4)
        sched_yield();
    for (int i = 0; i < 8; ++i) {
        VkFenceCreateInfo fi = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO, .flags = VK_FENCE_CREATE_SIGNALED_BIT};
        VkEventCreateInfo ei = {.sType = VK_STRUCTURE_TYPE_EVENT_CREATE_INFO};
        VkSemaphoreCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO};
        VkFence f = 0;
        VkEvent e = 0;
        VkSemaphore s = 0;
        CHECK(vkCreateFence(device, &fi, NULL, &f) == VK_SUCCESS);
        CHECK(vkCreateSemaphore(device, &si, NULL, &s) == VK_SUCCESS);
        CHECK(vkCreateEvent(device, &ei, NULL, &e) == VK_SUCCESS);
        CHECK(vkSetEvent(device, e) == VK_SUCCESS);
        CHECK(vkGetEventStatus(device, e) == VK_EVENT_SET);
        CHECK(vkResetEvent(device, e) == VK_SUCCESS);
        CHECK(vkGetEventStatus(device, e) == VK_EVENT_RESET);
        CHECK(vkGetFenceStatus(device, f) == VK_SUCCESS);
        CHECK(vkResetFences(device, 1, &f) == VK_SUCCESS);
        CHECK(vkGetFenceStatus(device, f) == VK_NOT_READY);
        vkDestroyFence(device, f, NULL);
        vkDestroyEvent(device, e, NULL);
        vkDestroySemaphore(device, s, NULL);
        CHECK(vkGetFenceStatus(device, f) < 0);
    }
    return 0;
}
static void* shared_sync_worker(void* arg) {
    return (void*)(uintptr_t)run_shared_sync(arg);
}
static int run_shared_sync_threads(PFN_vkGetDeviceProcAddr get, VkDevice device) {
    int ready = 0;
    long threads[4];
    struct sync_worker workers[4];
    for (int i = 0; i < 4; ++i) {
        workers[i] = (struct sync_worker){get, device, &ready};
        CHECK(pthread_create(&threads[i], NULL, shared_sync_worker, &workers[i]) == 0);
    }
    for (int i = 0; i < 4; ++i) {
        void* result = (void*)1;
        CHECK(pthread_join(threads[i], &result) == 0 && !result);
    }
    line("PASS: 32 shared-device concurrent sync object lifetimes (4 SMP threads)");
    return 0;
}
#endif

static int run_sync(PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkDevice otherDevice, VkQueue queue,
                    VkCommandBuffer command, VkBuffer destination, unsigned char* readback,
                    VkMappedMemoryRange destRange, int coherent, uint32_t timestampBits, unsigned seed) {
    int abandon = seed == 4;
#ifdef PODISH_VK_SMP
    if (seed == 0)
        CHECK(run_shared_sync_threads(deviceGet, device) == 0);
#endif
    LOAD(vkCreateFence);
    LOAD(vkDestroyFence);
    LOAD(vkGetFenceStatus);
    LOAD(vkWaitForFences);
    LOAD(vkResetFences);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    LOAD(vkCreateEvent);
    LOAD(vkDestroyEvent);
    LOAD(vkGetEventStatus);
    LOAD(vkSetEvent);
    LOAD(vkResetEvent);
    LOAD(vkCreateQueryPool);
    LOAD(vkDestroyQueryPool);
    LOAD(vkGetQueryPoolResults);
    LOAD(vkCmdResetQueryPool);
    LOAD(vkCmdWriteTimestamp);
    LOAD(vkCmdCopyQueryPoolResults);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkResetCommandBuffer);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdFillBuffer);
    LOAD(vkQueueSubmit);
    VkFenceCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO, .flags = VK_FENCE_CREATE_SIGNALED_BIT};
    VkFence fences[2] = {0};
    CHECK(vkCreateFence(device, &fci, NULL, (VkFence*)(uintptr_t)1) != VK_SUCCESS);
    CHECK(vkCreateFence(device, &fci, NULL, &fences[0]) == VK_SUCCESS && fences[0]);
    fci.flags = 0;
    CHECK(vkCreateFence(device, &fci, NULL, &fences[1]) == VK_SUCCESS && fences[1]);
    CHECK(vkGetFenceStatus(device, fences[0]) == VK_SUCCESS);
    CHECK(vkGetFenceStatus(device, fences[1]) == VK_NOT_READY);
    CHECK(vkWaitForFences(device, 2, fences, VK_FALSE, UINT64_MAX) == VK_SUCCESS);
    CHECK(vkWaitForFences(device, 2, fences, VK_TRUE, 0) == VK_TIMEOUT);
    CHECK(vkWaitForFences(device, 2, fences, VK_TRUE, 1000000) == VK_TIMEOUT);
    CHECK(vkWaitForFences(device, 2, fences, VK_TRUE, UINT64_MAX) != VK_SUCCESS);
    CHECK(vkResetFences(device, 1, fences) == VK_SUCCESS);
    CHECK(vkGetFenceStatus(device, fences[0]) == VK_NOT_READY);
    if (otherDevice)
        CHECK(vkGetFenceStatus(otherDevice, fences[0]) < 0);
    VkFence duplicate[2] = {fences[0], fences[0]};
    CHECK(vkResetFences(device, 2, duplicate) < 0);
    CHECK(vkResetFences(device, 1, (VkFence*)(uintptr_t)1) < 0);
    VkSemaphoreCreateInfo sci = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO};
    VkSemaphore semaphore = 0;
    CHECK(vkCreateSemaphore(device, &sci, NULL, &semaphore) == VK_SUCCESS && semaphore);
    CHECK(vkGetFenceStatus(device, (VkFence)semaphore) < 0);
    vkDestroyFence(device, (VkFence)semaphore, NULL);
    VkEventCreateInfo eci = {.sType = VK_STRUCTURE_TYPE_EVENT_CREATE_INFO};
    VkEvent event = 0;
    CHECK(vkCreateEvent(device, &eci, NULL, &event) == VK_SUCCESS && event);
    CHECK(vkGetEventStatus(device, event) == VK_EVENT_RESET);
    CHECK(vkSetEvent(device, event) == VK_SUCCESS);
    CHECK(vkGetEventStatus(device, event) == VK_EVENT_SET);
    CHECK(vkResetEvent(device, event) == VK_SUCCESS);
    CHECK(vkGetEventStatus(device, event) == VK_EVENT_RESET);

    VkQueryPoolCreateInfo qci = {
        .sType = VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO, .queryType = VK_QUERY_TYPE_TIMESTAMP, .queryCount = 2};
    VkQueryPool queries = 0;
    if (timestampBits) {
        CHECK(vkCreateQueryPool(device, &qci, NULL, &queries) == VK_SUCCESS && queries);
    } else {
        CHECK(vkCreateQueryPool(device, &qci, NULL, &queries) == VK_ERROR_FEATURE_NOT_PRESENT);
        line("SKIP: selected queue has no timestamp support");
    }
    qci.queryType = VK_QUERY_TYPE_PIPELINE_STATISTICS;
    VkQueryPool unsupported = 0;
    CHECK(vkCreateQueryPool(device, &qci, NULL, &unsupported) == VK_ERROR_FEATURE_NOT_PRESENT);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    if (queries) {
        vkCmdResetQueryPool(command, queries, 0, 2);
        vkCmdWriteTimestamp(command, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, queries, 0);
    }
    vkCmdFillBuffer(command, destination, 0, Bytes, 0xabcdef12);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    VkPipelineStageFlags stage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                           .waitSemaphoreCount = 1,
                           .pWaitSemaphores = &semaphore,
                           .pWaitDstStageMask = &stage,
                           .commandBufferCount = 1,
                           .pCommandBuffers = &command};
    CHECK(vkQueueSubmit(queue, 1, &submit, fences[0]) < 0); // no earlier signal
    submit.waitSemaphoreCount = 0;
    submit.signalSemaphoreCount = 1;
    submit.pSignalSemaphores = &semaphore;
    CHECK(vkQueueSubmit(queue, 1, &submit, fences[0]) == VK_SUCCESS);
    CHECK(vkGetFenceStatus(device, fences[0]) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, fences[1]) < 0); // duplicate binary signal
    CHECK(vkQueueSubmit(queue, 1, &submit, fences[0]) < 0); // signaled fence
    if (queries) {
        uint64_t results[6] = {0, 0, 0x11223344, 0, 0, 0x11223344};
        VkQueryResultFlags flags = VK_QUERY_RESULT_64_BIT | VK_QUERY_RESULT_WITH_AVAILABILITY_BIT;
        CHECK(vkGetQueryPoolResults(device, queries, 0, 2, sizeof(results), results, 24, flags) == VK_NOT_READY);
        CHECK(results[1] == 1 && results[4] == 0 && results[2] == 0x11223344 && results[5] == 0x11223344);
        CHECK(vkGetQueryPoolResults(device, queries, 0, 2, 8, results, 24, flags) < 0);
        CHECK(vkGetQueryPoolResults(device, queries, 0, 2, sizeof(results), results, 24,
                                    flags | VK_QUERY_RESULT_WAIT_BIT) < 0);
        CHECK(vkGetQueryPoolResults(device, queries, 0, 1, 16, results, 16, flags | VK_QUERY_RESULT_WAIT_BIT) ==
                  VK_SUCCESS &&
              results[1] == 1);
    }
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(command, destination, 0, Bytes, 0x17283940);
    if (queries)
        vkCmdWriteTimestamp(command, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, queries, 1);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    submit.waitSemaphoreCount = 1;
    submit.signalSemaphoreCount = 0;
    CHECK(vkQueueSubmit(queue, 1, &submit, fences[1]) == VK_SUCCESS);
    CHECK(vkWaitForFences(device, 2, fences, VK_TRUE, UINT64_MAX) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) < 0); // semaphore consumed
    if (queries) {
        uint64_t results[4] = {0};
        CHECK(vkGetQueryPoolResults(device, queries, 0, 2, sizeof(results), results, 16,
                                    VK_QUERY_RESULT_64_BIT | VK_QUERY_RESULT_WITH_AVAILABILITY_BIT |
                                        VK_QUERY_RESULT_WAIT_BIT) == VK_SUCCESS &&
              results[1] == 1 && results[3] == 1);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdCopyQueryPoolResults(command, queries, 0, 2, destination, 64, 24,
                                  VK_QUERY_RESULT_64_BIT | VK_QUERY_RESULT_WITH_AVAILABILITY_BIT);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        submit.waitSemaphoreCount = 0;
        submit.signalSemaphoreCount = 0;
        CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
        if (!coherent)
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &destRange) == VK_SUCCESS);
        uint64_t* rows = (uint64_t*)(readback + 64);
        CHECK(rows[0] == results[0] && rows[1] == 1 && rows[2] == UINT64_C(0x1728394017283940) &&
              rows[3] == results[2] && rows[4] == 1 && rows[5] == UINT64_C(0x1728394017283940));
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdFillBuffer(command, destination, 0, Bytes, 0x17283940);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
        line("PASS: actual native timestamp GPU query-copy and strided readback");
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdWriteTimestamp(command, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, queries, 1);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        submit.waitSemaphoreCount = 0;
        CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) < 0); // query not reset
        // Re-record a valid query stream to test destruction invalidation.
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdResetQueryPool(command, queries, 0, 2);
        vkCmdWriteTimestamp(command, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, queries, 1);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        line("PASS: real GPU timestamp reset/write/availability/stride and blocking-wait rejection");
        if (!abandon) {
            vkDestroyQueryPool(device, queries, NULL); // invalidates executable recording
            vkDestroyQueryPool(device, queries, NULL);
            CHECK(vkGetQueryPoolResults(device, queries, 0, 1, 16, results, 16, VK_QUERY_RESULT_64_BIT) < 0);
            submit.waitSemaphoreCount = 0;
            CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) < 0);
        }
    }
    if (!abandon) {
        vkDestroyEvent(device, event, NULL);
        vkDestroyEvent(device, event, NULL);
        CHECK(vkGetEventStatus(device, event) < 0);
        vkDestroySemaphore(device, semaphore, NULL);
        vkDestroySemaphore(device, semaphore, NULL);
        vkDestroyFence(device, fences[0], NULL);
        vkDestroyFence(device, fences[0], NULL);
        vkDestroyFence(device, fences[1], NULL);
        CHECK(vkGetFenceStatus(device, fences[0]) < 0);
    }
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    line("PASS: native fences, binary semaphore signal/consume and host event status");
    return 0;
}
