// Two real subpasses and the same-framebuffer input view, with all
// 1024 output pixels checked independently of GPU-produced geometry.
#include "shaders/input-attachment-spirv.h"
static int input_attachment_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                                  VkCommandPool pool, VkBuffer readback, VkDeviceMemory readbackMemory,
                                  VkMemoryPropertyFlags readbackFlags, bool rp2, unsigned count) {
    unsigned map[4] = {count == 4 ? 2 : 0, 0, 3, 1};
    unsigned bindings[4] = {3, 7, 1, 5};
    LOAD(vkGetPhysicalDeviceProperties);
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetPhysicalDeviceImageFormatProperties);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkBindImageMemory);
    LOAD(vkCreateImageView);
    LOAD(vkDestroyImageView);
    LOAD(vkCreateRenderPass);
    LOAD(vkDestroyRenderPass);
    LOAD(vkCreateFramebuffer);
    LOAD(vkDestroyFramebuffer);
    LOAD(vkCreateDescriptorSetLayout);
    LOAD(vkDestroyDescriptorSetLayout);
    LOAD(vkCreateDescriptorPool);
    LOAD(vkDestroyDescriptorPool);
    LOAD(vkAllocateDescriptorSets);
    LOAD(vkUpdateDescriptorSets);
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
    LOAD(vkCmdNextSubpass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdBindDescriptorSets);
    LOAD(vkCmdDraw);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    PFN_vkCreateRenderPass2KHR create2 =
        (PFN_vkCreateRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCreateRenderPass2KHR");
    PFN_vkCmdBeginRenderPass2KHR begin2 =
        (PFN_vkCmdBeginRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCmdBeginRenderPass2KHR");
    PFN_vkCmdNextSubpass2KHR next2 = (PFN_vkCmdNextSubpass2KHR)vkGetDeviceProcAddr(device, "vkCmdNextSubpass2KHR");
    PFN_vkCmdEndRenderPass2KHR end2 = (PFN_vkCmdEndRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCmdEndRenderPass2KHR");
    CHECK(!rp2 || (create2 && begin2 && next2 && end2));
    VkPhysicalDeviceProperties pp;
    vkGetPhysicalDeviceProperties(physical, &pp);
    CHECK(pp.limits.maxPerStageDescriptorInputAttachments >= count &&
          pp.limits.maxDescriptorSetInputAttachments >= count);
    VkImageFormatProperties fp;
    CHECK(vkGetPhysicalDeviceImageFormatProperties(
              physical, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D, VK_IMAGE_TILING_OPTIMAL,
              VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_INPUT_ATTACHMENT_BIT, 0, &fp) == VK_SUCCESS);
    CHECK(fp.sampleCounts == VK_SAMPLE_COUNT_1_BIT && fp.maxArrayLayers == 1);
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkImage images[5];
    VkDeviceMemory memories[5];
    VkImageView views[5], altView = VK_NULL_HANDLE;
    for (unsigned i = 0; i <= count; ++i) {
        VkImageCreateInfo ci = {
            .sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
            .imageType = VK_IMAGE_TYPE_2D,
            .format = VK_FORMAT_R8G8B8A8_UNORM,
            .extent = {32, 32, 1},
            .mipLevels = 1,
            .arrayLayers = 1,
            .samples = VK_SAMPLE_COUNT_1_BIT,
            .usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT |
                     (i == count ? VK_IMAGE_USAGE_TRANSFER_SRC_BIT : VK_IMAGE_USAGE_INPUT_ATTACHMENT_BIT)};
        CHECK(vkCreateImage(device, &ci, NULL, &images[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetImageMemoryRequirements(device, images[i], &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
            ++type;
        CHECK(type < mp.memoryTypeCount && req.size <= 1u << 20);
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &memories[i]) == VK_SUCCESS);
        CHECK(vkBindImageMemory(device, images[i], memories[i], 0) == VK_SUCCESS);
        VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                    .image = images[i],
                                    .format = ci.format,
                                    .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                    .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
        CHECK(vkCreateImageView(device, &vi, NULL, &views[i]) == VK_SUCCESS);
#ifdef PODISH_VK_DIRECT_PROMOTED
        if (i == map[0])
            CHECK(vkCreateImageView(device, &vi, NULL, &altView) == VK_SUCCESS);
#endif
    }
    VkAttachmentDescription att[5];
    for (unsigned i = 0; i <= count; ++i)
        att[i] = (VkAttachmentDescription){.format = VK_FORMAT_R8G8B8A8_UNORM,
                                           .samples = VK_SAMPLE_COUNT_1_BIT,
                                           .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                           .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                           .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                                           .stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                           .initialLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                           .finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkAttachmentReference color[5], input[4];
    for (unsigned i = 0; i <= count; ++i)
        color[i] = (VkAttachmentReference){i, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    for (unsigned i = 0; i < count; ++i)
        input[i] = (VkAttachmentReference){map[i], VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
    VkSubpassDependency dep = {0,
                               1,
                               VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                               VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                               VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                               VK_ACCESS_INPUT_ATTACHMENT_READ_BIT,
                               VK_DEPENDENCY_BY_REGION_BIT};
    VkRenderPass pass;
    if (!rp2) {
        VkSubpassDescription sub[2] = {{.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                        .colorAttachmentCount = count,
                                        .pColorAttachments = &color[0]},
                                       {.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                        .inputAttachmentCount = count,
                                        .pInputAttachments = input,
                                        .colorAttachmentCount = 1,
                                        .pColorAttachments = &color[count]}};
        VkRenderPassCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                     .attachmentCount = count + 1,
                                     .pAttachments = att,
                                     .subpassCount = 2,
                                     .pSubpasses = sub,
                                     .dependencyCount = 1,
                                     .pDependencies = &dep};
#ifdef PODISH_VK_DIRECT_PROMOTED
        VkRenderPass bad = VK_NULL_HANDLE;
        dep.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
        CHECK(vkCreateRenderPass(device, &ci, NULL, &bad) != VK_SUCCESS && !bad);
        dep.dstAccessMask = VK_ACCESS_INPUT_ATTACHMENT_READ_BIT;
        input[0].attachment = count;
        CHECK(vkCreateRenderPass(device, &ci, NULL, &bad) != VK_SUCCESS && !bad);
        input[0].attachment = map[0];
        if (count == 4) {
            input[1].attachment = map[0];
            CHECK(vkCreateRenderPass(device, &ci, NULL, &bad) != VK_SUCCESS && !bad);
            input[1].attachment = map[1];
        }
#endif
        CHECK(vkCreateRenderPass(device, &ci, NULL, &pass) == VK_SUCCESS);
    } else {
        VkAttachmentDescription2 at2[5];
        VkAttachmentReference2 cr2[5], ir2[4];
        for (unsigned i = 0; i < count; ++i)
            ir2[i] = (VkAttachmentReference2){.sType = VK_STRUCTURE_TYPE_ATTACHMENT_REFERENCE_2,
                                              .attachment = map[i],
                                              .layout = input[i].layout,
                                              .aspectMask = VK_IMAGE_ASPECT_COLOR_BIT};
        VkSubpassDescription2 sub2[2];
        for (unsigned i = 0; i <= count; ++i) {
            at2[i] = (VkAttachmentDescription2){.sType = VK_STRUCTURE_TYPE_ATTACHMENT_DESCRIPTION_2,
                                                .format = att[i].format,
                                                .samples = att[i].samples,
                                                .loadOp = att[i].loadOp,
                                                .storeOp = att[i].storeOp,
                                                .stencilLoadOp = att[i].stencilLoadOp,
                                                .stencilStoreOp = att[i].stencilStoreOp,
                                                .initialLayout = att[i].initialLayout,
                                                .finalLayout = att[i].finalLayout};
            cr2[i] = (VkAttachmentReference2){.sType = VK_STRUCTURE_TYPE_ATTACHMENT_REFERENCE_2,
                                              .attachment = i,
                                              .layout = color[i].layout,
                                              .aspectMask = VK_IMAGE_ASPECT_COLOR_BIT};
        }
        for (unsigned i = 0; i < 2; ++i)
            sub2[i] = (VkSubpassDescription2){.sType = VK_STRUCTURE_TYPE_SUBPASS_DESCRIPTION_2,
                                              .pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                              .inputAttachmentCount = i ? count : 0,
                                              .pInputAttachments = i ? ir2 : NULL,
                                              .colorAttachmentCount = i ? 1 : count,
                                              .pColorAttachments = &cr2[i ? count : 0]};
        VkSubpassDependency2 d2 = {.sType = VK_STRUCTURE_TYPE_SUBPASS_DEPENDENCY_2,
                                   .srcSubpass = 0,
                                   .dstSubpass = 1,
                                   .srcStageMask = dep.srcStageMask,
                                   .dstStageMask = dep.dstStageMask,
                                   .srcAccessMask = dep.srcAccessMask,
                                   .dstAccessMask = dep.dstAccessMask,
                                   .dependencyFlags = dep.dependencyFlags};
        VkRenderPassCreateInfo2 ci = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO_2,
                                      .attachmentCount = count + 1,
                                      .pAttachments = at2,
                                      .subpassCount = 2,
                                      .pSubpasses = sub2,
                                      .dependencyCount = 1,
                                      .pDependencies = &d2};
#ifdef PODISH_VK_DIRECT_PROMOTED
        VkRenderPass bad = VK_NULL_HANDLE;
        d2.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
        CHECK(create2(device, &ci, NULL, &bad) != VK_SUCCESS && !bad);
        d2.dstAccessMask = VK_ACCESS_INPUT_ATTACHMENT_READ_BIT;
        ir2[0].attachment = count;
        CHECK(create2(device, &ci, NULL, &bad) != VK_SUCCESS && !bad);
        ir2[0].attachment = map[0];
        if (count == 4) {
            ir2[1].attachment = map[0];
            CHECK(create2(device, &ci, NULL, &bad) != VK_SUCCESS && !bad);
            ir2[1].attachment = map[1];
        }
        ir2[0].aspectMask = 0;
        CHECK(create2(device, &ci, NULL, &bad) != VK_SUCCESS && !bad);
        ir2[0].aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
#endif
        CHECK(create2(device, &ci, NULL, &pass) == VK_SUCCESS);
    }
    VkFramebufferCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                   .renderPass = pass,
                                   .attachmentCount = count + 1,
                                   .pAttachments = views,
                                   .width = 32,
                                   .height = 32,
                                   .layers = 1};
    VkFramebuffer frame;
    CHECK(vkCreateFramebuffer(device, &fci, NULL, &frame) == VK_SUCCESS);
    VkDescriptorSetLayoutBinding binding[4];
    for (unsigned i = 0; i < count; ++i)
        binding[i] = (VkDescriptorSetLayoutBinding){bindings[i], VK_DESCRIPTOR_TYPE_INPUT_ATTACHMENT, 1,
                                                    VK_SHADER_STAGE_FRAGMENT_BIT, NULL};
    VkDescriptorSetLayoutCreateInfo dl = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = count, .pBindings = binding};
    VkDescriptorSetLayout setLayout;
    CHECK(vkCreateDescriptorSetLayout(device, &dl, NULL, &setLayout) == VK_SUCCESS);
    VkDescriptorPoolSize size = {VK_DESCRIPTOR_TYPE_INPUT_ATTACHMENT, count};
    VkDescriptorPoolCreateInfo dpi = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, .maxSets = 1, .poolSizeCount = 1, .pPoolSizes = &size};
    VkDescriptorPool dp;
    CHECK(vkCreateDescriptorPool(device, &dpi, NULL, &dp) == VK_SUCCESS);
    VkDescriptorSetAllocateInfo dai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                       .descriptorPool = dp,
                                       .descriptorSetCount = 1,
                                       .pSetLayouts = &setLayout};
    VkDescriptorSet set;
    CHECK(vkAllocateDescriptorSets(device, &dai, &set) == VK_SUCCESS);
    VkDescriptorImageInfo imageInfo[4];
    VkWriteDescriptorSet write[4];
    for (unsigned i = 0; i < count; ++i) {
        imageInfo[i] = (VkDescriptorImageInfo){VK_NULL_HANDLE, views[map[i]], VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
        write[i] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                          .dstSet = set,
                                          .dstBinding = bindings[i],
                                          .descriptorCount = 1,
                                          .descriptorType = VK_DESCRIPTOR_TYPE_INPUT_ATTACHMENT,
                                          .pImageInfo = &imageInfo[i]};
    }
    VkPipelineLayout layouts[2];
    for (unsigned i = 0; i < 2; ++i) {
        VkPipelineLayoutCreateInfo li = {.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
                                         .setLayoutCount = i,
                                         .pSetLayouts = i ? &setLayout : NULL};
        CHECK(vkCreatePipelineLayout(device, &li, NULL, &layouts[i]) == VK_SUCCESS);
    }
    VkPipelineVertexInputStateCreateInfo vsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo asi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                  .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport vp = {.width = 32, .height = 32, .maxDepth = 1};
    VkRect2D scissor = {.extent = {32, 32}};
    VkPipelineViewportStateCreateInfo vpi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                             .viewportCount = 1,
                                             .pViewports = &vp,
                                             .scissorCount = 1,
                                             .pScissors = &scissor};
    VkPipelineRasterizationStateCreateInfo rsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                                                  .lineWidth = 1};
    VkPipelineMultisampleStateCreateInfo msi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                                .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
    VkPipelineColorBlendAttachmentState cba[4] = {
        {.colorWriteMask = 15}, {.colorWriteMask = 15}, {.colorWriteMask = 15}, {.colorWriteMask = 15}};
    VkPipelineColorBlendStateCreateInfo cbi = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, .attachmentCount = 1, .pAttachments = cba};
    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .pName = "main"},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .pName = "main"}};
    VkGraphicsPipelineCreateInfo gpi = {.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                                        .stageCount = 2,
                                        .pStages = stages,
                                        .pVertexInputState = &vsi,
                                        .pInputAssemblyState = &asi,
                                        .pViewportState = &vpi,
                                        .pRasterizationState = &rsi,
                                        .pMultisampleState = &msi,
                                        .pColorBlendState = &cbi,
                                        .renderPass = pass,
                                        .basePipelineIndex = -1};
    VkPipeline pipelines[2];
    for (unsigned i = 0; i < 2; ++i) {
        VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                       .codeSize = i ? sizeof(input_attachment_vert) : sizeof(triangle_vert),
                                       .pCode = i ? input_attachment_vert : triangle_vert};
        CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[0].module) == VK_SUCCESS);
        sm.pCode = i ? input_attachment_frag : triangle_frag;
        sm.codeSize = i ? sizeof(input_attachment_frag) : sizeof(triangle_frag);
        if (count == 4) {
            sm.pCode = i ? gbuffer_composite_frag : gbuffer_outputs_frag;
            sm.codeSize = i ? sizeof(gbuffer_composite_frag) : sizeof(gbuffer_outputs_frag);
        }
        cbi.attachmentCount = i ? 1 : count;
