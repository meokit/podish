// Real memory commitment query for a native lazy memory type when present.
// Transient color image may discard contents; never expose it as readable.
static int run_lazy(PFN_vkGetPhysicalDeviceImageFormatProperties query, VkPhysicalDevice physical,
                    PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkQueue queue, VkCommandBuffer command,
                    const struct api* api, const VkPhysicalDeviceMemoryProperties* mp, VkDeviceMemory normalMemory,
                    VkDevice foreignDevice, unsigned seed) {
    LOAD(vkGetDeviceMemoryCommitment);
    LOAD(vkQueueBindSparse);
    const VkDeviceSize sentinel = UINT64_C(0x1122334455667788);
    VkDeviceSize committed = sentinel;
    vkGetDeviceMemoryCommitment(device, normalMemory, &committed);
    CHECK(committed == sentinel); // no defined query for a non-lazy allocation
    CHECK(vkQueueBindSparse(queue, 1, (const VkBindSparseInfo*)(uintptr_t)1, 0) == VK_ERROR_FEATURE_NOT_PRESENT);
    uint32_t lazy = UINT32_MAX;
    for (uint32_t i = 0; i < mp->memoryTypeCount; ++i)
        if (mp->memoryTypes[i].propertyFlags ==
            (VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT | VK_MEMORY_PROPERTY_LAZILY_ALLOCATED_BIT)) {
            lazy = i;
            break;
        }
    if (lazy == UINT32_MAX) {
        line("PASS: absent lazy allocation type; non-lazy commitment and disabled sparse rejected");
        return 0;
    }
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkBindImageMemory);
    LOAD(vkMapMemory);
    LOAD(vkCreateImageView);
    LOAD(vkDestroyImageView);
    LOAD(vkCreateRenderPass);
    LOAD(vkDestroyRenderPass);
    LOAD(vkCreateFramebuffer);
    LOAD(vkDestroyFramebuffer);
    LOAD(vkCreateQueryPool);
    LOAD(vkDestroyQueryPool);
    LOAD(vkCmdResetQueryPool);
    LOAD(vkCmdBeginQuery);
    LOAD(vkCmdEndQuery);
    LOAD(vkGetQueryPoolResults);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkQueueSubmit);
    enum { Side = 32 };
    const VkImageUsageFlags usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSIENT_ATTACHMENT_BIT;
    VkImageFormatProperties props = {0};
    int transient = query(physical, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D, VK_IMAGE_TILING_OPTIMAL, usage, 0,
                          &props) == VK_SUCCESS &&
                    props.maxExtent.width >= Side && props.maxExtent.height >= Side;
    VkDeviceSize size = 4096;
    VkImage image = 0;
    if (transient) {
        VkImageCreateInfo ici = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                                 .imageType = VK_IMAGE_TYPE_2D,
                                 .format = VK_FORMAT_R8G8B8A8_UNORM,
                                 .extent = {Side, Side, 1},
                                 .mipLevels = 1,
                                 .arrayLayers = 1,
                                 .samples = VK_SAMPLE_COUNT_1_BIT,
                                 .usage = usage};
        CHECK(vkCreateImage(device, &ici, NULL, &image) == VK_SUCCESS);
        VkMemoryRequirements req = {0};
        vkGetImageMemoryRequirements(device, image, &req);
        if (!(req.memoryTypeBits & (1u << lazy))) {
            vkDestroyImage(device, image, NULL);
            transient = 0;
        } else
            size = req.size;
    }
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = size, .memoryTypeIndex = lazy};
    VkDeviceMemory memory = 0;
    CHECK(api->allocate(device, &ai, NULL, &memory) == VK_SUCCESS);
    committed = sentinel;
    vkGetDeviceMemoryCommitment(device, memory, &committed);
    CHECK(committed <= size);
    vkGetDeviceMemoryCommitment(device, memory, (VkDeviceSize*)(uintptr_t)1);
    VkBufferCreateInfo bufferInfo = {
        .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = 16, .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    VkBuffer ordinary = 0;
    CHECK(api->createBuffer(device, &bufferInfo, NULL, &ordinary) == VK_SUCCESS);
    VkMemoryRequirements ordinaryReq = {0};
    api->requirements(device, ordinary, &ordinaryReq);
    CHECK(!(ordinaryReq.memoryTypeBits & (1u << lazy)));
    CHECK(api->bind(device, ordinary, memory, 0) != VK_SUCCESS);
    api->destroyBuffer(device, ordinary, NULL);
    if (foreignDevice) {
        VkDeviceSize unchanged = sentinel;
        vkGetDeviceMemoryCommitment(foreignDevice, memory, &unchanged);
        CHECK(unchanged == sentinel);
    }
    void* map = NULL;
    CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &map) != VK_SUCCESS && !map);
    if (transient) {
        CHECK(vkBindImageMemory(device, image, memory, 0) == VK_SUCCESS);
        api->freeMemory(device, memory, NULL); // still bound: must stay live
        VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                    .image = image,
                                    .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                    .format = VK_FORMAT_R8G8B8A8_UNORM,
                                    .subresourceRange = range};
        VkImageView view = 0;
        CHECK(vkCreateImageView(device, &vi, NULL, &view) == VK_SUCCESS);
        VkAttachmentDescription attachment = {.format = VK_FORMAT_R8G8B8A8_UNORM,
                                              .samples = VK_SAMPLE_COUNT_1_BIT,
                                              .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                              .storeOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                              .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                                              .stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                              .initialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                              .finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
        VkAttachmentReference ref = {0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
        VkSubpassDescription sub = {
            .pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS, .colorAttachmentCount = 1, .pColorAttachments = &ref};
        VkRenderPassCreateInfo rci = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                      .attachmentCount = 1,
                                      .pAttachments = &attachment,
                                      .subpassCount = 1,
                                      .pSubpasses = &sub};
        VkRenderPass pass = 0;
        CHECK(vkCreateRenderPass(device, &rci, NULL, &pass) == VK_SUCCESS);
        VkFramebufferCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                       .renderPass = pass,
                                       .attachmentCount = 1,
                                       .pAttachments = &view,
                                       .width = Side,
                                       .height = Side,
                                       .layers = 1};
        VkFramebuffer frame = 0;
        CHECK(vkCreateFramebuffer(device, &fci, NULL, &frame) == VK_SUCCESS);
        VkQueryPoolCreateInfo qi = {
            .sType = VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO, .queryType = VK_QUERY_TYPE_OCCLUSION, .queryCount = 1};
        VkQueryPool queries = 0;
        CHECK(vkCreateQueryPool(device, &qi, NULL, &queries) == VK_SUCCESS);
        VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                        .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                        .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                        .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .image = image,
                                        .subresourceRange = range};
        vkCmdResetQueryPool(command, queries, 0, 1);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                             0, 0, NULL, 0, NULL, 1, &barrier);
        VkClearValue clear = {.color = {.float32 = {1, 0, 0, 1}}};
        VkRenderPassBeginInfo rpbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                      .renderPass = pass,
                                      .framebuffer = frame,
                                      .renderArea = {.extent = {Side, Side}},
                                      .clearValueCount = 1,
                                      .pClearValues = &clear};
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBeginQuery(command, queries, 0, 0);
        vkCmdEndQuery(command, queries, 0);
        vkCmdEndRenderPass(command);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        uint64_t samples = sentinel;
        CHECK(vkGetQueryPoolResults(device, queries, 0, 1, sizeof(samples), &samples, sizeof(samples),
                                    VK_QUERY_RESULT_64_BIT) == VK_SUCCESS &&
              samples == 0);
        VkDeviceSize after = sentinel;
        vkGetDeviceMemoryCommitment(device, memory, &after);
        CHECK(after <= size && after >= committed);
        if (seed == 4) {
            line("PASS: SMP owner leaves native lazy transient image, framebuffer, query and allocation live");
            return 0;
        }
        vkDestroyQueryPool(device, queries, NULL);
        vkDestroyFramebuffer(device, frame, NULL);
        vkDestroyRenderPass(device, pass, NULL);
        vkDestroyImageView(device, view, NULL);
        vkDestroyImage(device, image, NULL);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        line("PASS: native lazy transient attachment, actual GPU render/query and memory commitment before/after");
    } else
        line("PASS: actual native lazy memory allocation and commitment (transient attachment type unavailable)");
    api->freeMemory(device, memory, NULL);
    committed = sentinel;
    vkGetDeviceMemoryCommitment(device, memory, &committed);
    CHECK(committed == sentinel);
    return 0;
}
