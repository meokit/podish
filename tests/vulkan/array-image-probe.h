// Real six- and sixteen-layer owned images. Whole-array transfers never interpret a
// guest layer count as a native allocation length without revalidation.
static int array_image_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                             VkCommandPool pool, unsigned Layers) {
    LOAD(vkGetPhysicalDeviceProperties);
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetPhysicalDeviceImageFormatProperties);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkBindImageMemory);
    LOAD(vkCreateImageView);
    LOAD(vkDestroyImageView);
    LOAD(vkCreateBuffer);
    LOAD(vkDestroyBuffer);
    LOAD(vkGetBufferMemoryRequirements);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkBindBufferMemory);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdFillBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdClearColorImage);
    LOAD(vkQueueSubmit);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    LOAD(vkQueueWaitIdle);
    PFN_vkCmdCopyBufferToImage2KHR upload2 =
        (PFN_vkCmdCopyBufferToImage2KHR)vkGetDeviceProcAddr(device, "vkCmdCopyBufferToImage2KHR");
    PFN_vkCmdCopyImage2KHR copy2 = (PFN_vkCmdCopyImage2KHR)vkGetDeviceProcAddr(device, "vkCmdCopyImage2KHR");
    PFN_vkCmdBlitImage2KHR blit2 = (PFN_vkCmdBlitImage2KHR)vkGetDeviceProcAddr(device, "vkCmdBlitImage2KHR");
    PFN_vkCmdCopyImageToBuffer2KHR read2 =
        (PFN_vkCmdCopyImageToBuffer2KHR)vkGetDeviceProcAddr(device, "vkCmdCopyImageToBuffer2KHR");
    PFN_vkCmdResolveImage2KHR resolve2 =
        (PFN_vkCmdResolveImage2KHR)vkGetDeviceProcAddr(device, "vkCmdResolveImage2KHR");
    PFN_vkCmdPipelineBarrier2KHR barrier2 =
        (PFN_vkCmdPipelineBarrier2KHR)vkGetDeviceProcAddr(device, "vkCmdPipelineBarrier2KHR");
    PFN_vkSignalSemaphoreKHR hostSignal = (PFN_vkSignalSemaphoreKHR)vkGetDeviceProcAddr(device, "vkSignalSemaphoreKHR");
    CHECK(upload2 && copy2 && blit2 && read2 && resolve2 && barrier2 && hostSignal);
    enum { Side = 32, Slice = Side * Side * 4 };
    CHECK(Layers == 6 || Layers == 16);
    const unsigned Bytes = Layers * Slice;
    VkPhysicalDeviceProperties props;
    vkGetPhysicalDeviceProperties(physical, &props);
    CHECK(props.limits.maxImageArrayLayers >= Layers);
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                            .imageType = VK_IMAGE_TYPE_2D,
                            .format = VK_FORMAT_R8G8B8A8_UNORM,
                            .extent = {Side, Side, 1},
                            .mipLevels = 1,
                            .arrayLayers = Layers,
                            .samples = VK_SAMPLE_COUNT_1_BIT,
                            .tiling = VK_IMAGE_TILING_OPTIMAL,
                            .usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT |
                                     VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT};
    VkImageFormatProperties fp;
    CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, ci.format, ci.imageType, ci.tiling, ci.usage, 0, &fp) ==
          VK_SUCCESS);
    CHECK(fp.maxArrayLayers >= Layers);
    VkImage images[3];
    VkDeviceMemory imageMemory[3];
    VkImageView views[3];
    VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, VK_REMAINING_ARRAY_LAYERS};
    for (unsigned i = 0; i < 3; i++) {
        ci.samples = i == 2 ? VK_SAMPLE_COUNT_4_BIT : VK_SAMPLE_COUNT_1_BIT;
        CHECK(vkCreateImage(device, &ci, NULL, &images[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetImageMemoryRequirements(device, images[i], &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
            type++;
        CHECK(type < mp.memoryTypeCount);
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &imageMemory[i]) == VK_SUCCESS);
        CHECK(vkBindImageMemory(device, images[i], imageMemory[i], 0) == VK_SUCCESS);
        VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                    .image = images[i],
                                    .viewType = VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                                    .format = ci.format,
                                    .subresourceRange = range};
        CHECK(vkCreateImageView(device, &vi, NULL, &views[i]) == VK_SUCCESS);
    }
    VkBuffer buffers[2];
    VkDeviceMemory memory[2];
    VkMemoryPropertyFlags flags[2];
    VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                             .size = Bytes,
                             .usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    for (unsigned i = 0; i < 2; i++) {
        CHECK(vkCreateBuffer(device, &bi, NULL, &buffers[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetBufferMemoryRequirements(device, buffers[i], &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) ||
                !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
            type++;
        CHECK(type < mp.memoryTypeCount);
        flags[i] = mp.memoryTypes[type].propertyFlags;
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &memory[i]) == VK_SUCCESS);
        CHECK(vkBindBufferMemory(device, buffers[i], memory[i], 0) == VK_SUCCESS);
    }
    const uint32_t colors[16] = {0xff0000ff, 0xff00ff00, 0xffff0000, 0xff00ffff, 0xffff00ff, 0xffffff00,
                                 0xff102030, 0xff403020, 0xff607080, 0xff908070, 0xffa0b0c0, 0xffd0c0b0,
                                 0xff123456, 0xff654321, 0xff998877, 0xff776655};
    VkCommandBufferAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkImageMemoryBarrier ib = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                               .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                               .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                               .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                               .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                               .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                               .subresourceRange = range};
    VkBufferImageCopy2 br = {.sType = VK_STRUCTURE_TYPE_BUFFER_IMAGE_COPY_2,
                             .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, Layers},
                             .imageExtent = {Side, Side, 1}};
    VkCommandBuffer cmd;
    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    for (unsigned layer = 0; layer < Layers; layer++)
        vkCmdFillBuffer(cmd, buffers[0], layer * Slice, Slice, colors[layer]);
    // Keep the sixteen fills and image operations in separate bounded
    // batches; no command recording quota is raised.
    if (Layers == 16) {
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo fills = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &fills, VK_NULL_HANDLE) == VK_SUCCESS);
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        vkFreeCommandBuffers(device, pool, 1, &cmd);
        CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        VkMemoryBarrier fillBarrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                                       .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                       .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &fillBarrier, 0,
                             NULL, 0, NULL);
    }
    for (unsigned i = 0; i < 2; i++) {
        ib.image = images[i];
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                             NULL, 1, &ib);
    }
    VkCopyBufferToImageInfo2 upload = {.sType = VK_STRUCTURE_TYPE_COPY_BUFFER_TO_IMAGE_INFO_2,
                                       .srcBuffer = buffers[0],
                                       .dstImage = images[0],
                                       .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                       .regionCount = 1,
                                       .pRegions = &br};
    upload2(cmd, &upload);
    VkImageMemoryBarrier2 src = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                                 .srcStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                                 .srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                 .dstStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                                 .dstAccessMask = VK_ACCESS_2_TRANSFER_READ_BIT,
                                 .oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                 .newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                 .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                 .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                 .image = images[0],
                                 .subresourceRange = range};
    VkDependencyInfo dep = {
        .sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO, .imageMemoryBarrierCount = 1, .pImageMemoryBarriers = &src};
    barrier2(cmd, &dep);
    VkImageCopy2 region = {.sType = VK_STRUCTURE_TYPE_IMAGE_COPY_2,
                           .srcSubresource = br.imageSubresource,
                           .dstSubresource = br.imageSubresource,
                           .extent = br.imageExtent};
    VkCopyImageInfo2 copy = {.sType = VK_STRUCTURE_TYPE_COPY_IMAGE_INFO_2,
                             .srcImage = images[0],
                             .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                             .dstImage = images[1],
                             .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                             .regionCount = 1,
                             .pRegions = &region};
    copy2(cmd, &copy);
    VkImageBlit2 blit = {.sType = VK_STRUCTURE_TYPE_IMAGE_BLIT_2,
                         .srcSubresource = br.imageSubresource,
                         .srcOffsets = {{0, 0, 0}, {Side, Side, 1}},
                         .dstSubresource = br.imageSubresource,
                         .dstOffsets = {{0, 0, 0}, {Side, Side, 1}}};
    VkBlitImageInfo2 blitInfo = {.sType = VK_STRUCTURE_TYPE_BLIT_IMAGE_INFO_2,
                                 .srcImage = images[0],
                                 .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                 .dstImage = images[1],
                                 .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                 .regionCount = 1,
                                 .pRegions = &blit,
                                 .filter = VK_FILTER_NEAREST};
    blit2(cmd, &blitInfo);
    src.image = images[1];
    src.srcStageMask = VK_PIPELINE_STAGE_2_BLIT_BIT;
    barrier2(cmd, &dep);
    VkCopyImageToBufferInfo2 read = {.sType = VK_STRUCTURE_TYPE_COPY_IMAGE_TO_BUFFER_INFO_2,
                                     .srcImage = images[1],
                                     .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                     .dstBuffer = buffers[1],
                                     .regionCount = 1,
                                     .pRegions = &br};
    read2(cmd, &read);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSemaphoreTypeCreateInfo type = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                      .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE};
    VkSemaphoreCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &type};
    VkSemaphore timeline;
    CHECK(vkCreateSemaphore(device, &si, NULL, &timeline) == VK_SUCCESS);
    uint64_t waitValue = 1;
    VkTimelineSemaphoreSubmitInfo ti = {.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                                        .waitSemaphoreValueCount = 1,
                                        .pWaitSemaphoreValues = &waitValue};
    VkPipelineStageFlags stage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                           .pNext = &ti,
                           .waitSemaphoreCount = 1,
                           .pWaitSemaphores = &timeline,
                           .pWaitDstStageMask = &stage,
                           .commandBufferCount = 1,
                           .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    VkSemaphoreSignalInfo siHost = {
        .sType = VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO, .semaphore = timeline, .value = 1};
    CHECK(hostSignal(device, &siHost) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    vkDestroySemaphore(device, timeline, NULL);
    submit.pNext = NULL;
    submit.waitSemaphoreCount = 0;
    submit.pWaitSemaphores = NULL;
    submit.pWaitDstStageMask = NULL;
    void* map = NULL;
    CHECK(vkMapMemory(device, memory[1], 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS && map);
    if (!(flags[1] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory[1], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    for (unsigned layer = 0; layer < Layers; layer++)
        for (unsigned i = 0; i < Side * Side; i++)
            CHECK(((uint32_t*)map)[layer * Side * Side + i] == colors[layer]);
    vkUnmapMemory(device, memory[1]);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    // Whole-array MSAA clear and resolve.
    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    ib.image = images[2];
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ib);
    VkClearColorValue green = {.float32 = {0, 1, 0, 1}};
    vkCmdClearColorImage(cmd, images[2], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &green, 1, &range);
    src.image = images[2];
    src.srcStageMask = VK_PIPELINE_STAGE_2_CLEAR_BIT;
    src.dstStageMask = VK_PIPELINE_STAGE_2_RESOLVE_BIT;
    barrier2(cmd, &dep);
    ib.image = images[1];
    ib.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    ib.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ib);
    VkImageResolve2 rr = {.sType = VK_STRUCTURE_TYPE_IMAGE_RESOLVE_2,
                          .srcSubresource = br.imageSubresource,
                          .dstSubresource = br.imageSubresource,
                          .extent = br.imageExtent};
    VkResolveImageInfo2 resolve = {.sType = VK_STRUCTURE_TYPE_RESOLVE_IMAGE_INFO_2,
                                   .srcImage = images[2],
                                   .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                   .dstImage = images[1],
                                   .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                   .regionCount = 1,
                                   .pRegions = &rr};
    resolve2(cmd, &resolve);
    src.image = images[1];
    src.srcStageMask = VK_PIPELINE_STAGE_2_RESOLVE_BIT;
    src.dstStageMask = VK_PIPELINE_STAGE_2_COPY_BIT;
    barrier2(cmd, &dep);
    read2(cmd, &read);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    CHECK(vkMapMemory(device, memory[1], 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS && map);
    if (!(flags[1] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory[1], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    for (unsigned i = 0; i < Layers * Side * Side; i++)
        CHECK(((uint32_t*)map)[i] == 0xff00ff00);
    vkUnmapMemory(device, memory[1]);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    // Partial layer transitions are now legal, with independent state.
    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    ib.image = images[1];
    ib.subresourceRange.layerCount = Layers - 1;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ib);
    VkClearColorValue red = {.float32 = {1, 0, 0, 1}};
    vkCmdClearColorImage(cmd, images[1], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &red, 1, &ib.subresourceRange);
    ib.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ib.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    ib.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    ib.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ib);
    read2(cmd, &read);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    CHECK(vkMapMemory(device, memory[1], 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS && map);
    if (!(flags[1] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory[1], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    for (unsigned layer = 0; layer < Layers; layer++)
        for (unsigned i = 0; i < Side * Side; i++)
            CHECK(((uint32_t*)map)[layer * Side * Side + i] == (layer == Layers - 1 ? 0xff00ff00u : 0xff0000ffu));
    vkUnmapMemory(device, memory[1]);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    for (unsigned i = 0; i < 3; i++) {
        vkDestroyImageView(device, views[i], NULL);
        vkDestroyImage(device, images[i], NULL);
        vkFreeMemory(device, imageMemory[i], NULL);
    }
    for (unsigned i = 0; i < 2; i++) {
        vkDestroyBuffer(device, buffers[i], NULL);
        vkFreeMemory(device, memory[i], NULL);
    }
    if (Layers == 16)
        line("PASS: actual sixteen-layer image/view and whole-array upload/copy/blit/4x resolve, sixteen distinct GPU "
             "layer colors");
    else
        line("PASS: actual six-layer image/view and whole-array upload/copy/blit/4x resolve, six distinct GPU layer "
             "colors");
    return 0;
}
