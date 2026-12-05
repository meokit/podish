#include "shaders/draw-parameters-spirv.h"
#include "shaders/multiview-spirv.h"
// Actual six-view render pass and per-layer native GPU readback. The
// fragment ViewIndex controls color and the vertex ViewIndex xor
// full minimum InstanceIndex equality controls geometry. No per-layer repeated host draw.
static int multiview_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue, VkCommandPool pool,
                           int drawParameters) {
    LOAD(vkGetPhysicalDeviceMemoryProperties);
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
    LOAD(vkBindBufferMemory);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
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
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdClearDepthStencilImage);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdDraw);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    PFN_vkCreateRenderPass2KHR create2 =
        (PFN_vkCreateRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCreateRenderPass2KHR");
    PFN_vkCmdBeginRenderPass2KHR begin2 =
        (PFN_vkCmdBeginRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCmdBeginRenderPass2KHR");
    PFN_vkCmdNextSubpass2KHR next2 = (PFN_vkCmdNextSubpass2KHR)vkGetDeviceProcAddr(device, "vkCmdNextSubpass2KHR");
    PFN_vkCmdEndRenderPass2KHR end2 = (PFN_vkCmdEndRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCmdEndRenderPass2KHR");
    PFN_vkCmdBeginRenderingKHR beginDynamic =
        (PFN_vkCmdBeginRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdBeginRenderingKHR");
    PFN_vkCmdEndRenderingKHR endDynamic = (PFN_vkCmdEndRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdEndRenderingKHR");
    CHECK(create2 && begin2 && next2 && end2 && beginDynamic && endDynamic);
    enum { Side = 32, Layers = 6, Pixels = Side * Side, Bytes = Pixels * Layers * 4 };
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkImage images[2];
    VkDeviceMemory imageMemory[2];
    VkImageView views[2];
    VkImageSubresourceRange ranges[2] = {{VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, Layers},
                                         {VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, 0, 1, 0, Layers}};
    VkFormat formats[2] = {VK_FORMAT_R8G8B8A8_UNORM, VK_FORMAT_D32_SFLOAT_S8_UINT};
    for (unsigned i = 0; i < 2; i++) {
        VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                                .imageType = VK_IMAGE_TYPE_2D,
                                .format = formats[i],
                                .extent = {Side, Side, 1},
                                .mipLevels = 1,
                                .arrayLayers = Layers,
                                .samples = VK_SAMPLE_COUNT_1_BIT,
                                .tiling = VK_IMAGE_TILING_OPTIMAL,
                                .usage =
                                    i ? VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT
                                      : VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT};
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
                                    .format = formats[i],
                                    .subresourceRange = ranges[i]};
        CHECK(vkCreateImageView(device, &vi, NULL, &views[i]) == VK_SUCCESS);
    }
    VkBuffer readback;
    VkBufferCreateInfo bi = {
        .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = Bytes, .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    CHECK(vkCreateBuffer(device, &bi, NULL, &readback) == VK_SUCCESS);
    VkMemoryRequirements req;
    vkGetBufferMemoryRequirements(device, readback, &req);
    uint32_t type = 0;
    while (type < mp.memoryTypeCount && (!(req.memoryTypeBits & (1u << type)) ||
                                         !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
        type++;
    CHECK(type < mp.memoryTypeCount);
    VkMemoryPropertyFlags flags = mp.memoryTypes[type].propertyFlags;
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    VkDeviceMemory memory;
    CHECK(vkAllocateMemory(device, &ai, NULL, &memory) == VK_SUCCESS);
    CHECK(vkBindBufferMemory(device, readback, memory, 0) == VK_SUCCESS);

    VkShaderModule modules[3];
    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = drawParameters ? sizeof(draw_parameters_vert) : sizeof(multiview_vert),
                                   .pCode = drawParameters ? draw_parameters_vert : multiview_vert};
    CHECK(vkCreateShaderModule(device, &sm, NULL, &modules[0]) == VK_SUCCESS);
    sm.codeSize = sizeof(multiview_frag);
    sm.pCode = multiview_frag;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &modules[1]) == VK_SUCCESS);
    sm.codeSize = sizeof(multiview_table_frag);
    sm.pCode = multiview_table_frag;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &modules[2]) == VK_SUCCESS);
    VkPipelineLayoutCreateInfo li = {.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &li, NULL, &layout) == VK_SUCCESS);
    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .module = modules[0],
                                                  .pName = "main"},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .module = modules[1],
                                                  .pName = "main"}};
    VkPipelineVertexInputStateCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo assembly = {.sType =
                                                           VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                       .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport viewport = {.width = Side, .height = Side, .maxDepth = 1};
    VkRect2D rect = {.extent = {Side, Side}};
    VkPipelineViewportStateCreateInfo vp = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                            .viewportCount = 1,
                                            .pViewports = &viewport,
                                            .scissorCount = 1,
                                            .pScissors = &rect};
    VkPipelineRasterizationStateCreateInfo raster = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO, .lineWidth = 1};
    VkPipelineMultisampleStateCreateInfo ms = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                               .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
    VkPipelineDepthStencilStateCreateInfo depth = {.sType = VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,
                                                   .depthTestEnable = VK_TRUE,
                                                   .depthCompareOp = VK_COMPARE_OP_LESS};
    VkPipelineColorBlendAttachmentState cba = {.colorWriteMask = 15};
    VkPipelineColorBlendStateCreateInfo blend = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, .attachmentCount = 1, .pAttachments = &cba};
    VkGraphicsPipelineCreateInfo pipelineInfo = {.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                                                 .stageCount = 2,
                                                 .pStages = stages,
                                                 .pVertexInputState = &vi,
                                                 .pInputAssemblyState = &assembly,
                                                 .pViewportState = &vp,
                                                 .pRasterizationState = &raster,
                                                 .pMultisampleState = &ms,
                                                 .pDepthStencilState = &depth,
                                                 .pColorBlendState = &blend,
                                                 .layout = layout,
                                                 .basePipelineIndex = -1};
    VkAttachmentDescription attachments[2] = {{.format = formats[0],
                                               .samples = VK_SAMPLE_COUNT_1_BIT,
                                               .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                               .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                               .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                                               .stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                               .initialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                               .finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL},
                                              {.format = formats[1],
                                               .samples = VK_SAMPLE_COUNT_1_BIT,
                                               .loadOp = VK_ATTACHMENT_LOAD_OP_LOAD,
                                               .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                               .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_LOAD,
                                               .stencilStoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                                               .initialLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                                               .finalLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL}};
    VkAttachmentReference color = {0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL},
                          ds = {1, VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL};
    VkSubpassDescription sub = {.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                .colorAttachmentCount = 1,
                                .pColorAttachments = &color,
                                .pDepthStencilAttachment = &ds};
    uint32_t mask = 0x3f, correlation = 0x3f;
    VkRenderPassMultiviewCreateInfo mv = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_MULTIVIEW_CREATE_INFO,
                                          .subpassCount = 1,
                                          .pViewMasks = &mask,
                                          .correlationMaskCount = 1,
                                          .pCorrelationMasks = &correlation};
    VkRenderPassCreateInfo rp = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                 .pNext = &mv,
                                 .attachmentCount = 2,
                                 .pAttachments = attachments,
                                 .subpassCount = 1,
                                 .pSubpasses = &sub};
    VkCommandBufferAllocateInfo ca = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    // First full mask, then a noncontiguous subset with flipped InstanceIndex.
    // Unselected layers must retain their earlier contents exactly.
    for (unsigned passNo = 0; passNo < 5; passNo++) {
        mask = passNo == 0 ? 0x3f : passNo == 1 ? 0x21 : passNo == 2 ? 0x12 : passNo == 3 ? 0x0c : 0x3f;
        correlation = mask;
        VkRenderPass pass = VK_NULL_HANDLE;
        const int dynamic = passNo >= 3;
        const int loadOnly = passNo == 4;
        const int twoSubpasses = passNo == 2;
        if (passNo == 0) {
#ifdef PODISH_VK_DIRECT_PROMOTED
            uint32_t validMask = mask;
            mask = 0x40;
            CHECK(vkCreateRenderPass(device, &rp, NULL, &pass) != VK_SUCCESS);
            mask = validMask;
#endif
            CHECK(vkCreateRenderPass(device, &rp, NULL, &pass) == VK_SUCCESS);
        } else if (!dynamic) {
            VkAttachmentDescription2 att[2] = {0};
            for (unsigned i = 0; i < 2; i++) {
                att[i] = (VkAttachmentDescription2){.sType = VK_STRUCTURE_TYPE_ATTACHMENT_DESCRIPTION_2,
                                                    .format = attachments[i].format,
                                                    .samples = attachments[i].samples,
                                                    .loadOp = attachments[i].loadOp,
                                                    .storeOp = attachments[i].storeOp,
                                                    .stencilLoadOp = attachments[i].stencilLoadOp,
                                                    .stencilStoreOp = attachments[i].stencilStoreOp,
                                                    .initialLayout = attachments[i].initialLayout,
                                                    .finalLayout = attachments[i].finalLayout};
            }
            VkAttachmentReference2 color2 = {.sType = VK_STRUCTURE_TYPE_ATTACHMENT_REFERENCE_2,
                                             .attachment = 0,
                                             .layout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                             .aspectMask = VK_IMAGE_ASPECT_COLOR_BIT};
            VkAttachmentReference2 ds2 = {.sType = VK_STRUCTURE_TYPE_ATTACHMENT_REFERENCE_2,
                                          .attachment = 1,
                                          .layout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                                          .aspectMask = VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT};
            VkSubpassDescription2 sub2[2] = {{.sType = VK_STRUCTURE_TYPE_SUBPASS_DESCRIPTION_2,
                                              .pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                              .viewMask = twoSubpasses ? 0x2 : mask,
                                              .colorAttachmentCount = 1,
                                              .pColorAttachments = &color2,
                                              .pDepthStencilAttachment = twoSubpasses ? NULL : &ds2},
                                             {.sType = VK_STRUCTURE_TYPE_SUBPASS_DESCRIPTION_2,
                                              .pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                              .viewMask = 0x10,
                                              .colorAttachmentCount = 1,
                                              .pColorAttachments = &color2}};
            VkSubpassDependency2 dep2 = {
                .sType = VK_STRUCTURE_TYPE_SUBPASS_DEPENDENCY_2,
                .srcSubpass = 0,
                .dstSubpass = 1,
                .srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                .dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                .srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                .dependencyFlags = VK_DEPENDENCY_BY_REGION_BIT | VK_DEPENDENCY_DEVICE_GROUP_BIT};
            VkRenderPassCreateInfo2 r2 = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO_2,
                                          .attachmentCount = twoSubpasses ? 1 : 2,
                                          .pAttachments = att,
                                          .subpassCount = twoSubpasses ? 2 : 1,
                                          .pSubpasses = sub2,
                                          .dependencyCount = twoSubpasses ? 1 : 0,
                                          .pDependencies = twoSubpasses ? &dep2 : NULL,
                                          .correlatedViewMaskCount = 1,
                                          .pCorrelatedViewMasks = &mask};
#ifdef PODISH_VK_DIRECT_PROMOTED
            att[0].pNext = &att[0];
            CHECK(create2(device, &r2, NULL, &pass) != VK_SUCCESS);
            att[0].pNext = NULL;
#endif
            CHECK(create2(device, &r2, NULL, &pass) == VK_SUCCESS);
        }
        VkFramebufferCreateInfo fi = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                      .renderPass = pass,
                                      .attachmentCount = twoSubpasses ? 1 : 2,
                                      .pAttachments = views,
                                      .width = Side,
                                      .height = Side,
                                      .layers = 1};
        VkFramebuffer frame = VK_NULL_HANDLE;
        if (!dynamic)
            CHECK(vkCreateFramebuffer(device, &fi, NULL, &frame) == VK_SUCCESS);
        pipelineInfo.renderPass = pass;
        VkPipelineRenderingCreateInfo rendering = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO,
                                                   .viewMask = mask,
                                                   .colorAttachmentCount = 1,
                                                   .pColorAttachmentFormats = &formats[0]};
        pipelineInfo.pNext = dynamic ? &rendering : NULL;
        pipelineInfo.pDepthStencilState = twoSubpasses || dynamic ? NULL : &depth;
        pipelineInfo.subpass = 0;
        stages[1].module = modules[passNo ? 2 : 1];
        VkPipeline pipeline, second = VK_NULL_HANDLE;
        CHECK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &pipelineInfo, NULL, &pipeline) == VK_SUCCESS);
        if (twoSubpasses) {
            pipelineInfo.subpass = 1;
            CHECK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &pipelineInfo, NULL, &second) == VK_SUCCESS);
        }
        VkCommandBuffer cmd;
        CHECK(vkAllocateCommandBuffers(device, &ca, &cmd) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        const VkPipelineStageFlags dsStage =
            VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
        const VkAccessFlags dsAccess =
            VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
        VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                        .srcAccessMask = passNo ? dsAccess : 0,
                                        .dstAccessMask = passNo ? dsAccess : VK_ACCESS_TRANSFER_WRITE_BIT,
                                        .oldLayout = passNo ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
                                                            : VK_IMAGE_LAYOUT_UNDEFINED,
                                        .newLayout = passNo ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
                                                            : VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .image = images[1],
                                        .subresourceRange = ranges[1]};
        vkCmdPipelineBarrier(cmd, passNo ? dsStage : VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                             passNo ? dsStage : VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1, &barrier);
        if (!passNo) {
            VkClearDepthStencilValue clear = {.depth = .5f, .stencil = 0};
            vkCmdClearDepthStencilImage(cmd, images[1], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clear, 1, &ranges[1]);
            barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            barrier.newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
            barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            barrier.dstAccessMask = dsAccess;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, dsStage, 0, 0, NULL, 0, NULL, 1, &barrier);
        }
        barrier.image = images[0];
        barrier.subresourceRange = ranges[0];
        barrier.oldLayout = passNo ? VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL : VK_IMAGE_LAYOUT_UNDEFINED;
        barrier.newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        barrier.srcAccessMask = passNo ? VK_ACCESS_TRANSFER_READ_BIT : 0;
        barrier.dstAccessMask = loadOnly ? VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT
                                         : VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        vkCmdPipelineBarrier(cmd, passNo ? VK_PIPELINE_STAGE_TRANSFER_BIT : VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                             VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0, NULL, 0, NULL, 1, &barrier);
        VkClearValue clear = {.color.float32 = {1, 1, 1, 1}};
        VkDeviceGroupRenderPassBeginInfo groupRender = {.sType = VK_STRUCTURE_TYPE_DEVICE_GROUP_RENDER_PASS_BEGIN_INFO,
                                                        .deviceMask = 1,
                                                        .deviceRenderAreaCount = 1,
                                                        .pDeviceRenderAreas = &rect};
        VkRenderPassBeginInfo rbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                     .pNext = &groupRender,
                                     .renderPass = pass,
                                     .framebuffer = frame,
                                     .renderArea = rect,
                                     .clearValueCount = 1,
                                     .pClearValues = &clear};
        VkSubpassBeginInfo sb = {.sType = VK_STRUCTURE_TYPE_SUBPASS_BEGIN_INFO, .contents = VK_SUBPASS_CONTENTS_INLINE};
        VkSubpassEndInfo se = {.sType = VK_STRUCTURE_TYPE_SUBPASS_END_INFO};
        if (passNo == 0)
            vkCmdBeginRenderPass(cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);
        else if (dynamic) {
            VkRenderingAttachmentInfo att = {.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                                             .imageView = views[0],
                                             .imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                             .loadOp =
                                                 loadOnly ? VK_ATTACHMENT_LOAD_OP_LOAD : VK_ATTACHMENT_LOAD_OP_CLEAR,
                                             .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                             .clearValue = clear};
            VkRenderingInfo ri = {.sType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                                  .pNext = &groupRender,
                                  .renderArea = rect,
                                  .layerCount = 1,
                                  .viewMask = mask,
                                  .colorAttachmentCount = 1,
                                  .pColorAttachments = &att};
            beginDynamic(cmd, &ri);
        } else
            begin2(cmd, &rbi, &sb);
        if (!loadOnly)
            vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        // Test the minimum required maxMultiviewInstanceIndex, not a
        // fabricated large property with a firstInstance=0-only draw.
        if (!loadOnly)
            vkCmdDraw(cmd, 3, 1, 0, passNo ? 0 : ((1u << 27) - 1));
        if (twoSubpasses) {
            next2(cmd, &sb, &se);
            vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, second);
            vkCmdDraw(cmd, 3, 1, 0, 0);
        }
        if (passNo == 0)
            vkCmdEndRenderPass(cmd);
        else if (dynamic)
            endDynamic(cmd);
        else
            end2(cmd, &se);
        barrier.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        barrier.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0,
                             NULL, 0, NULL, 1, &barrier);
        VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, Layers},
                                  .imageExtent = {Side, Side, 1}};
        vkCmdCopyImageToBuffer(cmd, images[0], VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &copy);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        void* map = NULL;
        CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS && map);
        if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory, .size = VK_WHOLE_SIZE};
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
        for (unsigned layer = 0; layer < Layers; layer++) {
            uint32_t expected =
                0xff000000u | ((layer & 1) ? 0xff : 0) | ((layer & 2) ? 0xff00 : 0) | ((layer & 4) ? 0xff0000 : 0);
            unsigned colored = 0, sumX = 0;
            for (unsigned pixel = 0; pixel < Pixels; pixel++) {
                uint32_t value = ((uint32_t*)map)[layer * Pixels + pixel];
                CHECK(value == expected || value == 0xffffffffu);
                if (value == expected) {
                    colored++;
                    sumX += pixel % Side;
                }
            }
            CHECK(colored == 288);
            unsigned highInstance =
                !((passNo >= 1 && (0x21 & (1u << layer))) || (passNo >= 2 && (0x12 & (1u << layer))) ||
                  (passNo >= 3 && (0x0c & (1u << layer))));
            int right = ((layer ^ highInstance) & 1) != 0;
            CHECK(right ? 2 * sumX > colored * (Side - 1) : 2 * sumX < colored * (Side - 1));
        }
        vkUnmapMemory(device, memory);
        vkFreeCommandBuffers(device, pool, 1, &cmd);
