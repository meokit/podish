// Whole-image transfer slice: actual GPU update/upload/copy/blit and readback.
_Static_assert(sizeof(VkImageCopy) == 68, "LP64 image copy");
_Static_assert(sizeof(VkImageBlit) == 80, "LP64 image blit");

static int make_image_resource(PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, const struct api* api,
                               const VkPhysicalDeviceMemoryProperties* mp, uint32_t side, VkFormat format,
                               VkSampleCountFlagBits samples, VkImageUsageFlags usage, VkImage* image,
                               VkDeviceMemory* memory) {
    LOAD(vkCreateImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkBindImageMemory);
    VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                            .imageType = VK_IMAGE_TYPE_2D,
                            .format = format,
                            .extent = {side, side, 1},
                            .mipLevels = 1,
                            .arrayLayers = 1,
                            .samples = samples,
                            .tiling = VK_IMAGE_TILING_OPTIMAL,
                            .usage = usage};
    CHECK(vkCreateImage(device, &ci, NULL, image) == VK_SUCCESS);
    VkMemoryRequirements req = {0};
    vkGetImageMemoryRequirements(device, *image, &req);
    uint32_t type = 0;
    while (type < mp->memoryTypeCount &&
           (!(req.memoryTypeBits & (1u << type)) || (mp->memoryTypes[type].propertyFlags & ~0xfu)))
        ++type;
    CHECK(type < mp->memoryTypeCount);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    CHECK(api->allocate(device, &ai, NULL, memory) == VK_SUCCESS);
    CHECK(vkBindImageMemory(device, *image, *memory, 0) == VK_SUCCESS);
    return 0;
}

static int make_transfer_image(PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, const struct api* api,
                               const VkPhysicalDeviceMemoryProperties* mp, uint32_t side, VkImage* image,
                               VkDeviceMemory* memory) {
    return make_image_resource(deviceGet, device, api, mp, side, VK_FORMAT_R8G8B8A8_UNORM, VK_SAMPLE_COUNT_1_BIT,
                               VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, image, memory);
}

