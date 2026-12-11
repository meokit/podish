// Two genuinely native subpasses share an RGBA attachment. A large red
// triangle in subpass 0 remains visible around the smaller green one in 1.
static int run_subpass(PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkQueue queue, VkCommandBuffer command,
                       VkImage image, uint32_t side, struct resource* readback, void* map, unsigned seed,
                       uint32_t family, int secondaryMode) {
    LOAD(vkCreateImageView);
    LOAD(vkDestroyImageView);
    LOAD(vkCreateRenderPass);
    LOAD(vkDestroyRenderPass);
    LOAD(vkCreateFramebuffer);
    LOAD(vkDestroyFramebuffer);
    LOAD(vkCreatePipelineLayout);
    LOAD(vkDestroyPipelineLayout);
    LOAD(vkCreateShaderModule);
    LOAD(vkDestroyShaderModule);
    LOAD(vkCreateGraphicsPipelines);
    LOAD(vkDestroyPipeline);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkCreateCommandPool);
    LOAD(vkDestroyCommandPool);
    LOAD(vkResetCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkCmdExecuteCommands);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdNextSubpass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdDraw);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkInvalidateMappedMemoryRanges);
    VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                .image = image,
                                .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                .format = VK_FORMAT_R8G8B8A8_UNORM,
                                .subresourceRange = range};
    VkImageView view = 0;
    CHECK(vkCreateImageView(device, &vi, NULL, &view) == VK_SUCCESS);
    VkAttachmentDescription att = {.format = VK_FORMAT_R8G8B8A8_UNORM,
                                   .samples = VK_SAMPLE_COUNT_1_BIT,
                                   .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                   .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                   .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                                   .stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                   .initialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                   .finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkAttachmentReference reference = {0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription sub = {.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                .colorAttachmentCount = 1,
                                .pColorAttachments = &reference};
    VkSubpassDescription subpasses[2] = {sub, sub};
    VkSubpassDependency dependency = {.srcSubpass = 0,
                                      .dstSubpass = 1,
                                      .srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                                      .dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                                      .srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                      .dstAccessMask =
                                          VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                      .dependencyFlags = VK_DEPENDENCY_BY_REGION_BIT};
    VkRenderPassCreateInfo rci = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                  .attachmentCount = 1,
                                  .pAttachments = &att,
                                  .subpassCount = 2,
                                  .pSubpasses = subpasses,
                                  .dependencyCount = 1,
                                  .pDependencies = &dependency};
    VkRenderPass pass = 0;
    dependency.dstSubpass = 0;
    CHECK(vkCreateRenderPass(device, &rci, NULL, &pass) != VK_SUCCESS && !pass);
    dependency.dstSubpass = 1;
    CHECK(vkCreateRenderPass(device, &rci, NULL, &pass) == VK_SUCCESS);
    VkFramebufferCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                   .renderPass = pass,
                                   .attachmentCount = 1,
                                   .pAttachments = &view,
                                   .width = side,
                                   .height = side,
                                   .layers = 1};
    VkFramebuffer frame = 0;
    CHECK(vkCreateFramebuffer(device, &fci, NULL, &frame) == VK_SUCCESS);
    VkPipelineLayoutCreateInfo lci = {.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    VkPipelineLayout layout = 0;
    CHECK(vkCreatePipelineLayout(device, &lci, NULL, &layout) == VK_SUCCESS);
    VkPipelineVertexInputStateCreateInfo vsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo asi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                  .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport viewport = {.width = (float)side, .height = (float)side, .maxDepth = 1};
    VkRect2D scissor = {.extent = {side, side}};
    VkPipelineViewportStateCreateInfo vpi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                             .viewportCount = 1,
                                             .pViewports = &viewport,
                                             .scissorCount = 1,
                                             .pScissors = &scissor};
    VkPipelineRasterizationStateCreateInfo rsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                                                  .polygonMode = VK_POLYGON_MODE_FILL,
                                                  .lineWidth = 1};
    VkPipelineMultisampleStateCreateInfo msi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                                .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
    VkPipelineColorBlendAttachmentState cba = {.colorWriteMask = 15};
    VkPipelineColorBlendStateCreateInfo cbi = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, .attachmentCount = 1, .pAttachments = &cba};
    VkPipelineShaderStageCreateInfo stages[2] = {
        {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, .stage = VK_SHADER_STAGE_VERTEX_BIT},
        {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, .stage = VK_SHADER_STAGE_FRAGMENT_BIT}};
    VkGraphicsPipelineCreateInfo gpi = {.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                                        .stageCount = 2,
                                        .pStages = stages,
                                        .pVertexInputState = &vsi,
                                        .pInputAssemblyState = &asi,
                                        .pViewportState = &vpi,
                                        .pRasterizationState = &rsi,
                                        .pMultisampleState = &msi,
                                        .pColorBlendState = &cbi,
                                        .layout = layout,
                                        .renderPass = pass,
                                        .basePipelineIndex = -1};
    VkPipeline pipelines[2] = {0};
    for (unsigned i = 0; i < 2; ++i) {
        VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                       .codeSize = i ? sizeof(triangle_alt_vert) : sizeof(triangle_vert),
                                       .pCode = i ? triangle_alt_vert : triangle_vert};
        CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[0].module) == VK_SUCCESS);
        sm.codeSize = i ? sizeof(triangle_alt_frag) : sizeof(triangle_frag);
        sm.pCode = i ? triangle_alt_frag : triangle_frag;
        CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[1].module) == VK_SUCCESS);
        stages[0].pName = i ? "vertexAlt" : "main";
        stages[1].pName = i ? "fragmentAlt" : "main";
        gpi.subpass = 2;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipelines[i]) != VK_SUCCESS);
        gpi.subpass = i;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipelines[i]) == VK_SUCCESS);
        vkDestroyShaderModule(device, stages[0].module, NULL);
        vkDestroyShaderModule(device, stages[1].module, NULL);
    }
    VkCommandPool secondaryPool = 0;
    VkCommandBuffer secondary = NULL;
    VkCommandBufferInheritanceInfo inheritance = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_INFO,
                                                  .renderPass = pass,
                                                  .subpass = 1,
                                                  .framebuffer = frame};
    VkCommandBufferBeginInfo secondaryBegin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
                                               .flags = VK_COMMAND_BUFFER_USAGE_RENDER_PASS_CONTINUE_BIT,
                                               .pInheritanceInfo = &inheritance};
    if (secondaryMode) {
        VkCommandPoolCreateInfo pci = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                                       .flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                                       .queueFamilyIndex = family};
        CHECK(vkCreateCommandPool(device, &pci, NULL, &secondaryPool) == VK_SUCCESS);
        VkCommandBufferAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                          .commandPool = secondaryPool,
                                          .level = VK_COMMAND_BUFFER_LEVEL_SECONDARY,
                                          .commandBufferCount = 1};
        CHECK(vkAllocateCommandBuffers(device, &ai, &secondary) == VK_SUCCESS && secondary);
        inheritance.subpass = 2;
        CHECK(vkBeginCommandBuffer(secondary, &secondaryBegin) != VK_SUCCESS);
        inheritance.subpass = 1;
        inheritance.framebuffer = (VkFramebuffer)layout;
        CHECK(vkBeginCommandBuffer(secondary, &secondaryBegin) != VK_SUCCESS);
        inheritance.framebuffer = frame;
        CHECK(vkBeginCommandBuffer(secondary, &secondaryBegin) == VK_SUCCESS);
        vkCmdBindPipeline(secondary, VK_PIPELINE_BIND_POINT_GRAPHICS, pipelines[1]);
        vkCmdDraw(secondary, 3, 1, 0, 0);
        CHECK(vkEndCommandBuffer(secondary) == VK_SUCCESS);
        VkSubmitInfo bad = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &secondary};
        CHECK(vkQueueSubmit(queue, 1, &bad, 0) != VK_SUCCESS);
    }
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                    .srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
                                    .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                    .oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                    .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                    .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .image = image,
                                    .subresourceRange = range};
    VkClearValue clear = {.color = {.float32 = {0, 0, 1, 1}}};
    VkRenderPassBeginInfo rpbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                  .renderPass = pass,
                                  .framebuffer = frame,
                                  .renderArea = {.extent = {side, side}},
                                  .clearValueCount = 1,
                                  .pClearValues = &clear};
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
    vkCmdEndRenderPass(command); // not final subpass
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipelines[1]); // wrong subpass
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    if (secondaryMode) {
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_SECONDARY_COMMAND_BUFFERS);
        vkCmdExecuteCommands(command, 1, &secondary); // wrong current subpass
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdNextSubpass(command, VK_SUBPASS_CONTENTS_SECONDARY_COMMAND_BUFFERS);
        VkCommandBuffer wrong = (VkCommandBuffer)queue;
        vkCmdExecuteCommands(command, 1, &wrong);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    }
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipelines[0]);
    vkCmdDraw(command, 3, 1, 0, 0);
    vkCmdNextSubpass(command,
                     secondaryMode ? VK_SUBPASS_CONTENTS_SECONDARY_COMMAND_BUFFERS : VK_SUBPASS_CONTENTS_INLINE);
    if (secondaryMode)
        vkCmdExecuteCommands(command, 1, &secondary);
    else {
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipelines[1]);
        vkCmdDraw(command, 3, 1, 0, 0);
    }
    vkCmdEndRenderPass(command);
    barrier.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
    barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    barrier.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, .imageExtent = {side, side, 1}};
    vkCmdCopyImageToBuffer(command, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback->buffer, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    if (!(readback->flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange mapped = whole_range(readback);
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
    }
    const unsigned char* pixels = (const unsigned char*)map + readback->bindOffset;
    unsigned red = 0, green = 0, blue = 0;
    for (unsigned i = 0; i < side * side; ++i) {
        const unsigned char* px = pixels + i * 4;
        CHECK(px[3] == 255 && (unsigned)px[0] + px[1] + px[2] == 255);
        if (px[0] == 255)
            ++red;
        else if (px[1] == 255)
            ++green;
        else if (px[2] == 255)
            ++blue;
        else
            CHECK(0);
    }
    CHECK(red == 160 && green == 128 && blue == 736);
    CHECK(pixels[2] == 255 && pixels[4 * (side / 2 * side + side / 2) + 1] == 255);
    line(secondaryMode ? "PASS: real nested secondary graphics command, inherited subpass and 160/128/736 pixels"
                       : "PASS: real native two color subpasses, 160 red + 128 green + 736 blue pixels");
    if (seed == 4 && secondaryMode)
        return 0;
    if (secondaryMode) {
        if (seed == 1)
            vkFreeCommandBuffers(device, secondaryPool, 1, &secondary);
        else if (seed == 2)
            CHECK(vkResetCommandPool(device, secondaryPool, 0) == VK_SUCCESS);
        else if (seed == 3) {
            CHECK(vkBeginCommandBuffer(secondary, &secondaryBegin) == VK_SUCCESS);
            CHECK(vkEndCommandBuffer(secondary) == VK_SUCCESS);
        } else
            CHECK(vkResetCommandBuffer(secondary, 0) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS);
        vkDestroyCommandPool(device, secondaryPool, NULL);
    }
    vkDestroyPipeline(device, pipelines[0], NULL);
    vkDestroyPipeline(device, pipelines[1], NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyFramebuffer(device, frame, NULL);
    vkDestroyRenderPass(device, pass, NULL);
    vkDestroyImageView(device, view, NULL);
    return 0;
}
