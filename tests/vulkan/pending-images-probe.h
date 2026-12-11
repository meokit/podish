// Split image transition/clear and copy/readback across two future native
// submits. Recording the second depends on a projected (not retired) layout.
static int pending_images_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                                VkCommandPool pool, VkBuffer readbackBuffer, VkDeviceMemory readback,
                                VkMemoryPropertyFlags flags) {
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkBindImageMemory);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdClearColorImage);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    LOAD(vkCreateFence);
    LOAD(vkDestroyFence);
    LOAD(vkGetFenceStatus);
    LOAD(vkWaitForFences);
    LOAD(vkQueueSubmit);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    PFN_vkSignalSemaphoreKHR hostSignal = (PFN_vkSignalSemaphoreKHR)vkGetDeviceProcAddr(device, "vkSignalSemaphoreKHR");
    PFN_vkCmdPipelineBarrier2KHR barrier2 =
        (PFN_vkCmdPipelineBarrier2KHR)vkGetDeviceProcAddr(device, "vkCmdPipelineBarrier2KHR");
    PFN_vkCmdCopyImage2KHR copyImage2 = (PFN_vkCmdCopyImage2KHR)vkGetDeviceProcAddr(device, "vkCmdCopyImage2KHR");
    PFN_vkCmdCopyImageToBuffer2KHR readImage2 =
        (PFN_vkCmdCopyImageToBuffer2KHR)vkGetDeviceProcAddr(device, "vkCmdCopyImageToBuffer2KHR");
    CHECK(hostSignal && barrier2 && copyImage2 && readImage2);
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkImage images[2];
    VkDeviceMemory memories[2];
    VkCommandBuffer commands[2];
    VkSemaphoreTypeCreateInfo st = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                    .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE};
    VkSemaphoreCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &st};
    VkSemaphore timeline;
    CHECK(vkCreateSemaphore(device, &si, NULL, &timeline) == VK_SUCCESS);
    VkFenceCreateInfo fi = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fences[2];
    VkCommandBufferAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    uint64_t wait = 1, value = 2;
    VkTimelineSemaphoreSubmitInfo ti = {.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                                        .waitSemaphoreValueCount = 1,
                                        .pWaitSemaphoreValues = &wait,
                                        .signalSemaphoreValueCount = 1,
                                        .pSignalSemaphoreValues = &value};
    VkPipelineStageFlags stage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                           .pNext = &ti,
                           .waitSemaphoreCount = 1,
                           .pWaitSemaphores = &timeline,
                           .pWaitDstStageMask = &stage,
                           .signalSemaphoreCount = 1,
                           .pSignalSemaphores = &timeline,
                           .commandBufferCount = 1};
    VkImageMemoryBarrier ib = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                               .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                               .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                               .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                               .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                               .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                               .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    VkClearColorValue red = {.float32 = {1, 0, 0, 1}};
#ifdef PODISH_VK_DIRECT_PROMOTED
    VkCommandBuffer stale;
#endif
    for (unsigned i = 0; i < 2; i++) {
        // Image #1 creation/bind/record runs while image #0 is reserved.
        VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                                .imageType = VK_IMAGE_TYPE_2D,
                                .format = VK_FORMAT_R8G8B8A8_UNORM,
                                .extent = {32, 32, 1},
                                .mipLevels = 1,
                                .arrayLayers = 1,
                                .samples = VK_SAMPLE_COUNT_1_BIT,
                                .tiling = VK_IMAGE_TILING_OPTIMAL,
                                .usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT};
        CHECK(vkCreateImage(device, &ci, NULL, &images[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetImageMemoryRequirements(device, images[i], &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount && !(req.memoryTypeBits & (1u << type)))
            type++;
        CHECK(type < mp.memoryTypeCount);
        VkMemoryAllocateInfo mi = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &mi, NULL, &memories[i]) == VK_SUCCESS);
        CHECK(vkBindImageMemory(device, images[i], memories[i], 0) == VK_SUCCESS);
        CHECK(vkAllocateCommandBuffers(device, &ai, &commands[i]) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(commands[i], &begin) == VK_SUCCESS);
        ib.image = images[i];
        vkCmdPipelineBarrier(commands[i], VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL,
                             0, NULL, 1, &ib);
        if (i == 0) {
            vkCmdClearColorImage(commands[i], images[i], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &red, 1,
                                 &ib.subresourceRange);
        } else {
#ifdef PODISH_VK_DIRECT_PROMOTED
            // Record against the same currently projected state, but
            // deliberately don't admit until after #1 has changed it.
            CHECK(vkAllocateCommandBuffers(device, &ai, &stale) == VK_SUCCESS);
            CHECK(vkBeginCommandBuffer(stale, &begin) == VK_SUCCESS);
            vkCmdClearColorImage(stale, images[0], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &red, 1, &ib.subresourceRange);
            CHECK(vkEndCommandBuffer(stale) == VK_SUCCESS);
#endif
            VkImageMemoryBarrier2 b2 = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                                        .srcStageMask = VK_PIPELINE_STAGE_2_CLEAR_BIT,
                                        .srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                        .dstStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                                        .dstAccessMask = VK_ACCESS_2_TRANSFER_READ_BIT,
                                        .oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                        .newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .image = images[0],
                                        .subresourceRange = ib.subresourceRange};
            VkDependencyInfo di = {
                .sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO, .imageMemoryBarrierCount = 1, .pImageMemoryBarriers = &b2};
            barrier2(commands[i], &di);
            VkImageCopy2 region = {.sType = VK_STRUCTURE_TYPE_IMAGE_COPY_2,
                                   .srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                   .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                   .extent = {32, 32, 1}};
            VkCopyImageInfo2 copy = {.sType = VK_STRUCTURE_TYPE_COPY_IMAGE_INFO_2,
                                     .srcImage = images[0],
                                     .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                     .dstImage = images[1],
                                     .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                     .regionCount = 1,
                                     .pRegions = &region};
            copyImage2(commands[i], &copy);
            b2.image = images[1];
            b2.srcStageMask = VK_PIPELINE_STAGE_2_COPY_BIT;
            barrier2(commands[i], &di);
            VkBufferImageCopy2 bufferRegion = {.sType = VK_STRUCTURE_TYPE_BUFFER_IMAGE_COPY_2,
                                               .imageSubresource = region.srcSubresource,
                                               .imageExtent = region.extent};
            VkCopyImageToBufferInfo2 read = {.sType = VK_STRUCTURE_TYPE_COPY_IMAGE_TO_BUFFER_INFO_2,
                                             .srcImage = images[1],
                                             .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                             .dstBuffer = readbackBuffer,
                                             .regionCount = 1,
                                             .pRegions = &bufferRegion};
            readImage2(commands[i], &read);
        }
        CHECK(vkEndCommandBuffer(commands[i]) == VK_SUCCESS);
        CHECK(vkCreateFence(device, &fi, NULL, &fences[i]) == VK_SUCCESS);
        wait = 1 + 2 * i;
        value = wait + 1;
        submit.pCommandBuffers = &commands[i];
        CHECK(vkQueueSubmit(queue, 1, &submit, fences[i]) == VK_SUCCESS);
        CHECK(vkGetFenceStatus(device, fences[i]) == VK_NOT_READY);
    }
