// Actual D32_SFLOAT_S8_UINT depth/stencil test. Color readback verifies
// fixed-function rejection, dynamic depth bias and persisted stencil writes.
#include "shaders/depth-spirv.h"
_Static_assert(sizeof(VkPipelineDepthStencilStateCreateInfo) == 104, "LP64 DS state");

static void depth_transition(PFN_vkCmdPipelineBarrier barrier, VkCommandBuffer command, VkImage image,
                             VkImageLayout old, VkImageLayout next) {
    const VkPipelineStageFlags depthStage =
        VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
    const VkAccessFlags depthAccess =
        VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
    VkImageMemoryBarrier b = {
        .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
        .srcAccessMask = old == VK_IMAGE_LAYOUT_UNDEFINED              ? 0
                         : old == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL ? VK_ACCESS_TRANSFER_WRITE_BIT
                                                                       : depthAccess,
        .dstAccessMask = next == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL ? VK_ACCESS_TRANSFER_WRITE_BIT : depthAccess,
        .oldLayout = old,
        .newLayout = next,
        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .image = image,
        .subresourceRange = {VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, 0, 1, 0, 1}};
    barrier(command,
            old == VK_IMAGE_LAYOUT_UNDEFINED              ? VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT
            : old == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL ? VK_PIPELINE_STAGE_TRANSFER_BIT
                                                          : depthStage,
            next == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL ? VK_PIPELINE_STAGE_TRANSFER_BIT : depthStage, 0, 0, NULL, 0,
            NULL, 1, &b);
}

