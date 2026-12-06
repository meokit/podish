// Real synchronization2 feature requested by the caller. All six commands
// exercised with the actual queue, event, timestamp, binary semaphore and
// mapped buffer. No mock counters or semaphore readiness.
static int sync2_probe(void* loader, VkDevice device, VkQueue queue, VkCommandPool pool, VkBuffer buffers[2],
                       VkDeviceMemory memory, VkMemoryPropertyFlags flags) {
    LOAD(vkGetDeviceProcAddr);
#define S2(name)                                                                                                       \
    PFN_##name name = (PFN_##name)vkGetDeviceProcAddr(device, #name);                                                  \
    CHECK(name)
    S2(vkCmdPipelineBarrier2KHR);
    S2(vkCmdSetEvent2KHR);
    S2(vkCmdResetEvent2KHR);
    S2(vkCmdWaitEvents2KHR);
    S2(vkCmdWriteTimestamp2KHR);
    S2(vkQueueSubmit2KHR);
    LOAD(vkCreateFence);
    LOAD(vkWaitForFences);
    LOAD(vkDestroyFence);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    LOAD(vkCreateEvent);
    LOAD(vkDestroyEvent);
    LOAD(vkGetEventStatus);
    LOAD(vkSetEvent);
    LOAD(vkCreateQueryPool);
    LOAD(vkDestroyQueryPool);
    LOAD(vkGetQueryPoolResults);
    LOAD(vkCmdResetQueryPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdFillBuffer);
    LOAD(vkCmdCopyBuffer);
    LOAD(vkQueueWaitIdle);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    VkSemaphore semaphore = VK_NULL_HANDLE;
    VkSemaphoreCreateInfo semInfo = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO};
    CHECK(vkCreateSemaphore(device, &semInfo, NULL, &semaphore) == VK_SUCCESS);
    VkEvent event = VK_NULL_HANDLE, host = VK_NULL_HANDLE;
    VkEventCreateInfo eventInfo = {.sType = VK_STRUCTURE_TYPE_EVENT_CREATE_INFO};
    CHECK(vkCreateEvent(device, &eventInfo, NULL, &event) == VK_SUCCESS);
    CHECK(vkCreateEvent(device, &eventInfo, NULL, &host) == VK_SUCCESS);
    CHECK(vkSetEvent(device, host) == VK_SUCCESS);
    VkQueryPool query = VK_NULL_HANDLE;
    VkQueryPoolCreateInfo qi = {
        .sType = VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO, .queryType = VK_QUERY_TYPE_TIMESTAMP, .queryCount = 1};
    CHECK(vkCreateQueryPool(device, &qi, NULL, &query) == VK_SUCCESS);
    VkCommandBuffer cmd = NULL;
    VkCommandBufferAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                      .commandPool = pool,
                                      .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                      .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(cmd, buffers[0], 0, 4096, 0x7abc1234);
    VkMemoryBarrier2 setBarrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER_2,
                                   .srcStageMask = VK_PIPELINE_STAGE_2_CLEAR_BIT,
                                   .srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                   .dstStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                                   .dstAccessMask = VK_ACCESS_2_TRANSFER_READ_BIT};
    VkDependencyInfo dep = {
        .sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO, .memoryBarrierCount = 1, .pMemoryBarriers = &setBarrier};
    vkCmdSetEvent2KHR(cmd, event, &dep);
    VkMemoryBarrier2 hostBarrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER_2,
                                    .srcStageMask = VK_PIPELINE_STAGE_2_HOST_BIT,
                                    .srcAccessMask = VK_ACCESS_2_HOST_WRITE_BIT,
                                    .dstStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                                    .dstAccessMask = VK_ACCESS_2_TRANSFER_READ_BIT};
    VkDependencyInfo deps[2] = {dep, dep};
    deps[1].pMemoryBarriers = &hostBarrier;
    VkEvent events[2] = {event, host};
    vkCmdWaitEvents2KHR(cmd, 2, events, deps);
    VkBufferMemoryBarrier2 bufferBarrier = {.sType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2,
                                            .srcStageMask = VK_PIPELINE_STAGE_2_CLEAR_BIT,
                                            .srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                            .dstStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                                            .dstAccessMask = VK_ACCESS_2_TRANSFER_READ_BIT,
                                            .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                            .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                            .buffer = buffers[0],
                                            .size = VK_WHOLE_SIZE};
    VkDependencyInfo bufferDep = {.sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                                  .dependencyFlags = VK_DEPENDENCY_DEVICE_GROUP_BIT,
                                  .bufferMemoryBarrierCount = 1,
                                  .pBufferMemoryBarriers = &bufferBarrier};
    vkCmdPipelineBarrier2KHR(cmd, &bufferDep);
    vkCmdResetQueryPool(cmd, query, 0, 1);
    vkCmdWriteTimestamp2KHR(cmd, VK_PIPELINE_STAGE_2_COPY_BIT, query, 0);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkCommandBufferSubmitInfo command = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO, .commandBuffer = cmd, .deviceMask = 1};
    VkSemaphoreSubmitInfo signal = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                                    .semaphore = semaphore,
                                    .stageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT};
    VkSubmitInfo2 submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2,
                            .commandBufferInfoCount = 1,
                            .pCommandBufferInfos = &command,
                            .signalSemaphoreInfoCount = 1,
                            .pSignalSemaphoreInfos = &signal};