static void transfer_transition(PFN_vkCmdPipelineBarrier barrier, VkCommandBuffer command, VkImage image,
                                VkImageLayout old, VkImageLayout next) {
    VkImageMemoryBarrier b = {
        .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
        .srcAccessMask = old == VK_IMAGE_LAYOUT_UNDEFINED              ? 0
                         : old == VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL ? VK_ACCESS_TRANSFER_READ_BIT
                                                                       : VK_ACCESS_TRANSFER_WRITE_BIT,
        .dstAccessMask =
            next == VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL ? VK_ACCESS_TRANSFER_READ_BIT : VK_ACCESS_TRANSFER_WRITE_BIT,
        .oldLayout = old,
        .newLayout = next,
        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .image = image,
        .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    barrier(command,
            old == VK_IMAGE_LAYOUT_UNDEFINED ? VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1, &b);
}

static int run_transfer_images(PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkQueue queue,
                               VkCommandBuffer command, VkImage original, struct resource* readback, void* map,
                               const struct api* api, const VkPhysicalDeviceMemoryProperties* mp, uint32_t features) {
    LOAD(vkCmdUpdateBuffer);
    LOAD(vkCmdFillBuffer);
    LOAD(vkCmdCopyBufferToImage);
    LOAD(vkCmdCopyImage);
    LOAD(vkCmdBlitImage);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkDestroyImage);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkFlushMappedMemoryRanges);
    enum { Side = 32, Small = 16 };
    VkImage copyImage = 0, smallImage = 0;
    VkDeviceMemory copyMemory = 0, smallMemory = 0;
    CHECK(make_transfer_image(deviceGet, device, api, mp, Side, &copyImage, &copyMemory) == 0);
    int canBlit = (features & (VK_FORMAT_FEATURE_BLIT_SRC_BIT | VK_FORMAT_FEATURE_BLIT_DST_BIT)) ==
                  (VK_FORMAT_FEATURE_BLIT_SRC_BIT | VK_FORMAT_FEATURE_BLIT_DST_BIT);
    if (canBlit)
        CHECK(make_transfer_image(deviceGet, device, api, mp, Small, &smallImage, &smallMemory) == 0);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
    VkBufferImageCopy region = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                .imageExtent = {Side, Side, 1}};
    VkImageCopy pair = {.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                        .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                        .extent = {Side, Side, 1}};
    VkImageBlit blit = {.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                        .srcOffsets = {{0, 0, 0}, {Side, Side, 1}},
                        .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                        .dstOffsets = {{0, 0, 0}, {Small, Small, 1}}};
    uint32_t* pixels = (uint32_t*)((unsigned char*)map + readback->bindOffset);
    VkMappedMemoryRange range = whole_range(readback);
    for (unsigned i = 0; i < Side * Side; ++i)
        pixels[i] = 0xff000000u | i;
    if (!(readback->flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT))
        CHECK(vkFlushMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    transfer_transition(vkCmdPipelineBarrier, command, original, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                        VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
    vkCmdCopyBufferToImage(command, readback->buffer, original, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
    transfer_transition(vkCmdPipelineBarrier, command, original, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
    transfer_transition(vkCmdPipelineBarrier, command, copyImage, VK_IMAGE_LAYOUT_UNDEFINED,
                        VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
    vkCmdCopyImage(command, original, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, copyImage,
                   VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &pair);
    transfer_transition(vkCmdPipelineBarrier, command, copyImage, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
    vkCmdFillBuffer(command, readback->buffer, 0, Bytes, 0x5a5a5a5a);
    vkCmdCopyImageToBuffer(command, copyImage, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback->buffer, 1, &region);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    if (!(readback->flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT))
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    for (unsigned i = 0; i < Side * Side; ++i)
        CHECK(pixels[i] == (0xff000000u | i));

    uint32_t payload[Side * Side];
    for (unsigned y = 0; y < Side; ++y)
        for (unsigned x = 0; x < Side; ++x)
            payload[y * Side + x] = 0xff120000u | ((y / 2) * Small + x / 2);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdUpdateBuffer(command, readback->buffer, 0, sizeof(payload), payload);
    transfer_transition(vkCmdPipelineBarrier, command, original, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                        VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
    vkCmdCopyBufferToImage(command, readback->buffer, original, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
    transfer_transition(vkCmdPipelineBarrier, command, original, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
    if (canBlit) {
        transfer_transition(vkCmdPipelineBarrier, command, smallImage, VK_IMAGE_LAYOUT_UNDEFINED,
                            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
        vkCmdBlitImage(command, original, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, smallImage,
                       VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_NEAREST);
        transfer_transition(vkCmdPipelineBarrier, command, smallImage, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
        region.imageExtent = (VkExtent3D){Small, Small, 1};
        vkCmdCopyImageToBuffer(command, smallImage, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback->buffer, 1, &region);
    } else {
        vkCmdCopyImageToBuffer(command, original, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback->buffer, 1, &region);
    }
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    for (unsigned i = 0; i < Side * Side; ++i)
        payload[i] = 0; // guest data no longer valid at submit
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    if (!(readback->flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT))
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    if (canBlit) {
        for (unsigned i = 0; i < Small * Small; ++i)
            CHECK(pixels[i] == (0xff120000u | i));
        line("PASS: real GPU update/upload/copy/nearest blit and nonuniform readback");
    } else {
        for (unsigned y = 0; y < Side; ++y)
            for (unsigned x = 0; x < Side; ++x)
                CHECK(pixels[y * Side + x] == (0xff120000u | ((y / 2) * Small + x / 2)));
        line("PASS: real GPU update/upload/copy; blit format unavailable");
    }
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdUpdateBuffer(command, readback->buffer, 1, sizeof(payload), payload);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdUpdateBuffer(command, readback->buffer, 0, sizeof(payload), (void*)(uintptr_t)4);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    vkDestroyImage(device, copyImage, NULL);
    api->freeMemory(device, copyMemory, NULL);
    if (smallImage) {
        vkDestroyImage(device, smallImage, NULL);
        api->freeMemory(device, smallMemory, NULL);
    }
    return 0;
}