static int run_depth(PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkQueue queue, VkCommandBuffer command,
                     VkImage colorImage, uint32_t side, struct resource* readback, void* map, const struct api* api,
                     const VkPhysicalDeviceMemoryProperties* mp, unsigned seed) {
    LOAD(vkDestroyImage);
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
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdClearDepthStencilImage);
    LOAD(vkCmdClearAttachments);
    LOAD(vkCmdSetDepthBias);
    LOAD(vkCmdSetDepthBounds);
    LOAD(vkCmdSetStencilCompareMask);
    LOAD(vkCmdSetStencilWriteMask);
    LOAD(vkCmdSetStencilReference);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdDraw);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkInvalidateMappedMemoryRanges);
    VkImage depthImage = 0;
    VkDeviceMemory depthMemory = 0;
    CHECK(make_image_resource(deviceGet, device, api, mp, side, VK_FORMAT_D32_SFLOAT_S8_UINT, VK_SAMPLE_COUNT_1_BIT,
                              VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                              &depthImage, &depthMemory) == 0);
    VkImageSubresourceRange dsRange = {VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, 0, 1, 0, 1};
    VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                .image = colorImage,
                                .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                .format = VK_FORMAT_R8G8B8A8_UNORM,
                                .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    VkImageView views[2] = {0};
    CHECK(vkCreateImageView(device, &vi, NULL, &views[0]) == VK_SUCCESS);
    vi.image = depthImage;
    vi.format = VK_FORMAT_D32_SFLOAT_S8_UINT;
    vi.subresourceRange = dsRange;
    vi.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
    CHECK(vkCreateImageView(device, &vi, NULL, &views[1]) != VK_SUCCESS && !views[1]);
    vi.subresourceRange = dsRange;
    CHECK(vkCreateImageView(device, &vi, NULL, &views[1]) == VK_SUCCESS);
    VkAttachmentDescription attachments[2] = {{.format = VK_FORMAT_R8G8B8A8_UNORM,
                                               .samples = VK_SAMPLE_COUNT_1_BIT,
                                               .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                               .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                               .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                                               .stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                               .initialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                               .finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL},
                                              {.format = VK_FORMAT_D32_SFLOAT_S8_UINT,
                                               .samples = VK_SAMPLE_COUNT_1_BIT,
                                               .loadOp = VK_ATTACHMENT_LOAD_OP_LOAD,
                                               .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                               .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_LOAD,
                                               .stencilStoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                                               .initialLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                                               .finalLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL}};
    VkAttachmentReference colorRef = {0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL},
                          depthRef = {1, VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL};
    VkSubpassDescription sub = {.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                .colorAttachmentCount = 1,
                                .pColorAttachments = &colorRef,
                                .pDepthStencilAttachment = &depthRef};
    VkRenderPassCreateInfo rci = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                  .attachmentCount = 2,
                                  .pAttachments = attachments,
                                  .subpassCount = 1,
                                  .pSubpasses = &sub};
    VkRenderPass pass = 0;
    CHECK(vkCreateRenderPass(device, &rci, NULL, &pass) == VK_SUCCESS);
    VkFramebufferCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                   .renderPass = pass,
                                   .attachmentCount = 2,
                                   .pAttachments = views,
                                   .width = side,
                                   .height = side,
                                   .layers = 1};
    VkFramebuffer frame = 0;
    VkImageView depthView = views[1];
    views[1] = views[0];
    CHECK(vkCreateFramebuffer(device, &fci, NULL, &frame) != VK_SUCCESS && !frame);
    views[1] = depthView;
    CHECK(vkCreateFramebuffer(device, &fci, NULL, &frame) == VK_SUCCESS);
    vkDestroyImageView(device, views[1], NULL); // live framebuffer keeps both views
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
                                                  .depthBiasEnable = VK_TRUE,
                                                  .lineWidth = 1};
    VkPipelineMultisampleStateCreateInfo msi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                                .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
    VkPipelineColorBlendAttachmentState cba = {.colorWriteMask = 15};
    VkPipelineColorBlendStateCreateInfo cbi = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, .attachmentCount = 1, .pAttachments = &cba};
    VkStencilOpState stencil = {.failOp = VK_STENCIL_OP_KEEP,
                                .passOp = VK_STENCIL_OP_REPLACE,
                                .depthFailOp = VK_STENCIL_OP_KEEP,
                                .compareOp = VK_COMPARE_OP_EQUAL};
    VkPipelineDepthStencilStateCreateInfo dssi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,
                                                  .depthTestEnable = VK_TRUE,
                                                  .depthWriteEnable = VK_TRUE,
                                                  .depthCompareOp = VK_COMPARE_OP_LESS,
                                                  .stencilTestEnable = VK_TRUE,
                                                  .front = stencil,
                                                  .back = stencil};
    VkDynamicState states[] = {VK_DYNAMIC_STATE_DEPTH_BIAS, VK_DYNAMIC_STATE_STENCIL_COMPARE_MASK,
                               VK_DYNAMIC_STATE_STENCIL_WRITE_MASK, VK_DYNAMIC_STATE_STENCIL_REFERENCE};
    VkPipelineDynamicStateCreateInfo dsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO,
                                            .dynamicStateCount = 4,
                                            .pDynamicStates = states};
    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .pName = "main"},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .pName = "main"}};
    VkShaderModuleCreateInfo sm = {
        .sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, .codeSize = sizeof(depth_vert), .pCode = depth_vert};
    CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[0].module) == VK_SUCCESS);
    sm.codeSize = sizeof(triangle_frag);
    sm.pCode = triangle_frag;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[1].module) == VK_SUCCESS);
    VkGraphicsPipelineCreateInfo gpi = {.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                                        .stageCount = 2,
                                        .pStages = stages,
                                        .pVertexInputState = &vsi,
                                        .pInputAssemblyState = &asi,
                                        .pViewportState = &vpi,
                                        .pRasterizationState = &rsi,
                                        .pMultisampleState = &msi,
                                        .pDepthStencilState = &dssi,
                                        .pColorBlendState = &cbi,
                                        .pDynamicState = &dsi,
                                        .layout = layout,
                                        .renderPass = pass,
                                        .basePipelineIndex = -1};
    VkPipeline pipeline = 0;
    dssi.depthBoundsTestEnable = VK_TRUE;
    CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipeline) == VK_ERROR_FEATURE_NOT_PRESENT && !pipeline);
    dssi.depthBoundsTestEnable = VK_FALSE;
    CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipeline) == VK_SUCCESS);
    vkDestroyShaderModule(device, stages[0].module, NULL);
    vkDestroyShaderModule(device, stages[1].module, NULL);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
    VkClearDepthStencilValue dsClear = {.depth = 0.5f, .stencil = 3};
    VkClearValue colorClear = {.color = {.float32 = {0, 0, 1, 1}}};
    VkRenderPassBeginInfo rpbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                  .renderPass = pass,
                                  .framebuffer = frame,
                                  .renderArea = {.extent = {side, side}},
                                  .clearValueCount = 1,
                                  .pClearValues = &colorClear};
    VkImageMemoryBarrier cb = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                               .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                               .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                               .image = colorImage,
                               .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    // Reject illegal clamp and invalid bounds without invoking the driver.
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdSetDepthBias(command, 0, 1, 0);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdSetDepthBounds(command, 1, 0);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    depth_transition(vkCmdPipelineBarrier, command, depthImage, VK_IMAGE_LAYOUT_UNDEFINED,
                     VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
    VkClearDepthStencilValue badClear = {.depth = 2, .stencil = 3};
    vkCmdClearDepthStencilImage(command, depthImage, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &badClear, 1, &dsRange);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    for (unsigned passNo = 0; passNo < 6; ++passNo) {
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        if (passNo == 0) {
            depth_transition(vkCmdPipelineBarrier, command, depthImage, VK_IMAGE_LAYOUT_UNDEFINED,
                             VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
            vkCmdClearDepthStencilImage(command, depthImage, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &dsClear, 1,
                                        &dsRange);
            depth_transition(vkCmdPipelineBarrier, command, depthImage, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                             VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL);
        } else
            depth_transition(vkCmdPipelineBarrier, command, depthImage,
                             VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                             VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL);
        cb.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        cb.newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        cb.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
        cb.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &cb);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        if (passNo >= 4) {
            VkClearAttachment clear = {.aspectMask = VK_IMAGE_ASPECT_DEPTH_BIT,
                                       .clearValue = {.depthStencil = {0.5f, 0}}};
            VkClearRect rect = {.rect = {.extent = {side, side}}, .layerCount = 1};
            vkCmdClearAttachments(command, 1, &clear, 1, &rect);
            if (passNo == 5) {
                clear.aspectMask = VK_IMAGE_ASPECT_STENCIL_BIT;
                clear.clearValue.depthStencil.stencil = 6;
                vkCmdClearAttachments(command, 1, &clear, 1, &rect);
            }
        }
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        vkCmdSetDepthBias(command, passNo == 0 ? 0 : -1024.0f, 0, 0);
        // Setting bounds itself is legal core recording even with optional
        // depthBounds test disabled. It must not affect the draw.
        vkCmdSetDepthBounds(command, 0.75f, 1.0f);
        vkCmdSetStencilCompareMask(command, VK_STENCIL_FACE_FRONT_AND_BACK, passNo == 2 ? 1 : 255);
        vkCmdSetStencilWriteMask(command, VK_STENCIL_FACE_FRONT_AND_BACK, passNo == 2 ? 15 : 0);
        vkCmdSetStencilReference(command, VK_STENCIL_FACE_FRONT_AND_BACK, passNo == 0 ? 3 : passNo == 1 ? 4 : 5);
        vkCmdDraw(command, 3, 1, 0, 0);
        vkCmdEndRenderPass(command);
        cb.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        cb.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        cb.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        cb.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0,
                             0, NULL, 0, NULL, 1, &cb);
        VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                  .imageExtent = {side, side, 1}};
        vkCmdCopyImageToBuffer(command, colorImage, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback->buffer, 1, &copy);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        if (!(readback->flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = whole_range(readback);
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
        const uint32_t* pixels = (const uint32_t*)((unsigned char*)map + readback->bindOffset);
        unsigned red = 0;
        for (unsigned i = 0; i < side * side; ++i) {
            CHECK(pixels[i] == 0xff0000ffu || pixels[i] == 0xffff0000u);
            red += pixels[i] == 0xff0000ffu;
        }
        CHECK(red == (passNo == 2 || passNo == 4 ? 288u : 0u));
    }
    line("PASS: native depth/stencil clear/load, dynamic depth bias, stencil compare/write/reference and attachment "
         "clears; 0/0/288/0/288/0 red pixels");
    if (seed == 4) {
        line("PASS: SMP owner leaves native depth/stencil image, both framebuffer views and pipeline live");
        return 0;
    }
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyFramebuffer(device, frame, NULL);
    vkDestroyRenderPass(device, pass, NULL);
    vkDestroyImageView(device, views[0], NULL);
    vkDestroyImageView(device, views[1], NULL);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS);
    vkDestroyImage(device, depthImage, NULL);
    api->freeMemory(device, depthMemory, NULL);
    return 0;
}
