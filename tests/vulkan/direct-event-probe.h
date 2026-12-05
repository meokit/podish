// Actual native GPU set/reset/wait; the 11-argument wait crosses the long
// guest ioctl frame. The bridge rejects unsatisfied waits before native submit.
static int run_gpu_events(PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkDevice otherDevice, VkQueue queue,
                          VkCommandBuffer command, VkBuffer gpu, VkBuffer source, VkBuffer destination,
                          unsigned char* src, unsigned char* dst, VkMappedMemoryRange srcRange,
                          VkMappedMemoryRange dstRange, int srcCoherent, int dstCoherent, unsigned seed) {
    LOAD(vkCreateEvent);
    LOAD(vkDestroyEvent);
    LOAD(vkGetEventStatus);
    LOAD(vkSetEvent);
    LOAD(vkResetEvent);
    LOAD(vkCmdSetEvent);
    LOAD(vkCmdResetEvent);
    LOAD(vkCmdWaitEvents);
    LOAD(vkCmdFillBuffer);
    LOAD(vkCmdCopyBuffer);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkFlushMappedMemoryRanges);
    LOAD(vkInvalidateMappedMemoryRanges);
    VkEventCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_EVENT_CREATE_INFO};
    VkEvent events[2] = {0};
    CHECK(vkCreateEvent(device, &ci, NULL, &events[0]) == VK_SUCCESS);
    CHECK(vkCreateEvent(device, &ci, NULL, &events[1]) == VK_SUCCESS);
    VkMemoryBarrier mem = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                           .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                           .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdWaitEvents(command, 1, events, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 1, &mem, 0,
                    NULL, 0, NULL);
    vkCmdSetEvent(command, events[0], VK_PIPELINE_STAGE_TRANSFER_BIT); // future signal cannot satisfy wait
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS);
    CHECK(vkGetEventStatus(device, events[0]) == VK_EVENT_RESET);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdWaitEvents(command, 1, events, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 1,
                    (VkMemoryBarrier*)(uintptr_t)1, 0, NULL, 0, NULL);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdWaitEvents(command, 1, events, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, NULL, 0,
                    NULL, 1, (VkImageMemoryBarrier*)(uintptr_t)1); // long frame tail
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    if (otherDevice) {
        VkEvent foreign = 0;
        CHECK(vkCreateEvent(otherDevice, &ci, NULL, &foreign) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdWaitEvents(command, 1, &foreign, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 1, &mem,
                        0, NULL, 0, NULL);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        vkDestroyEvent(otherDevice, foreign, NULL);
    }
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdSetEvent(command, events[0], VK_PIPELINE_STAGE_TRANSFER_BIT);
    vkCmdResetEvent(command, events[0], VK_PIPELINE_STAGE_TRANSFER_BIT);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS); // unsupported two state transitions in one command
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    VkBufferCopy copy = {.size = Bytes};
    uint32_t pattern = 0x26ac5e71u ^ seed;
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(command, gpu, 0, Bytes, pattern);
    vkCmdSetEvent(command, events[0], VK_PIPELINE_STAGE_TRANSFER_BIT);
    vkCmdSetEvent(command, events[1], VK_PIPELINE_STAGE_TRANSFER_BIT);
    vkCmdWaitEvents(command, 2, events, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 1, &mem, 0,
                    NULL, 0, NULL);
    vkCmdCopyBuffer(command, gpu, destination, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    CHECK(vkGetEventStatus(device, events[0]) == VK_EVENT_SET);
    CHECK(vkGetEventStatus(device, events[1]) == VK_EVENT_SET);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdResetEvent(command, events[0], VK_PIPELINE_STAGE_TRANSFER_BIT);
    vkCmdResetEvent(command, events[1], VK_PIPELINE_STAGE_TRANSFER_BIT);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    CHECK(vkGetEventStatus(device, events[0]) == VK_EVENT_RESET);
    CHECK(vkGetEventStatus(device, events[1]) == VK_EVENT_RESET);
    if (!dstCoherent)
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &dstRange) == VK_SUCCESS);
    for (unsigned i = 0; i < Bytes / 4; ++i)
        CHECK(((uint32_t*)dst)[i] == pattern);

    // A completed earlier native GPU signal can also satisfy a later wait.
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(command, gpu, 0, Bytes, ~pattern);
    vkCmdSetEvent(command, events[0], VK_PIPELINE_STAGE_TRANSFER_BIT);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    CHECK(vkGetEventStatus(device, events[0]) == VK_EVENT_SET);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdWaitEvents(command, 1, events, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 1, &mem, 0,
                    NULL, 0, NULL);
    vkCmdCopyBuffer(command, gpu, destination, 1, &copy);
    vkCmdResetEvent(command, events[0], VK_PIPELINE_STAGE_TRANSFER_BIT);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    if (!dstCoherent)
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &dstRange) == VK_SUCCESS);
    for (unsigned i = 0; i < Bytes / 4; ++i)
        CHECK(((uint32_t*)dst)[i] == ~pattern);
    CHECK(vkGetEventStatus(device, events[0]) == VK_EVENT_RESET);

    // Host signal with a real CPU-to-GPU staging copy. A reset after
    // recording but before submit must reject, not deadlock the queue.
    for (unsigned i = 0; i < Bytes / 4; ++i)
        ((uint32_t*)src)[i] = 0x4f180000u + i;
    if (!srcCoherent)
        CHECK(vkFlushMappedMemoryRanges(device, 1, &srcRange) == VK_SUCCESS);
    CHECK(vkSetEvent(device, events[0]) == VK_SUCCESS);
    mem.srcAccessMask = VK_ACCESS_HOST_WRITE_BIT;
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdWaitEvents(command, 1, events, VK_PIPELINE_STAGE_HOST_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 1, &mem, 0, NULL, 0,
                    NULL);
    vkCmdCopyBuffer(command, source, destination, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkResetEvent(device, events[0]) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkSetEvent(device, events[0]) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdWaitEvents(command, 1, events, VK_PIPELINE_STAGE_HOST_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 1, &mem, 0, NULL, 0,
                    NULL);
    vkCmdCopyBuffer(command, source, destination, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    if (!dstCoherent)
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &dstRange) == VK_SUCCESS);
    for (unsigned i = 0; i < Bytes / 4; ++i)
        CHECK(((uint32_t*)dst)[i] == 0x4f180000u + i);
    if (seed != 4) {
        vkDestroyEvent(device, events[0], NULL);
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS);
        vkDestroyEvent(device, events[0], NULL);
        vkDestroyEvent(device, events[1], NULL);
    }
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    line("PASS: real GPU set/reset/wait events, long ioctl frame, host/earlier signals and 4096-byte readback");
    return 0;
}