#ifdef PODISH_VK_DIRECT_PROMOTED
        if (i) {
            VkShaderModuleCreateInfo unsupported = sm;
            unsupported.pCode = input_attachment_unsupported_frag;
            unsupported.codeSize = sizeof(input_attachment_unsupported_frag);
            VkShaderModule bad = VK_NULL_HANDLE;
            CHECK(vkCreateShaderModule(device, &unsupported, NULL, &bad) != VK_SUCCESS && !bad);
        }
#endif
        CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[1].module) == VK_SUCCESS);
        gpi.layout = layouts[i];
        gpi.subpass = i;
#ifdef PODISH_VK_DIRECT_PROMOTED
        if (i) {
            VkPipeline bad = VK_NULL_HANDLE;
            gpi.subpass = 0;
            CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &bad) != VK_SUCCESS && !bad);
            gpi.subpass = 1;
        }
#endif
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipelines[i]) == VK_SUCCESS);
        for (unsigned j = 0; j < 2; ++j)
            vkDestroyShaderModule(device, stages[j].module, NULL);
    }
    VkClearValue clear[5] = {{{.float32 = {0, 0, 1, 1}}}, {{.float32 = {1, 0, 1, 1}}}};
    if (count == 4) {
        for (unsigned i = 0; i < count; ++i)
            for (unsigned c = 0; c < 4; ++c)
                clear[i].color.float32[c] = (5 + 11 * i + 10 * c) / 255.0f;
        clear[count] = (VkClearValue){.color.float32 = {1, 0, 1, 1}};
    }
    VkRenderPassBeginInfo rbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                 .renderPass = pass,
                                 .framebuffer = frame,
                                 .renderArea = {.extent = {32, 32}},
                                 .clearValueCount = count + 1,
                                 .pClearValues = clear};
    VkSubpassBeginInfo sb = {.sType = VK_STRUCTURE_TYPE_SUBPASS_BEGIN_INFO, .contents = VK_SUBPASS_CONTENTS_INLINE};
    VkSubpassEndInfo se = {.sType = VK_STRUCTURE_TYPE_SUBPASS_END_INFO};
    for (unsigned attempt = 0; attempt < (altView ? 2u : 1u); ++attempt) {
        bool bad = altView && attempt == 0;
        imageInfo[0].imageView = bad ? altView : views[map[0]];
        vkUpdateDescriptorSets(device, count, write, 0, NULL);
        VkCommandBufferAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
        VkCommandBufferBeginInfo bi = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        VkCommandBuffer cmd;
        CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &bi) == VK_SUCCESS);
        if (rp2)
            begin2(cmd, &rbi, &sb);
        else
            vkCmdBeginRenderPass(cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipelines[0]);
        vkCmdDraw(cmd, 3, 1, 0, 0);
        if (rp2)
            next2(cmd, &sb, &se);
        else
            vkCmdNextSubpass(cmd, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipelines[1]);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layouts[1], 0, 1, &set, 0, NULL);
        vkCmdDraw(cmd, 3, 1, 0, 0);
        if (bad) {
            // End the native scope too: merely ending an active render
            // pass would fail even if the invalid draw were accepted.
            if (rp2)
                end2(cmd, &se);
            else
                vkCmdEndRenderPass(cmd);
            CHECK(vkEndCommandBuffer(cmd) != VK_SUCCESS);
            vkFreeCommandBuffers(device, pool, 1, &cmd);
            continue;
        }
        if (rp2)
            end2(cmd, &se);
        else
            vkCmdEndRenderPass(cmd);
        VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                        .srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                        .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
                                        .oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                        .newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .image = images[count],
                                        .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0,
                             NULL, 0, NULL, 1, &barrier);
        VkBufferImageCopy region = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                    .imageExtent = {32, 32, 1}};
        vkCmdCopyImageToBuffer(cmd, images[count], VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &region);
        VkMemoryBarrier mb = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                              .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                              .dstAccessMask = VK_ACCESS_HOST_READ_BIT};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &mb, 0, NULL, 0,
                             NULL);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS && vkQueueWaitIdle(queue) == VK_SUCCESS);
        uint32_t* pixels;
        CHECK(vkMapMemory(device, readbackMemory, 0, VK_WHOLE_SIZE, 0, (void**)&pixels) == VK_SUCCESS);
        if (!(readbackFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange mr = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = readbackMemory, .size = VK_WHOLE_SIZE};
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mr) == VK_SUCCESS);
        }
        unsigned green = 0, red = 0;
        for (unsigned y = 0; y < 32; ++y)
            for (unsigned x = 0; x < 32; ++x) {
                float px = x + .5f, py = y + .5f;
                bool inside = py >= 4 && py < 28 && px >= 4 + (py - 4) * .5f && px < 28 - (py - 4) * .5f;
                uint32_t expected =
                    count == 4 ? (inside ? 0x80f02090u : 0x2e3a0f1bu) : (inside ? 0xff00ff00u : 0xff0000ffu);
                CHECK(pixels[y * 32 + x] == expected);
                if (inside)
                    ++green;
                else
                    ++red;
            }
        CHECK(green == 288 && red == 736);
        vkUnmapMemory(device, readbackMemory);
        vkFreeCommandBuffers(device, pool, 1, &cmd);
    }
    for (unsigned i = 0; i < 2; ++i) {
        vkDestroyPipeline(device, pipelines[i], NULL);
        vkDestroyPipelineLayout(device, layouts[i], NULL);
    }
    vkDestroyDescriptorPool(device, dp, NULL);
    vkDestroyDescriptorSetLayout(device, setLayout, NULL);
    vkDestroyFramebuffer(device, frame, NULL);
    vkDestroyRenderPass(device, pass, NULL);
    if (altView)
        vkDestroyImageView(device, altView, NULL);
    for (unsigned i = 0; i <= count; ++i) {
        vkDestroyImageView(device, views[i], NULL);
        vkDestroyImage(device, images[i], NULL);
        vkFreeMemory(device, memories[i], NULL);
    }
    if (count == 4)
        line(rp2 ? "PASS: RenderPass2 native four-input G-buffer, permuted attachment/index/binding, 288+736 pixels"
                 : "PASS: RenderPass native four-input G-buffer, permuted attachment/index/binding, 288+736 pixels");
    else
        line(rp2 ? "PASS: RenderPass2 native subpassInput, per-pixel 288 green / 736 red"
                 : "PASS: RenderPass native subpassInput, per-pixel 288 green / 736 red");
    return 0;
}