#ifdef PODISH_VK_DIRECT_PROMOTED
        if (dynamic) {
            CHECK(vkAllocateCommandBuffers(device, &ca, &cmd) == VK_SUCCESS);
            CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
            VkRenderingInfo bad = {.sType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                                   .flags = VK_RENDERING_SUSPENDING_BIT,
                                   .renderArea = rect,
                                   .layerCount = 1,
                                   .viewMask = mask,
                                   .colorAttachmentCount = 1};
            beginDynamic(cmd, &bad);
            CHECK(vkEndCommandBuffer(cmd) != VK_SUCCESS);
            vkFreeCommandBuffers(device, pool, 1, &cmd);
        }
#endif
        if (second)
            vkDestroyPipeline(device, second, NULL);
        vkDestroyPipeline(device, pipeline, NULL);
        if (!dynamic) {
            vkDestroyFramebuffer(device, frame, NULL);
            vkDestroyRenderPass(device, pass, NULL);
        }
    }
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyShaderModule(device, modules[2], NULL);
    for (unsigned i = 0; i < 2; i++) {
        vkDestroyShaderModule(device, modules[i], NULL);
        vkDestroyImageView(device, views[i], NULL);
        vkDestroyImage(device, images[i], NULL);
        vkFreeMemory(device, imageMemory[i], NULL);
    }
    vkDestroyBuffer(device, readback, NULL);
    vkFreeMemory(device, memory, NULL);
    if (drawParameters)
        line("PASS: actual native BaseVertex, DrawIndex and nonzero BaseInstance shader builtins, multiview GPU pixel "
             "positions");
    line("PASS: real six-view multiview color/depth GPU draw, ViewIndex vertex+fragment, max instance index, "
         "noncontiguous mask preserves other layers");
    line("PASS: actual RenderPass2 color/depth and two-subpass distinct view masks, all four KHR commands");
    line("PASS: dynamic rendering multiview 0x0c, prior layers retained; full LOAD/STORE preserves all pixels");
    return 0;
}
