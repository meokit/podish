// Actual native buffer/FIFO retirement and unrelated resource management.
// Both direct and stock loader personalities execute this legal GPU path.
static int pending_resources_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                                   VkCommandPool pool, VkBuffer buffers[2], VkDeviceMemory allocations[2],
                                   VkMemoryPropertyFlags flags[2]) {
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkCreateBuffer);
    LOAD(vkDestroyBuffer);
    LOAD(vkGetBufferMemoryRequirements);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkBindBufferMemory);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkCreateCommandPool);
    LOAD(vkDestroyCommandPool);
    LOAD(vkResetCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdFillBuffer);
    LOAD(vkCmdUpdateBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCreateFence);
    LOAD(vkResetFences);
    LOAD(vkDestroyFence);
    LOAD(vkGetFenceStatus);
    LOAD(vkWaitForFences);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    LOAD(vkQueueSubmit);
    PFN_vkSignalSemaphoreKHR signalHost = (PFN_vkSignalSemaphoreKHR)vkGetDeviceProcAddr(device, "vkSignalSemaphoreKHR");
    PFN_vkCmdCopyBuffer2KHR copy2 = (PFN_vkCmdCopyBuffer2KHR)vkGetDeviceProcAddr(device, "vkCmdCopyBuffer2KHR");
    PFN_vkCmdPipelineBarrier2KHR barrier2 =
        (PFN_vkCmdPipelineBarrier2KHR)vkGetDeviceProcAddr(device, "vkCmdPipelineBarrier2KHR");
    CHECK(signalHost && copy2 && barrier2);

    VkSemaphoreTypeCreateInfo st = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                    .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE};
    VkSemaphoreCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &st};
    VkSemaphore timeline;
    CHECK(vkCreateSemaphore(device, &si, NULL, &timeline) == VK_SUCCESS);
    VkFenceCreateInfo fi = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fences[2];
    CHECK(vkCreateFence(device, &fi, NULL, &fences[0]) == VK_SUCCESS);
    VkCommandBuffer first;
    VkCommandBufferAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkAllocateCommandBuffers(device, &ai, &first) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(first, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(first, buffers[0], 0, 4096, 0xc2e39b57);
    CHECK(vkEndCommandBuffer(first) == VK_SUCCESS);
    uint64_t wait = 1, signalValue = 2;
    VkTimelineSemaphoreSubmitInfo ti = {.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                                        .waitSemaphoreValueCount = 1,
                                        .pWaitSemaphoreValues = &wait,
                                        .signalSemaphoreValueCount = 1,
                                        .pSignalSemaphoreValues = &signalValue};
    VkPipelineStageFlags stage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                           .pNext = &ti,
                           .waitSemaphoreCount = 1,
                           .pWaitSemaphores = &timeline,
                           .pWaitDstStageMask = &stage,
                           .signalSemaphoreCount = 1,
                           .pSignalSemaphores = &timeline,
                           .commandBufferCount = 1,
                           .pCommandBuffers = &first};
    CHECK(vkQueueSubmit(queue, 1, &submit, fences[0]) == VK_SUCCESS);
    CHECK(vkGetFenceStatus(device, fences[0]) == VK_NOT_READY);

    // While the first command is reserved, create, bind and map an
    // unrelated allocation, allocate a separate pool and record actual
    // transfer commands. None requires waiting for the first future value.
    VkBuffer scratch;
    VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                             .size = 4096,
                             .usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    CHECK(vkCreateBuffer(device, &bi, NULL, &scratch) == VK_SUCCESS);
    VkMemoryRequirements req;
    vkGetBufferMemoryRequirements(device, scratch, &req);
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    uint32_t type = 0;
    while (type < mp.memoryTypeCount && (!(req.memoryTypeBits & (1u << type)) ||
                                         !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
        type++;
    CHECK(type < mp.memoryTypeCount);
    VkMemoryAllocateInfo mi = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    VkDeviceMemory scratchMemory;
    CHECK(vkAllocateMemory(device, &mi, NULL, &scratchMemory) == VK_SUCCESS);
    CHECK(vkBindBufferMemory(device, scratch, scratchMemory, 0) == VK_SUCCESS);
    // Barrier-only object, not referenced by any transfer range.
    VkBuffer barrierOnly;
    VkDeviceMemory barrierOnlyMemory;
    CHECK(vkCreateBuffer(device, &bi, NULL, &barrierOnly) == VK_SUCCESS);
    CHECK(vkAllocateMemory(device, &mi, NULL, &barrierOnlyMemory) == VK_SUCCESS);
    CHECK(vkBindBufferMemory(device, barrierOnly, barrierOnlyMemory, 0) == VK_SUCCESS);
    void* mapped = NULL;
    CHECK(vkMapMemory(device, scratchMemory, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS && mapped);
    vkUnmapMemory(device, scratchMemory);
    VkFence unrelated;
    CHECK(vkCreateFence(device, &fi, NULL, &unrelated) == VK_SUCCESS);
    CHECK(vkResetFences(device, 1, &unrelated) == VK_SUCCESS);
    vkDestroyFence(device, unrelated, NULL);
    VkSemaphore temporary;
    CHECK(vkCreateSemaphore(device, &si, NULL, &temporary) == VK_SUCCESS);
    vkDestroySemaphore(device, temporary, NULL);

    // Explicit legacy and synchronization2 *buffer* barriers are both
    // translated with real native buffer handles and tracked range refs.
    VkCommandPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                                  .flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT};
    VkCommandPool otherPool;
    CHECK(vkCreateCommandPool(device, &pi, NULL, &otherPool) == VK_SUCCESS);
    VkCommandBuffer second;
    ai.commandPool = otherPool;
    CHECK(vkAllocateCommandBuffers(device, &ai, &second) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(second, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(second, scratch, 0, 4096, 0x8af012c3);
    VkBufferMemoryBarrier legacy = {.sType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                                    .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                    .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                    .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .buffer = scratch,
                                    .size = VK_WHOLE_SIZE};
    VkBufferMemoryBarrier bothBarriers[2] = {legacy, legacy};
    bothBarriers[1].buffer = barrierOnly;
    vkCmdPipelineBarrier(second, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 2,
                         bothBarriers, 0, NULL);
    uint32_t firstWord = 0x31415926;
    vkCmdUpdateBuffer(second, scratch, 0, sizeof(firstWord), &firstWord);
    VkBufferMemoryBarrier2 b2 = {.sType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2,
                                 .srcStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                                 .srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                 .dstStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                                 .dstAccessMask = VK_ACCESS_2_TRANSFER_READ_BIT,
                                 .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                 .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                 .buffer = scratch,
                                 .size = VK_WHOLE_SIZE};
    VkDependencyInfo di = {
        .sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO, .bufferMemoryBarrierCount = 1, .pBufferMemoryBarriers = &b2};
    barrier2(second, &di);
    VkBufferCopy2 region = {.sType = VK_STRUCTURE_TYPE_BUFFER_COPY_2, .size = 4096};
    VkCopyBufferInfo2 ci = {.sType = VK_STRUCTURE_TYPE_COPY_BUFFER_INFO_2,
                            .srcBuffer = scratch,
                            .dstBuffer = buffers[1],
                            .regionCount = 1,
                            .pRegions = &region};
    copy2(second, &ci);
    CHECK(vkEndCommandBuffer(second) == VK_SUCCESS);
    CHECK(vkCreateFence(device, &fi, NULL, &fences[1]) == VK_SUCCESS);
    wait = 3;
    signalValue = 4;
    submit.pCommandBuffers = &second;
    CHECK(vkQueueSubmit(queue, 1, &submit, fences[1]) == VK_SUCCESS);
#ifdef PODISH_VK_DIRECT_PROMOTED
    CHECK(vkResetCommandPool(device, otherPool, 0) != VK_SUCCESS);
    mapped = NULL;
    CHECK(vkMapMemory(device, scratchMemory, 0, VK_WHOLE_SIZE, 0, &mapped) != VK_SUCCESS);
    CHECK(vkMapMemory(device, barrierOnlyMemory, 0, VK_WHOLE_SIZE, 0, &mapped) != VK_SUCCESS);
#endif
    VkSemaphoreSignalInfo signalInfo = {
        .sType = VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO, .semaphore = timeline, .value = 1};
    CHECK(signalHost(device, &signalInfo) == VK_SUCCESS);
    CHECK(vkWaitForFences(device, 1, &fences[0], VK_TRUE, UINT64_MAX) == VK_SUCCESS);
    CHECK(vkGetFenceStatus(device, fences[1]) == VK_NOT_READY);
    // First refs are released at their *own* native fence, not when the
    // entire FIFO drains. Map its completed allocation and keep that map
    // active while the unrelated second command actually runs.
    mapped = NULL;
    CHECK(vkMapMemory(device, allocations[0], 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS && mapped);
    if (!(flags[0] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange range = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = allocations[0], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    }
    for (unsigned i = 0; i < 1024; i++)
        CHECK(((uint32_t*)mapped)[i] == 0xc2e39b57);
    CHECK(vkResetFences(device, 1, &fences[0]) == VK_SUCCESS);
    vkDestroyFence(device, fences[0], NULL);
    vkFreeCommandBuffers(device, pool, 1, &first);
    signalInfo.value = 3;
    CHECK(signalHost(device, &signalInfo) == VK_SUCCESS);
    CHECK(vkWaitForFences(device, 1, &fences[1], VK_TRUE, UINT64_MAX) == VK_SUCCESS);
    vkUnmapMemory(device, allocations[0]);
    mapped = NULL;
    CHECK(vkMapMemory(device, allocations[1], 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS && mapped);
    if (!(flags[1] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange range = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = allocations[1], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    }
    CHECK(((uint32_t*)mapped)[0] == firstWord);
    for (unsigned i = 1; i < 1024; i++)
        CHECK(((uint32_t*)mapped)[i] == 0x8af012c3);
    vkUnmapMemory(device, allocations[1]);
    CHECK(vkResetCommandPool(device, otherPool, 0) == VK_SUCCESS);
    vkDestroyCommandPool(device, otherPool, NULL);
    mapped = NULL;
    CHECK(vkMapMemory(device, barrierOnlyMemory, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS && mapped);
    vkUnmapMemory(device, barrierOnlyMemory);
    vkDestroyBuffer(device, barrierOnly, NULL);
    vkFreeMemory(device, barrierOnlyMemory, NULL);
    vkDestroyBuffer(device, scratch, NULL);
    vkFreeMemory(device, scratchMemory, NULL);
    vkDestroyFence(device, fences[1], NULL);
    vkDestroySemaphore(device, timeline, NULL);
    line("PASS: per-resource retirement, unrelated allocation/map/record, legacy+sync2 buffer barriers, update/copy2 "
         "GPU 4096-byte readback");
    return 0;
}