#ifdef PODISH_VK_DIRECT_PROMOTED
    VkSubmitInfo bad = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &stale};
    CHECK(vkQueueSubmit(queue, 1, &bad, VK_NULL_HANDLE) != VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &stale);
#endif
    VkSemaphoreSignalInfo signal = {
        .sType = VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO, .semaphore = timeline, .value = 1};
    CHECK(hostSignal(device, &signal) == VK_SUCCESS);
    CHECK(vkWaitForFences(device, 1, &fences[0], VK_TRUE, UINT64_MAX) == VK_SUCCESS);
    CHECK(vkGetFenceStatus(device, fences[1]) == VK_NOT_READY);
    vkFreeCommandBuffers(device, pool, 1, &commands[0]);
    vkDestroyFence(device, fences[0], NULL);
    signal.value = 3;
    CHECK(hostSignal(device, &signal) == VK_SUCCESS);
    CHECK(vkWaitForFences(device, 1, &fences[1], VK_TRUE, UINT64_MAX) == VK_SUCCESS);
    void* mapped = NULL;
    CHECK(vkMapMemory(device, readback, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS && mapped);
    if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange range = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = readback, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    }
    for (unsigned i = 0; i < 1024; i++)
        CHECK(((uint32_t*)mapped)[i] == 0xff0000ff);
    vkUnmapMemory(device, readback);
    vkFreeCommandBuffers(device, pool, 1, &commands[1]);
    vkDestroyFence(device, fences[1], NULL);
    // Retired projected layout is now actual state: a normal ready
    // synchronous transfer recording can transition it back and clear.
    VkCommandBuffer final;
    CHECK(vkAllocateCommandBuffers(device, &ai, &final) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(final, &begin) == VK_SUCCESS);
    ib.image = images[1];
    ib.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    ib.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(final, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ib);
    VkClearColorValue green = {.float32 = {0, 1, 0, 1}};
    vkCmdClearColorImage(final, images[1], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &green, 1, &ib.subresourceRange);
    ib.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ib.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    ib.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    ib.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(final, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ib);
    VkBufferImageCopy2 br = {.sType = VK_STRUCTURE_TYPE_BUFFER_IMAGE_COPY_2,
                             .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                             .imageExtent = {32, 32, 1}};
    VkCopyImageToBufferInfo2 ri = {.sType = VK_STRUCTURE_TYPE_COPY_IMAGE_TO_BUFFER_INFO_2,
                                   .srcImage = images[1],
                                   .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                   .dstBuffer = readbackBuffer,
                                   .regionCount = 1,
                                   .pRegions = &br};
    readImage2(final, &ri);
    CHECK(vkEndCommandBuffer(final) == VK_SUCCESS);
    VkSubmitInfo ready = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &final};
    CHECK(vkQueueSubmit(queue, 1, &ready, VK_NULL_HANDLE) == VK_SUCCESS);
    // Explicitly wait for stock loader semantics rather than assuming the bridge's ready path.
    LOAD(vkQueueWaitIdle);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    CHECK(vkMapMemory(device, readback, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS && mapped);
    if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange range = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = readback, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    }
    for (unsigned i = 0; i < 1024; i++)
        CHECK(((uint32_t*)mapped)[i] == 0xff00ff00);
    vkUnmapMemory(device, readback);
    vkFreeCommandBuffers(device, pool, 1, &final);
    for (unsigned i = 0; i < 2; i++) {
        vkDestroyImage(device, images[i], NULL);
        vkFreeMemory(device, memories[i], NULL);
    }
    vkDestroySemaphore(device, timeline, NULL);
    line("PASS: projected image layout+definition through FIFO actual clear/copy/readback, 1024 red and 1024 green "
         "pixels");
    return 0;
}
