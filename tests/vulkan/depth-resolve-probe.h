// Native multisample depth/stencil resolve; the later fixed-function
// depth+stencil tests depend on both resolved aspects, not color alone.
#include "shaders/depth-spirv.h"
#ifndef PODISH_VK_STOCK_DRAW
#include "shaders/triangle-spirv.h"
#endif
static int depth_resolve_case(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                              VkCommandPool pool, VkResolveModeFlagBits depthMode, VkResolveModeFlagBits stencilMode,
                              int dynamicResolve, VkFormat depthFormat) {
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
    LOAD(vkCmdClearAttachments);
    LOAD(vkGetPhysicalDeviceImageFormatProperties);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdDraw);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    PFN_vkCreateRenderPass2KHR create2 =
        (PFN_vkCreateRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCreateRenderPass2KHR");
    PFN_vkCmdBeginRenderPass2KHR begin2 =
        (PFN_vkCmdBeginRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCmdBeginRenderPass2KHR");
    PFN_vkCmdEndRenderPass2KHR end2 = (PFN_vkCmdEndRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCmdEndRenderPass2KHR");
    PFN_vkCmdBeginRenderingKHR beginRendering =
        (PFN_vkCmdBeginRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdBeginRenderingKHR");
    PFN_vkCmdEndRenderingKHR endRendering =
        (PFN_vkCmdEndRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdEndRenderingKHR");
    CHECK(create2 && begin2 && end2 && beginRendering && endRendering);
    enum { Side = 32, Layers = 1, Pixels = Side * Side, Bytes = Pixels * Layers * 4 };
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    const bool depthOnly = depthFormat != VK_FORMAT_D32_SFLOAT_S8_UINT;
    const VkImageAspectFlags depthAspect = VK_IMAGE_ASPECT_DEPTH_BIT | (depthOnly ? 0 : VK_IMAGE_ASPECT_STENCIL_BIT);
    if (depthOnly) {
        VkImageFormatProperties ip;
        if (vkGetPhysicalDeviceImageFormatProperties(
                physical, depthFormat, VK_IMAGE_TYPE_2D, VK_IMAGE_TILING_OPTIMAL,
                VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, 0, &ip) != VK_SUCCESS ||
            !(ip.sampleCounts & VK_SAMPLE_COUNT_4_BIT)) {
            line(depthFormat == VK_FORMAT_D16_UNORM ? "SKIP: native D16 4x depth unavailable"
                                                    : "SKIP: native D32 4x depth unavailable");
            return 0;
        }
    }
    VkImage images[4];
    VkDeviceMemory imageMemory[4];
    VkImageView views[4];
    VkImageSubresourceRange ranges[4] = {{VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, Layers},
                                         {depthAspect, 0, 1, 0, Layers},
                                         {depthAspect, 0, 1, 0, Layers},
                                         {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, Layers}};
    VkFormat formats[4] = {VK_FORMAT_R8G8B8A8_UNORM, depthFormat, depthFormat, VK_FORMAT_R8G8B8A8_UNORM};
    for (unsigned i = 0; i < 4; i++) {
        VkImageCreateInfo ci = {
            .sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
            .imageType = VK_IMAGE_TYPE_2D,
            .format = formats[i],
            .extent = {Side, Side, 1},
            .mipLevels = 1,
            .arrayLayers = Layers,
            .samples = i < 2 ? VK_SAMPLE_COUNT_4_BIT : VK_SAMPLE_COUNT_1_BIT,
            .tiling = VK_IMAGE_TILING_OPTIMAL,
            .usage = i == 1 || i == 2
                         ? VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT
                         : VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | (i == 3 ? VK_IMAGE_USAGE_TRANSFER_SRC_BIT : 0)};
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
                                    .viewType = VK_IMAGE_VIEW_TYPE_2D,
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

    VkShaderModule modules[2];
    VkShaderModuleCreateInfo sm = {
        .sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, .codeSize = sizeof(depth_vert), .pCode = depth_vert};
    CHECK(vkCreateShaderModule(device, &sm, NULL, &modules[0]) == VK_SUCCESS);
    sm.codeSize = sizeof(triangle_frag);
    sm.pCode = triangle_frag;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &modules[1]) == VK_SUCCESS);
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
    VkPipelineDepthStencilStateCreateInfo depth = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,
        .depthTestEnable = VK_TRUE,
        .depthCompareOp = depthOnly ? VK_COMPARE_OP_LESS : VK_COMPARE_OP_EQUAL,
        .stencilTestEnable = !depthOnly,
        .front = {.compareOp = VK_COMPARE_OP_EQUAL, .compareMask = 255, .reference = stencilMode ? 3 : 7},
        .back = {.compareOp = VK_COMPARE_OP_EQUAL, .compareMask = 255, .reference = stencilMode ? 3 : 7}};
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
    VkAttachmentDescription2 attachments[3] = {0};
    for (unsigned i = 0; i < 3; ++i) {
        attachments[i] = (VkAttachmentDescription2){
            .sType = VK_STRUCTURE_TYPE_ATTACHMENT_DESCRIPTION_2,
            .format = formats[i],
            .samples = i < 2 ? VK_SAMPLE_COUNT_4_BIT : VK_SAMPLE_COUNT_1_BIT,
            .loadOp = i ? VK_ATTACHMENT_LOAD_OP_LOAD : VK_ATTACHMENT_LOAD_OP_CLEAR,
            .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
            .stencilLoadOp = i && !depthOnly ? VK_ATTACHMENT_LOAD_OP_LOAD : VK_ATTACHMENT_LOAD_OP_DONT_CARE,
            .stencilStoreOp = i && !depthOnly ? VK_ATTACHMENT_STORE_OP_STORE : VK_ATTACHMENT_STORE_OP_DONT_CARE,
            .initialLayout =
                i ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL : VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
            .finalLayout =
                i ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL : VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    }
    VkAttachmentReference2 color = {.sType = VK_STRUCTURE_TYPE_ATTACHMENT_REFERENCE_2,
                                    .attachment = 0,
                                    .layout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                    .aspectMask = VK_IMAGE_ASPECT_COLOR_BIT};
    VkAttachmentReference2 ds = {.sType = VK_STRUCTURE_TYPE_ATTACHMENT_REFERENCE_2,
                                 .attachment = 1,
                                 .layout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                                 .aspectMask = depthAspect};
    VkAttachmentReference2 target = ds;
    target.attachment = 2;
    VkSubpassDescriptionDepthStencilResolve resolve = {.sType =
                                                           VK_STRUCTURE_TYPE_SUBPASS_DESCRIPTION_DEPTH_STENCIL_RESOLVE,
                                                       .depthResolveMode = VK_RESOLVE_MODE_SAMPLE_ZERO_BIT,
                                                       .stencilResolveMode = VK_RESOLVE_MODE_SAMPLE_ZERO_BIT,
                                                       .pDepthStencilResolveAttachment = &target};
    VkSubpassDescription2 sub = {.sType = VK_STRUCTURE_TYPE_SUBPASS_DESCRIPTION_2,
                                 .pNext = &resolve,
                                 .pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                 .colorAttachmentCount = 1,
                                 .pColorAttachments = &color,
                                 .pDepthStencilAttachment = &ds};
    VkRenderPassCreateInfo2 rp = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO_2,
                                  .attachmentCount = 3,
                                  .pAttachments = attachments,
                                  .subpassCount = 1,
                                  .pSubpasses = &sub};
    VkRenderPass pass[2];
#ifdef PODISH_VK_DIRECT_PROMOTED
    resolve.stencilResolveMode = VK_RESOLVE_MODE_AVERAGE_BIT;
    CHECK(create2(device, &rp, NULL, &pass[0]) != VK_SUCCESS);
    resolve.stencilResolveMode = depthOnly ? VK_RESOLVE_MODE_NONE : VK_RESOLVE_MODE_SAMPLE_ZERO_BIT;
    target.attachment = 1;
    CHECK(create2(device, &rp, NULL, &pass[0]) != VK_SUCCESS);
    target.attachment = 2;
#endif
    resolve.depthResolveMode = depthMode;
    resolve.stencilResolveMode = stencilMode;
    CHECK(create2(device, &rp, NULL, &pass[0]) == VK_SUCCESS);
    sub.pNext = NULL;
    attachments[0].samples = VK_SAMPLE_COUNT_1_BIT;
    attachments[1].samples = VK_SAMPLE_COUNT_1_BIT;
    rp.attachmentCount = 2;
    CHECK(create2(device, &rp, NULL, &pass[1]) == VK_SUCCESS);
    VkFramebuffer frames[2];
    VkFramebufferCreateInfo fi = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                  .renderPass = pass[0],
                                  .attachmentCount = 3,
                                  .pAttachments = views,
                                  .width = Side,
                                  .height = Side,
                                  .layers = 1};
    CHECK(vkCreateFramebuffer(device, &fi, NULL, &frames[0]) == VK_SUCCESS);
    VkImageView testViews[2] = {views[3], views[2]};
    fi.renderPass = pass[1];
    fi.attachmentCount = 2;
    fi.pAttachments = testViews;
    CHECK(vkCreateFramebuffer(device, &fi, NULL, &frames[1]) == VK_SUCCESS);
    VkFormat rgba = VK_FORMAT_R8G8B8A8_UNORM;
    VkPipelineRenderingCreateInfo rendering = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO,
                                               .colorAttachmentCount = 1,
                                               .pColorAttachmentFormats = &rgba,
                                               .depthAttachmentFormat = depthFormat,
                                               .stencilAttachmentFormat =
                                                   depthOnly ? VK_FORMAT_UNDEFINED : depthFormat};
    pipelineInfo.renderPass = VK_NULL_HANDLE;
    pipelineInfo.pNext = &rendering;
    VkPipeline pipeline;
    CHECK(vkCreateGraphicsPipelines(device, 0, 1, &pipelineInfo, NULL, &pipeline) == VK_SUCCESS);
    VkCommandBufferAllocateInfo ca = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkCommandBuffer cmd;
    CHECK(vkAllocateCommandBuffers(device, &ca, &cmd) == VK_SUCCESS);
    for (unsigned stage = 0; stage < 2; ++stage) {
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        VkPipelineStageFlags dsStage = VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT |
                                       VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT |
                                       VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
        VkAccessFlags dsAccess = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT |
                                 VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT | VK_ACCESS_COLOR_ATTACHMENT_READ_BIT |
                                 VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED};
        for (unsigned i = 1; i <= 2; ++i) {
            if (stage && i == 1)
                continue;
            barrier.image = images[i];
            barrier.subresourceRange = ranges[i];
            barrier.oldLayout = stage ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL : VK_IMAGE_LAYOUT_UNDEFINED;
            barrier.newLayout =
                stage ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL : VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            barrier.srcAccessMask = stage ? dsAccess : 0;
            barrier.dstAccessMask = stage ? dsAccess : VK_ACCESS_TRANSFER_WRITE_BIT;
            vkCmdPipelineBarrier(cmd, stage ? dsStage : VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                                 stage ? dsStage : VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1, &barrier);
            if (!stage) {
                VkClearDepthStencilValue clear = {.depth = i == 1 ? (depthOnly ? .75f : .5f) : .1f,
                                                  .stencil = i == 1 ? 3 : 7};
                vkCmdClearDepthStencilImage(cmd, images[i], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clear, 1,
                                            &ranges[i]);
                barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                barrier.newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
                barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
                barrier.dstAccessMask = dsAccess;
                vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, dsStage, 0, 0, NULL, 0, NULL, 1, &barrier);
            }
        }
        barrier.image = images[stage ? 3 : 0];
        barrier.subresourceRange = ranges[stage ? 3 : 0];
        barrier.oldLayout = stage && dynamicResolve ? VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL : VK_IMAGE_LAYOUT_UNDEFINED;
        barrier.newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        barrier.srcAccessMask = stage && dynamicResolve ? VK_ACCESS_TRANSFER_READ_BIT : 0;
        barrier.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        vkCmdPipelineBarrier(
            cmd, stage && dynamicResolve ? VK_PIPELINE_STAGE_TRANSFER_BIT : VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
            VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0, NULL, 0, NULL, 1, &barrier);
        VkClearValue clear = {.color.float32 = {0, 0, 1, 1}};
        VkRenderPassBeginInfo rbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                     .renderPass = pass[stage],
                                     .framebuffer = frames[stage],
                                     .renderArea = rect,
                                     .clearValueCount = 1,
                                     .pClearValues = &clear};
        VkSubpassBeginInfo sb = {.sType = VK_STRUCTURE_TYPE_SUBPASS_BEGIN_INFO};
        VkSubpassEndInfo se = {.sType = VK_STRUCTURE_TYPE_SUBPASS_END_INFO};
        if (!stage && dynamicResolve) {
            barrier.image = images[3];
            barrier.subresourceRange = ranges[3];
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                                 0, 0, NULL, 0, NULL, 1, &barrier);
        }
        if (stage || dynamicResolve) {
            VkRenderingAttachmentInfo colorAtt = {.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                                                  .imageView = views[stage ? 3 : 0],
                                                  .imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                                  .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                                  .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                                  .clearValue = clear};
            VkRenderingAttachmentInfo dsAtt = {.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                                               .imageView = views[stage ? 2 : 1],
                                               .imageLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                                               .loadOp = VK_ATTACHMENT_LOAD_OP_LOAD,
                                               .storeOp = VK_ATTACHMENT_STORE_OP_STORE};
            VkRenderingAttachmentInfo stencilAtt = dsAtt;
            if (!stage) {
                colorAtt.resolveMode = VK_RESOLVE_MODE_AVERAGE_BIT;
                colorAtt.resolveImageView = views[3];
                colorAtt.resolveImageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
                dsAtt.resolveMode = depthMode;
                stencilAtt.resolveMode = stencilMode;
                if (depthMode) {
                    dsAtt.resolveImageView = views[2];
                    dsAtt.resolveImageLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
                }
                if (stencilMode) {
                    stencilAtt.resolveImageView = views[2];
                    stencilAtt.resolveImageLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
                }
            }
            VkRenderingInfo ri = {.sType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                                  .renderArea = rect,
                                  .layerCount = 1,
                                  .colorAttachmentCount = 1,
                                  .pColorAttachments = &colorAtt,
                                  .pDepthAttachment = &dsAtt,
                                  .pStencilAttachment = depthOnly ? NULL : &stencilAtt};
            beginRendering(cmd, &ri);
            if (!stage)
                if (depthOnly) {
                    VkClearAttachment dc = {.aspectMask = VK_IMAGE_ASPECT_DEPTH_BIT,
                                            .clearValue.depthStencil = {.25f, 0}};
                    VkClearRect dr = {.rect = {.offset = {12, 12}, .extent = {4, 4}}, .layerCount = 1};
                    vkCmdClearAttachments(cmd, 1, &dc, 1, &dr);
                }
            if (stage) {
                vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
                vkCmdDraw(cmd, 3, 1, 0, 0);
            }
            endRendering(cmd);
        } else {
            begin2(cmd, &rbi, &sb);
            if (depthOnly) {
                VkClearAttachment dc = {.aspectMask = VK_IMAGE_ASPECT_DEPTH_BIT, .clearValue.depthStencil = {.25f, 0}};
                VkClearRect dr = {.rect = {.offset = {12, 12}, .extent = {4, 4}}, .layerCount = 1};
                vkCmdClearAttachments(cmd, 1, &dc, 1, &dr);
            }
            end2(cmd, &se);
        }
        if (stage || dynamicResolve) {
            barrier.image = images[3];
            barrier.subresourceRange = ranges[3];
            barrier.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
            barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            barrier.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0,
                                 0, NULL, 0, NULL, 1, &barrier);
            VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                      .imageExtent = {Side, Side, 1}};
            vkCmdCopyImageToBuffer(cmd, images[3], VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &copy);
        }
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        vkFreeCommandBuffers(device, pool, 1, &cmd);
        if (!stage && dynamicResolve) {
            void* resolved = NULL;
            CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &resolved) == VK_SUCCESS && resolved);
            if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
                VkMappedMemoryRange r = {
                    .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory, .size = VK_WHOLE_SIZE};
                CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
            }
            for (unsigned i = 0; i < Pixels; ++i)
                CHECK(((uint32_t*)resolved)[i] == 0xffff0000u);
            vkUnmapMemory(device, memory);
            line("PASS: actual dynamic rendering 4x color AVERAGE resolve, 1024 blue pixels");
        }
        if (!stage)
            CHECK(vkAllocateCommandBuffers(device, &ca, &cmd) == VK_SUCCESS);
    }
    void* map = NULL;
    CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS && map);
    if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    unsigned red = 0;
    for (unsigned i = 0; i < Pixels; ++i) {
        uint32_t pixel = ((uint32_t*)map)[i];
        CHECK(pixel == 0xff0000ff || pixel == 0xffff0000);
        red += pixel == 0xff0000ff;
        if (depthOnly) {
            unsigned x = i % Side, y = i / Side;
            float px = x + .5f, py = y + .5f;
            bool inside = py >= 4 && py < 28 && px >= 4 + (py - 4) * .5f && px < 28 - (py - 4) * .5f;
            bool blocked = x >= 12 && x < 16 && y >= 12 && y < 16;
            CHECK(pixel == (inside && !blocked ? 0xff0000ffu : 0xffff0000u));
        }
    }
    CHECK(red == (depthOnly ? 272 : 288));
    vkUnmapMemory(device, memory);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    for (unsigned i = 0; i < 2; ++i) {
        vkDestroyShaderModule(device, modules[i], NULL);
        vkDestroyFramebuffer(device, frames[i], NULL);
        vkDestroyRenderPass(device, pass[i], NULL);
    }
    for (unsigned i = 0; i < 4; ++i) {
        vkDestroyImageView(device, views[i], NULL);
        vkDestroyImage(device, images[i], NULL);
        vkFreeMemory(device, imageMemory[i], NULL);
    }
    vkDestroyBuffer(device, readback, NULL);
    vkFreeMemory(device, memory, NULL);
    if (depthOnly) {
        line(depthFormat == VK_FORMAT_D16_UNORM ? "PASS: D16 4x depth-only resolve native color oracle"
                                                : "PASS: D32 4x depth-only resolve native color oracle");
        line(dynamicResolve ? "PASS: dynamic depth-only resolve, 272 draw/16 depth reject"
                            : "PASS: RenderPass2 depth-only resolve, 272 draw/16 depth reject");
    } else
        line("PASS: native 4x depth/stencil resolve mode, later dynamic rendering depth and stencil EQUAL draw 288 "
             "red/736 "
             "blue");
    return 0;
}

