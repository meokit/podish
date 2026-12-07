#include <stdio.h>

// Positive-height Vulkan viewport: NDC (-.75,-.75), (.75,-.75),
// (0,.75) maps to pixel-space (4,4), (28,4), (16,28).
// Check pixel centers, not just the invariant 288-red population. Neither
// a vertically flipped copy nor an x/y transpose can pass this oracle.
// Distinct corner colors also detect horizontal reflection, row/pitch
// confusion and channel-order errors. Alternate the upper corners on frame
// 1 so the expected image distinguishes publications, including LOAD.
static uint32_t stock_native_corner(unsigned x, unsigned y, int alternate) {
    if (y < 16)
        return ((x < 16) != !!alternate) ? 0xffff0000u : 0xff00ff00u; // blue/green
    return x < 16 ? 0xff00ffffu : 0xffffff00u;                        // yellow/cyan
}

static int stock_native_triangle_rows(const void* pixels, unsigned pitch, int alternate, int negativeViewport) {
    unsigned red = 0;
    for (unsigned y = 0; y < 32; ++y) {
        for (unsigned x = 0; x < 32; ++x) {
            // Coordinates are expressed in quarter pixels to avoid floating
            // point or edge-rounding ambiguity. No sample lies on an edge.
            unsigned px4 = 4 * x + 2, py4 = 4 * (negativeViewport ? 31 - y : y) + 2;
            int inside = py4 > 16 && py4 < 112 && 2 * px4 > 32 + py4 - 16 && 2 * px4 < 224 - (py4 - 16);
            uint32_t actual;
            memcpy(&actual, (const unsigned char*)pixels + y * pitch + x * 4, 4);
            uint32_t expected = inside ? 0xff0000ffu : stock_native_corner(x, y, alternate);
            if (actual != expected) {
                fprintf(stderr, "FAIL Vulkan row order at (%u,%u): got %#x expected %#x\n", x, y, actual, expected);
                return 0;
            }
            red += inside;
        }
    }
    return red == 288;
}