#ifdef PODISH_VK_DIRECT_PROMOTED
    VkSubmitInfo2 future = submit;
    future.signalSemaphoreInfoCount = 0;
    future.pSignalSemaphoreInfos = NULL;
    future.waitSemaphoreInfoCount = 1;
    future.pWaitSemaphoreInfos = &signal;
    CHECK(vkQueueSubmit2KHR(queue, 1, &future, VK_NULL_HANDLE) != VK_SUCCESS);
#endif
    CHECK(vkQueueSubmit2KHR(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    CHECK(vkGetEventStatus(device, event) == VK_EVENT_SET);
    uint64_t timestamp[2] = {0};
    CHECK(vkGetQueryPoolResults(device, query, 0, 1, sizeof(timestamp), timestamp, sizeof(timestamp),
                                VK_QUERY_RESULT_64_BIT | VK_QUERY_RESULT_WITH_AVAILABILITY_BIT) == VK_SUCCESS &&
          timestamp[1] == 1);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    vkCmdResetEvent2KHR(cmd, event, VK_PIPELINE_STAGE_2_COPY_BIT);
    VkBufferCopy region = {.size = 4096};
    vkCmdCopyBuffer(cmd, buffers[0], buffers[1], 1, &region);
    VkMemoryBarrier2 memoryBarrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER_2,
                                      .srcStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                                      .srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                      .dstStageMask = VK_PIPELINE_STAGE_2_HOST_BIT,
                                      .dstAccessMask = VK_ACCESS_2_HOST_READ_BIT};
    dep.pMemoryBarriers = &memoryBarrier;
    vkCmdPipelineBarrier2KHR(cmd, &dep);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    command.commandBuffer = cmd;
    submit.signalSemaphoreInfoCount = 0;
    submit.pSignalSemaphoreInfos = NULL;
    signal.stageMask = VK_PIPELINE_STAGE_2_COPY_BIT;
    submit.waitSemaphoreInfoCount = 1;
    submit.pWaitSemaphoreInfos = &signal;
    VkFenceCreateInfo fenceInfo = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fence = VK_NULL_HANDLE;
    CHECK(vkCreateFence(device, &fenceInfo, NULL, &fence) == VK_SUCCESS);
    CHECK(vkQueueSubmit2KHR(queue, 1, &submit, fence) == VK_SUCCESS);
    CHECK(vkWaitForFences(device, 1, &fence, VK_TRUE, UINT64_MAX) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    CHECK(vkGetEventStatus(device, event) == VK_EVENT_RESET);
    vkDestroyFence(device, fence, NULL);
    void* mapped = NULL;
    CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS && mapped);
    if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange range = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    }
    for (unsigned i = 0; i < 1024; ++i)
        CHECK(((const uint32_t*)mapped)[i] == 0x7abc1234);
    vkUnmapMemory(device, memory);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
#ifdef PODISH_VK_DIRECT_PROMOTED
    // Unsupported high stage bits cannot disappear via a 32-bit cast.
    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    memoryBarrier.srcStageMask = UINT64_C(1) << 63;
    vkCmdPipelineBarrier2KHR(cmd, &dep);
    CHECK(vkEndCommandBuffer(cmd) != VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    // Set/wait GPU dependency mismatch is rejected before recording wait.
    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    deps[0].pMemoryBarriers = &setBarrier;
    vkCmdSetEvent2KHR(cmd, event, &deps[0]);
    VkMemoryBarrier2 mismatch = setBarrier;
    mismatch.dstAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT;
    deps[0].pMemoryBarriers = &mismatch;
    vkCmdWaitEvents2KHR(cmd, 1, &event, deps);
    CHECK(vkEndCommandBuffer(cmd) != VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    // An unsignaled event may be recorded, but never submitted under the
    // synchronous owner gate waiting for a future guest signal.
    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    deps[0].pMemoryBarriers = &setBarrier;
    vkCmdWaitEvents2KHR(cmd, 1, &event, deps);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    command.commandBuffer = cmd;
    submit.waitSemaphoreInfoCount = 0;
    submit.pWaitSemaphoreInfos = NULL;
    CHECK(vkQueueSubmit2KHR(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    line("PASS: sync2 rejects unknown high stage, mismatched event dependency and unsatisfied event/sem waits");
#endif
    vkDestroyQueryPool(device, query, NULL);
    vkDestroyEvent(device, host, NULL);
    vkDestroyEvent(device, event, NULL);
    vkDestroySemaphore(device, semaphore, NULL);
    line("PASS: native synchronization2 high-bit barrier/event/timestamp/submit2 and semaphore-ordered 4096-byte GPU "
         "readback");
#undef S2
    return 0;
}