static int depth_resolve_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                               VkCommandPool pool) {
    CHECK(depth_resolve_case(loader, physical, device, queue, pool, VK_RESOLVE_MODE_SAMPLE_ZERO_BIT,
                             VK_RESOLVE_MODE_SAMPLE_ZERO_BIT, 0, VK_FORMAT_D32_SFLOAT_S8_UINT) == 0);
    CHECK(depth_resolve_case(loader, physical, device, queue, pool, VK_RESOLVE_MODE_SAMPLE_ZERO_BIT,
                             VK_RESOLVE_MODE_NONE, 0, VK_FORMAT_D32_SFLOAT_S8_UINT) == 0);
    CHECK(depth_resolve_case(loader, physical, device, queue, pool, VK_RESOLVE_MODE_MIN_BIT, VK_RESOLVE_MODE_MAX_BIT, 0,
                             VK_FORMAT_D32_SFLOAT_S8_UINT) == 0);
    CHECK(depth_resolve_case(loader, physical, device, queue, pool, VK_RESOLVE_MODE_SAMPLE_ZERO_BIT,
                             VK_RESOLVE_MODE_SAMPLE_ZERO_BIT, 1, VK_FORMAT_D32_SFLOAT_S8_UINT) == 0);
    CHECK(depth_resolve_case(loader, physical, device, queue, pool, VK_RESOLVE_MODE_SAMPLE_ZERO_BIT,
                             VK_RESOLVE_MODE_NONE, 1, VK_FORMAT_D32_SFLOAT_S8_UINT) == 0);
    for (unsigned dyn = 0; dyn < 2; ++dyn) {
        CHECK(depth_resolve_case(loader, physical, device, queue, pool, VK_RESOLVE_MODE_SAMPLE_ZERO_BIT,
                                 VK_RESOLVE_MODE_NONE, dyn, VK_FORMAT_D16_UNORM) == 0);
        CHECK(depth_resolve_case(loader, physical, device, queue, pool, VK_RESOLVE_MODE_SAMPLE_ZERO_BIT,
                                 VK_RESOLVE_MODE_NONE, dyn, VK_FORMAT_D32_SFLOAT) == 0);
    }
    line("PASS: depth/stencil resolve SAMPLE_ZERO both, NONE preserves prior stencil, mixed MIN/MAX; native dynamic "
         "resolve color and depth/stencil");
    return 0;
}