// Actual application-side Vulkan calls through Android's stock loader.
// Imported optimal color attachment; implicit present layout transition.
static int stock_native_draw(void* loader, VkDevice device, VkQueue queue, VkCommandPool pool, VkImage image,
                             int preserve, int alternate, int viewportMode) {
    enum { Side = 32 };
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
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdClearAttachments);
    LOAD(vkCmdSetViewport);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdDraw);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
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
                                          .loadOp = preserve ? VK_ATTACHMENT_LOAD_OP_LOAD : VK_ATTACHMENT_LOAD_OP_CLEAR,
                                          .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                          .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                                          .stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                          .initialLayout =
                                              preserve ? VK_IMAGE_LAYOUT_PRESENT_SRC_KHR : VK_IMAGE_LAYOUT_UNDEFINED,
                                          .finalLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR};
    VkAttachmentReference ref = {0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription sub = {
        .pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS, .colorAttachmentCount = 1, .pColorAttachments = &ref};
    VkSubpassDependency dependency = {.srcSubpass = VK_SUBPASS_EXTERNAL,
                                      .dstSubpass = 0,
                                      .srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                                      .dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                                      .dstAccessMask =
                                          VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT | VK_ACCESS_COLOR_ATTACHMENT_READ_BIT};
    VkRenderPassCreateInfo rci = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                  .attachmentCount = 1,
                                  .pAttachments = &attachment,
                                  .subpassCount = 1,
                                  .pSubpasses = &sub,
                                  .dependencyCount = 1,
                                  .pDependencies = &dependency};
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
    VkPipelineLayoutCreateInfo lci = {.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    VkPipelineLayout layout = 0;
    CHECK(vkCreatePipelineLayout(device, &lci, NULL, &layout) == VK_SUCCESS);
    VkPipelineVertexInputStateCreateInfo vsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo asi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                  .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    // Mode 1: negative static viewport, mode 2: negative dynamic viewport.
    // Clear rectangles remain in ordinary framebuffer coordinates.
    VkViewport viewport = {
        .y = viewportMode ? Side : 0, .width = Side, .height = viewportMode ? -Side : Side, .maxDepth = 1};
    VkDynamicState viewportState = VK_DYNAMIC_STATE_VIEWPORT;
    VkPipelineDynamicStateCreateInfo dynamic = {.sType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO,
                                                .dynamicStateCount = 1,
                                                .pDynamicStates = &viewportState};
    VkRect2D scissor = {.extent = {Side, Side}};
    VkPipelineViewportStateCreateInfo vpi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                             .viewportCount = 1,
                                             .pViewports = &viewport,
                                             .scissorCount = 1,
                                             .pScissors = &scissor};
    VkPipelineRasterizationStateCreateInfo rsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                                                  .lineWidth = 1};
    VkPipelineMultisampleStateCreateInfo msi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                                .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
    VkPipelineColorBlendAttachmentState cba = {.colorWriteMask = 15};
    VkPipelineColorBlendStateCreateInfo cbi = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, .attachmentCount = 1, .pAttachments = &cba};
    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .pName = "main"},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .pName = "main"}};
    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = sizeof(triangle_vert),
                                   .pCode = triangle_vert};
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
                                        .pDynamicState = viewportMode == 2 ? &dynamic : NULL,
                                        .pRasterizationState = &rsi,
                                        .pMultisampleState = &msi,
                                        .pColorBlendState = &cbi,
                                        .layout = layout,
                                        .renderPass = pass,
                                        .basePipelineIndex = -1};
    VkPipeline pipeline = 0;
    CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipeline) == VK_SUCCESS);
    vkDestroyShaderModule(device, stages[0].module, NULL);
    vkDestroyShaderModule(device, stages[1].module, NULL);
    VkCommandBufferAllocateInfo cai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                       .commandPool = pool,
                                       .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                       .commandBufferCount = 1};
    VkCommandBuffer cmd = NULL;
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
                                      .flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT};
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    VkClearValue clear = {.color = {.float32 = {0, 0, 0, 1}}};
    VkRenderPassBeginInfo rpbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                  .renderPass = pass,
                                  .framebuffer = frame,
                                  .renderArea = {.extent = {Side, Side}},
                                  .clearValueCount = preserve ? 0 : 1,
                                  .pClearValues = &clear};
    vkCmdBeginRenderPass(cmd, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
    if (viewportMode == 2)
        vkCmdSetViewport(cmd, 0, 1, &viewport);
    if (!preserve) {
        for (unsigned y = 0; y < Side; y += Side / 2)
            for (unsigned x = 0; x < Side; x += Side / 2) {
                uint32_t rgba = stock_native_corner(x, y, alternate);
                VkClearAttachment quadrant = {.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                                              .colorAttachment = 0,
                                              .clearValue.color.float32 = {(rgba & 255u) / 255.0f,
                                                                           ((rgba >> 8) & 255u) / 255.0f,
                                                                           ((rgba >> 16) & 255u) / 255.0f, 1}};
                VkClearRect rect = {.rect = {{(int32_t)x, (int32_t)y}, {Side / 2, Side / 2}}, .layerCount = 1};
                vkCmdClearAttachments(cmd, 1, &quadrant, 1, &rect);
            }
        vkCmdDraw(cmd, 3, 1, 0, 0);
    }
    vkCmdEndRenderPass(cmd);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
#ifdef PODISH_VK_STOCK_SYNC2_PRESENT
    LOAD(vkGetDeviceProcAddr);
    PFN_vkQueueSubmit2KHR submit2 = (PFN_vkQueueSubmit2KHR)vkGetDeviceProcAddr(device, "vkQueueSubmit2KHR");
    CHECK(submit2);
    VkCommandBufferSubmitInfo command = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO, .commandBuffer = cmd};
    VkSubmitInfo2 submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2, .commandBufferInfoCount = 1, .pCommandBufferInfos = &command};
    CHECK(submit2(queue, 1, &submit, 0) == VK_SUCCESS);
#else
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
#endif
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyFramebuffer(device, frame, NULL);
    vkDestroyRenderPass(device, pass, NULL);
    vkDestroyImageView(device, view, NULL);
    return 0;
}
