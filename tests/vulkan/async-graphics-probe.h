// Two ordinary owned offscreen frames, actual native fence retirement.
// No imported backing, binary semaphore, guest-mapped GPU resource or
// indexed/indirect snapshot is present in either graphics submission.
#include "shaders/async-textured-mesh-spirv.h"
#include "shaders/validation-spirv.h"
#include <string.h>

static int async_graphics_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                                uint32_t family, bool mesh, bool dynamic, bool privateFence) {
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkDeviceWaitIdle);
    LOAD(vkCreateImage);
    LOAD(vkCreateSampler);
    LOAD(vkDestroySampler);
    LOAD(vkCmdCopyBufferToImage);
    LOAD(vkCmdBindVertexBuffers);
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
    LOAD(vkFlushMappedMemoryRanges);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkCreateDescriptorSetLayout);
    LOAD(vkDestroyDescriptorSetLayout);
    LOAD(vkCreateDescriptorPool);
    LOAD(vkDestroyDescriptorPool);
    LOAD(vkResetDescriptorPool);
    LOAD(vkAllocateDescriptorSets);
    LOAD(vkFreeDescriptorSets);
    LOAD(vkUpdateDescriptorSets);
    LOAD(vkCreatePipelineLayout);
    LOAD(vkDestroyPipelineLayout);
    LOAD(vkCreateRenderPass);
    LOAD(vkDestroyRenderPass);
    LOAD(vkCreateFramebuffer);
    LOAD(vkDestroyFramebuffer);
    LOAD(vkCreateShaderModule);
    LOAD(vkDestroyShaderModule);
    LOAD(vkCreateGraphicsPipelines);
    LOAD(vkDestroyPipeline);
    LOAD(vkCreateCommandPool);
    LOAD(vkDestroyCommandPool);
    LOAD(vkResetCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkResetCommandBuffer);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdBindDescriptorSets);
    LOAD(vkCmdDraw);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkCreateFence);
    LOAD(vkDestroyFence);
    LOAD(vkResetFences);
    LOAD(vkGetFenceStatus);
    LOAD(vkWaitForFences);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    PFN_vkQueueSubmit2KHR submit2 = (PFN_vkQueueSubmit2KHR)vkGetDeviceProcAddr(device, "vkQueueSubmit2KHR");
    PFN_vkSignalSemaphoreKHR signalHost = (PFN_vkSignalSemaphoreKHR)vkGetDeviceProcAddr(device, "vkSignalSemaphoreKHR");
    PFN_vkCmdBeginRenderingKHR beginRendering =
        (PFN_vkCmdBeginRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdBeginRenderingKHR");
    PFN_vkCmdEndRenderingKHR endRendering =
        (PFN_vkCmdEndRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdEndRenderingKHR");
    CHECK(!dynamic || (mesh && beginRendering && endRendering));
    bool promoted = submit2 && signalHost;
#ifdef PODISH_VK_STOCK_PROMOTED
    CHECK(promoted);
#else
    CHECK(!promoted);
#endif
    enum { Side = 512, Pixels = Side * Side, Bytes = Pixels * 4 };
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    const uint32_t palette[2][4] = {{0xff0000ffu, 0xff00ff00u, 0xff00ffffu, 0xffff00ffu},
                                    {0xffff00ffu, 0xff00ffffu, 0xff00ff00u, 0xff0000ffu}};
    const float vertices[12] = {-.75f, -.75f, 0, 0, .75f, -.75f, 1, 0, 0, .75f, .5f, 1};
    VkImage textures[2] = {0};
    VkImageView textureViews[2] = {0};
    VkDeviceMemory textureMemory[2] = {0};
    VkSampler samplers[2] = {0};
    VkImage images[2];
    VkImageView views[2];
    VkDeviceMemory imageMemory[2];
    VkBuffer buffers[2][3];
    VkDeviceMemory memories[2][3];
    VkMemoryPropertyFlags memFlags[2][3];
    for (unsigned i = 0; i < 2; i++) {
        VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                                .imageType = VK_IMAGE_TYPE_2D,
                                .format = VK_FORMAT_R8G8B8A8_UNORM,
                                .extent = {Side, Side, 1},
                                .mipLevels = 1,
                                .arrayLayers = 1,
                                .samples = VK_SAMPLE_COUNT_1_BIT,
                                .usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT};
        CHECK(vkCreateImage(device, &ci, NULL, &images[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetImageMemoryRequirements(device, images[i], &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
            ++type;
        CHECK(type < mp.memoryTypeCount && req.size <= 2u * Bytes);
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &imageMemory[i]) == VK_SUCCESS);
        CHECK(vkBindImageMemory(device, images[i], imageMemory[i], 0) == VK_SUCCESS);
        VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                    .image = images[i],
                                    .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                    .format = ci.format,
                                    .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
        CHECK(vkCreateImageView(device, &vi, NULL, &views[i]) == VK_SUCCESS);
        if (mesh) {
            ci.extent = (VkExtent3D){2, 2, 1};
            ci.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
            CHECK(vkCreateImage(device, &ci, NULL, &textures[i]) == VK_SUCCESS);
            vkGetImageMemoryRequirements(device, textures[i], &req);
            type = 0;
            while (type < mp.memoryTypeCount &&
                   (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
                ++type;
            CHECK(type < mp.memoryTypeCount);
            ai.allocationSize = req.size;
            ai.memoryTypeIndex = type;
            CHECK(vkAllocateMemory(device, &ai, NULL, &textureMemory[i]) == VK_SUCCESS);
            CHECK(vkBindImageMemory(device, textures[i], textureMemory[i], 0) == VK_SUCCESS);
            vi.image = textures[i];
            CHECK(vkCreateImageView(device, &vi, NULL, &textureViews[i]) == VK_SUCCESS);
            VkSamplerCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
                                      .addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                      .addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                      .addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE};
            CHECK(vkCreateSampler(device, &si, NULL, &samplers[i]) == VK_SUCCESS);
        }

        for (unsigned j = 0; j < (mesh ? 3u : 2u); j++) {
            VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                                     .size = j == 1   ? Bytes
                                             : j == 2 ? 16
                                             : mesh   ? 64
                                                      : 16,
                                     .usage =
                                         j == 1   ? VK_BUFFER_USAGE_TRANSFER_DST_BIT
                                         : j == 2 ? VK_BUFFER_USAGE_VERTEX_BUFFER_BIT
                                         : mesh ? (VK_BUFFER_USAGE_VERTEX_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT)
                                                : VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT};
            CHECK(vkCreateBuffer(device, &bi, NULL, &buffers[i][j]) == VK_SUCCESS);
            vkGetBufferMemoryRequirements(device, buffers[i][j], &req);
            type = 0;
            while (type < mp.memoryTypeCount &&
                   (!(req.memoryTypeBits & (1u << type)) ||
                    !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
                ++type;
            CHECK(type < mp.memoryTypeCount);
            ai.allocationSize = req.size;
            ai.memoryTypeIndex = type;
            memFlags[i][j] = mp.memoryTypes[type].propertyFlags;
            CHECK(vkAllocateMemory(device, &ai, NULL, &memories[i][j]) == VK_SUCCESS);
            CHECK(vkBindBufferMemory(device, buffers[i][j], memories[i][j], 0) == VK_SUCCESS);
        }
        float* data;
        CHECK(vkMapMemory(device, memories[i][0], 0, VK_WHOLE_SIZE, 0, (void**)&data) == VK_SUCCESS);
        if (mesh) {
            memcpy(data, vertices, sizeof(vertices));
            memcpy((uint8_t*)data + sizeof(vertices), palette[i], sizeof(palette[i]));
        } else {
            data[0] = i ? 0 : 1;
            data[1] = i ? 1 : 0;
            data[2] = 0;
            data[3] = 1;
        }
        if (!(memFlags[i][0] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange mr = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[i][0], .size = VK_WHOLE_SIZE};
            CHECK(vkFlushMappedMemoryRanges(device, 1, &mr) == VK_SUCCESS);
        }
        vkUnmapMemory(device, memories[i][0]);
    }
    VkDescriptorSetLayoutBinding binding = {
        0, mesh ? VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER : VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1,
        VK_SHADER_STAGE_FRAGMENT_BIT, NULL};
    VkDescriptorSetLayoutCreateInfo dli = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &binding};
    VkDescriptorSetLayout setLayout;
    CHECK(vkCreateDescriptorSetLayout(device, &dli, NULL, &setLayout) == VK_SUCCESS);
    VkDescriptorPoolSize ps = {binding.descriptorType, 2};
    VkDescriptorPoolCreateInfo dpi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                      .flags = VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT,
                                      .maxSets = 2,
                                      .poolSizeCount = 1,
                                      .pPoolSizes = &ps};
    VkDescriptorPool dp;
    CHECK(vkCreateDescriptorPool(device, &dpi, NULL, &dp) == VK_SUCCESS);
    VkDescriptorSetLayout setLayouts[2] = {setLayout, setLayout};
    VkDescriptorSet sets[2];
    VkDescriptorSetAllocateInfo dai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                       .descriptorPool = dp,
                                       .descriptorSetCount = 2,
                                       .pSetLayouts = setLayouts};
    CHECK(vkAllocateDescriptorSets(device, &dai, sets) == VK_SUCCESS);
    VkDescriptorBufferInfo infos[2] = {{buffers[0][0], 0, 16}, {buffers[1][0], 0, 16}};
    VkDescriptorImageInfo imageInfos[2] = {{samplers[0], textureViews[0], VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL},
                                           {samplers[1], textureViews[1], VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL}};
    VkWriteDescriptorSet writes[2];
    for (unsigned i = 0; i < 2; i++)
        writes[i] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                           .dstSet = sets[i],
                                           .dstBinding = 0,
                                           .descriptorCount = 1,
                                           .descriptorType = binding.descriptorType,
                                           .pBufferInfo = mesh ? NULL : &infos[i],
                                           .pImageInfo = mesh ? &imageInfos[i] : NULL};
    vkUpdateDescriptorSets(device, 2, writes, 0, NULL);
    VkPipelineLayoutCreateInfo li = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &setLayout};
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &li, NULL, &layout) == VK_SUCCESS);
    VkAttachmentDescription att = {.format = VK_FORMAT_R8G8B8A8_UNORM,
                                   .samples = VK_SAMPLE_COUNT_1_BIT,
                                   .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                   .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                   .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                                   .stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                   .initialLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                   .finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkAttachmentReference ar = {0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription sub = {
        .pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS, .colorAttachmentCount = 1, .pColorAttachments = &ar};
    VkRenderPassCreateInfo rpi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                  .attachmentCount = 1,
                                  .pAttachments = &att,
                                  .subpassCount = 1,
                                  .pSubpasses = &sub};
    VkRenderPass pass = VK_NULL_HANDLE;
    VkFramebuffer frames[2] = {0};
    if (!dynamic) {
        CHECK(vkCreateRenderPass(device, &rpi, NULL, &pass) == VK_SUCCESS);
        for (unsigned i = 0; i < 2; i++) {
            VkFramebufferCreateInfo fi = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                          .renderPass = pass,
                                          .attachmentCount = 1,
                                          .pAttachments = &views[i],
                                          .width = Side,
                                          .height = Side,
                                          .layers = 1};
            CHECK(vkCreateFramebuffer(device, &fi, NULL, &frames[i]) == VK_SUCCESS);
        }
    }
    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .pName = "main"},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .pName = "main"}};
    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .pCode = mesh ? async_textured_mesh_vert : triangle_vert,
                                   .codeSize = mesh ? sizeof(async_textured_mesh_vert) : sizeof(triangle_vert)};
    CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[0].module) == VK_SUCCESS);
    sm.pCode = mesh ? async_textured_mesh_frag : uniform_color_frag;
    sm.codeSize = mesh ? sizeof(async_textured_mesh_frag) : sizeof(uniform_color_frag);
    CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[1].module) == VK_SUCCESS);
    VkVertexInputBindingDescription vb = {0, 16, VK_VERTEX_INPUT_RATE_VERTEX};
    VkVertexInputAttributeDescription va[2] = {{0, 0, VK_FORMAT_R32G32_SFLOAT, 0}, {1, 0, VK_FORMAT_R32G32_SFLOAT, 8}};
    VkPipelineVertexInputStateCreateInfo vsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO,
                                                .vertexBindingDescriptionCount = mesh ? 1 : 0,
                                                .pVertexBindingDescriptions = mesh ? &vb : NULL,
                                                .vertexAttributeDescriptionCount = mesh ? 2 : 0,
                                                .pVertexAttributeDescriptions = mesh ? va : NULL};
    VkPipelineInputAssemblyStateCreateInfo asi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                  .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport vp = {.width = Side, .height = Side, .maxDepth = 1};
    VkRect2D sc = {.extent = {Side, Side}};
    VkPipelineViewportStateCreateInfo vpi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                             .viewportCount = 1,
                                             .pViewports = &vp,
                                             .scissorCount = 1,
                                             .pScissors = &sc};
    VkPipelineRasterizationStateCreateInfo rsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                                                  .lineWidth = 1};
    VkPipelineMultisampleStateCreateInfo msi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                                .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
    VkPipelineColorBlendAttachmentState cba = {.colorWriteMask = 15};
    VkPipelineColorBlendStateCreateInfo cbi = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, .attachmentCount = 1, .pAttachments = &cba};
    VkFormat rgba = VK_FORMAT_R8G8B8A8_UNORM;
    VkPipelineRenderingCreateInfo ri = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO,
                                        .colorAttachmentCount = 1,
                                        .pColorAttachmentFormats = &rgba};
    VkGraphicsPipelineCreateInfo gpi = {.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                                        .pNext = dynamic ? &ri : NULL,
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
    VkPipeline pipeline;
    CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipeline) == VK_SUCCESS);
    for (unsigned i = 0; i < 2; i++)
        vkDestroyShaderModule(device, stages[i].module, NULL);
    VkCommandPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                                  .flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                                  .queueFamilyIndex = family};
    VkCommandPool pool;
    CHECK(vkCreateCommandPool(device, &pi, NULL, &pool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo cai = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    if (mesh)
        for (unsigned i = 0; i < 2; i++) {
            VkCommandBuffer upload;
            CHECK(vkAllocateCommandBuffers(device, &cai, &upload) == VK_SUCCESS);
            VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
            CHECK(vkBeginCommandBuffer(upload, &begin) == VK_SUCCESS);
            VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                            .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                            .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                            .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                            .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                            .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                            .image = textures[i],
                                            .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
            vkCmdPipelineBarrier(upload, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL,
                                 0, NULL, 1, &barrier);
            VkBufferImageCopy copy = {.bufferOffset = sizeof(vertices),
                                      .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                      .imageExtent = {2, 2, 1}};
            vkCmdCopyBufferToImage(upload, buffers[i][0], textures[i], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copy);
            barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            barrier.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            barrier.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
            vkCmdPipelineBarrier(upload, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0,
                                 NULL, 0, NULL, 1, &barrier);
            CHECK(vkEndCommandBuffer(upload) == VK_SUCCESS);
            VkSubmitInfo submit = {
                .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &upload};
            CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS && vkQueueWaitIdle(queue) == VK_SUCCESS);
            vkFreeCommandBuffers(device, pool, 1, &upload);
        }
    VkCommandBuffer cmds[2];
    for (unsigned i = 0; i < 2; i++)
        CHECK(vkAllocateCommandBuffers(device, &cai, &cmds[i]) == VK_SUCCESS);
    VkFenceCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fences[2] = {0};
    if (!privateFence)
        for (unsigned i = 0; i < 2; i++)
            CHECK(vkCreateFence(device, &fci, NULL, &fences[i]) == VK_SUCCESS);
    VkSemaphoreTypeCreateInfo ti = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                    .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE};
    VkSemaphoreCreateInfo sci = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &ti};
    VkSemaphore timeline = VK_NULL_HANDLE;
    if (promoted)
        CHECK(vkCreateSemaphore(device, &sci, NULL, &timeline) == VK_SUCCESS);
    uint64_t waitValue = 1;
    VkTimelineSemaphoreSubmitInfo tsi = {.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                                         .waitSemaphoreValueCount = 1,
                                         .pWaitSemaphoreValues = &waitValue};
    VkPipelineStageFlags waitStage = VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
    VkSubmitInfo blocker = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                            .pNext = &tsi,
                            .waitSemaphoreCount = 1,
                            .pWaitSemaphores = &timeline,
                            .pWaitDstStageMask = &waitStage};
    unsigned observedPending = 0;
    for (unsigned phase = 0; phase < (promoted ? 2u : 1u); phase++) {
        if (phase) {
            if (!privateFence)
                CHECK(vkResetFences(device, 2, fences) == VK_SUCCESS);
            CHECK(vkQueueSubmit(queue, 1, &blocker, VK_NULL_HANDLE) == VK_SUCCESS);
        }
        for (unsigned i = 0; i < 2; i++) {
            if (phase)
                CHECK(vkResetCommandBuffer(cmds[i], 0) == VK_SUCCESS);
            VkCommandBufferBeginInfo bi = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
            CHECK(vkBeginCommandBuffer(cmds[i], &bi) == VK_SUCCESS);
            VkClearValue clear = {.color.float32 = {0, 0, 1, 1}};
            VkRenderPassBeginInfo rbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                         .renderPass = pass,
                                         .framebuffer = frames[i],
                                         .renderArea = sc,
                                         .clearValueCount = 1,
                                         .pClearValues = &clear};
            if (dynamic) {
                VkImageMemoryBarrier initial = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                                .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                                .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                                .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                                .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                                .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                                .image = images[i],
                                                .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
                vkCmdPipelineBarrier(cmds[i], VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                                     VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0, NULL, 0, NULL, 1, &initial);
                VkRenderingAttachmentInfo ca = {.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                                                .imageView = views[i],
                                                .imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                                .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                                .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                                .clearValue = clear};
                VkRenderingInfo rendering = {.sType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                                             .renderArea = sc,
                                             .layerCount = 1,
                                             .colorAttachmentCount = 1,
                                             .pColorAttachments = &ca};
                beginRendering(cmds[i], &rendering);
            } else
                vkCmdBeginRenderPass(cmds[i], &rbi, VK_SUBPASS_CONTENTS_INLINE);
            vkCmdBindPipeline(cmds[i], VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
            vkCmdBindDescriptorSets(cmds[i], VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &sets[i], 0, NULL);
            if (mesh) {
                VkBuffer vb[2] = {buffers[i][0], buffers[i][2]};
                VkDeviceSize off[2] = {0, 0};
                // Binding 1 is unused by the pipeline, but its native
                // recorded object must still be retained until retirement.
                vkCmdBindVertexBuffers(cmds[i], 0, 2, vb, off);
            }
            for (unsigned draw = 0; draw < 8; draw++)
                vkCmdDraw(cmds[i], 3, 1, 0, 0);
            if (dynamic)
                endRendering(cmds[i]);
            else
                vkCmdEndRenderPass(cmds[i]);
            VkImageMemoryBarrier ib = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                       .srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                       .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
                                       .oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                       .newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                       .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                       .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                       .image = images[i],
                                       .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
            vkCmdPipelineBarrier(cmds[i], VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                                 0, 0, NULL, 0, NULL, 1, &ib);
            VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                      .imageExtent = {Side, Side, 1}};
            vkCmdCopyImageToBuffer(cmds[i], images[i], VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buffers[i][1], 1, &copy);
            CHECK(vkEndCommandBuffer(cmds[i]) == VK_SUCCESS);
            if (!i || !promoted) {
                VkSubmitInfo submit = {
                    .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmds[i]};
                CHECK(vkQueueSubmit(queue, 1, &submit, fences[i]) == VK_SUCCESS);
            } else {
                VkCommandBufferSubmitInfo cb = {
                    .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO, .commandBuffer = cmds[i], .deviceMask = 1};
                VkSubmitInfo2 submit = {
                    .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2, .commandBufferInfoCount = 1, .pCommandBufferInfos = &cb};
                CHECK(submit2(queue, 1, &submit, fences[i]) == VK_SUCCESS);
            }
            if (!privateFence) {
                VkResult status = vkGetFenceStatus(device, fences[i]);
                CHECK(status == VK_SUCCESS || status == VK_NOT_READY);
                if (!phase && status == VK_NOT_READY)
                    observedPending++;
                if (phase)
                    CHECK(status == VK_NOT_READY);
            }
            if (phase && !i) {
                // The ready graphics submission is reserved behind an earlier
                // future timeline queue entry, guaranteeing deterministic refs.
                // No false GPU completion can release these identities.
#ifdef PODISH_VK_DIRECT_PROMOTED
                CHECK(vkResetCommandBuffer(cmds[0], 0) != VK_SUCCESS);
                if (!privateFence)
                    CHECK(vkResetFences(device, 1, &fences[0]) != VK_SUCCESS);
                CHECK(vkResetCommandPool(device, pool, 0) != VK_SUCCESS);
                CHECK(vkResetDescriptorPool(device, dp, 0) != VK_SUCCESS);
                CHECK(vkFreeDescriptorSets(device, dp, 1, &sets[0]) != VK_SUCCESS);
                void* blocked = NULL;
                CHECK(vkMapMemory(device, memories[0][0], 0, VK_WHOLE_SIZE, 0, &blocked) != VK_SUCCESS);
                CHECK(vkMapMemory(device, memories[0][1], 0, VK_WHOLE_SIZE, 0, &blocked) != VK_SUCCESS);
                VkWriteDescriptorSet wrong = writes[0];
                if (mesh)
                    wrong.pImageInfo = &imageInfos[1];
                else
                    wrong.pBufferInfo = &infos[1];
                if (mesh) {
                    CHECK(vkMapMemory(device, memories[0][2], 0, VK_WHOLE_SIZE, 0, &blocked) != VK_SUCCESS);
                    vkDestroyBuffer(device, buffers[0][2], NULL);
                    vkDestroyBuffer(device, buffers[0][0], NULL);
                    vkDestroyImageView(device, textureViews[0], NULL);
                    vkDestroySampler(device, samplers[0], NULL);
                }
                vkUpdateDescriptorSets(device, 1, &wrong, 0, NULL); // must not mutate reserved set
                vkDestroyPipeline(device, pipeline, NULL);          // must not destroy reserved native pipeline
                if (dynamic)
                    vkDestroyImageView(device, views[0], NULL); // directly referenced attachment, no framebuffer
                else
                    vkDestroyFramebuffer(device, frames[0], NULL); // same rule for framebuffer
#endif
                // An unrelated descriptor/UBO may be updated and recorded now.
                void* map = NULL;
                CHECK(vkMapMemory(device, memories[1][0], 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS);
                vkUnmapMemory(device, memories[1][0]);
                vkUpdateDescriptorSets(device, 1, &writes[1], 0, NULL);
            }
        }
        if (phase) {
            VkSemaphoreSignalInfo sig = {
                .sType = VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO, .semaphore = timeline, .value = 1};
            CHECK(signalHost(device, &sig) == VK_SUCCESS);
        }
        if (privateFence) {
            if (phase)
                CHECK(vkDeviceWaitIdle(device) == VK_SUCCESS);
            else
                CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        }
        for (unsigned i = 0; i < 2; i++) {
            if (!privateFence)
                CHECK(vkWaitForFences(device, 1, &fences[i], VK_TRUE, UINT64_MAX) == VK_SUCCESS);
            uint32_t* pixels;
            CHECK(vkMapMemory(device, memories[i][1], 0, VK_WHOLE_SIZE, 0, (void**)&pixels) == VK_SUCCESS);
            if (!(memFlags[i][1] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
                VkMappedMemoryRange mr = {
                    .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[i][1], .size = VK_WHOLE_SIZE};
                CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mr) == VK_SUCCESS);
            }
            unsigned drawn = 0;
            for (unsigned y = 0; y < Side; y++)
                for (unsigned x = 0; x < Side; x++) {
                    float px = x + .5f, py = y + .5f;
                    bool inside = py >= Side / 8 && py < 7 * Side / 8 && px >= Side / 8 + (py - Side / 8) * .5f &&
                                  px < 7 * Side / 8 - (py - Side / 8) * .5f;
                    uint32_t expected = mesh ? palette[i][(y >= Side / 2 ? 2 : 0) + (x >= Side / 2 ? 1 : 0)]
                                        : i  ? 0xff00ff00u
                                             : 0xff0000ffu;
                    CHECK(pixels[y * Side + x] == (inside ? expected : 0xffff0000u));
                    drawn += inside;
                }
            CHECK(drawn == Side * Side * 288 / 1024);
            vkUnmapMemory(device, memories[i][1]);
            if (phase) {
                CHECK(vkFreeDescriptorSets(device, dp, 1, &sets[i]) == VK_SUCCESS);
                CHECK(vkResetCommandBuffer(cmds[i], 0) == VK_SUCCESS);
            }
        }
    }
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    if (timeline)
        vkDestroySemaphore(device, timeline, NULL);
    if (!privateFence)
        for (unsigned i = 0; i < 2; i++)
            vkDestroyFence(device, fences[i], NULL);
    vkFreeCommandBuffers(device, pool, 2, cmds);
    vkDestroyCommandPool(device, pool, NULL);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyDescriptorPool(device, dp, NULL);
    vkDestroyDescriptorSetLayout(device, setLayout, NULL);
    for (unsigned i = 0; i < 2; i++) {
        if (mesh) {
            vkDestroySampler(device, samplers[i], NULL);
            vkDestroyImageView(device, textureViews[i], NULL);
            vkDestroyImage(device, textures[i], NULL);
            vkFreeMemory(device, textureMemory[i], NULL);
        }
        if (frames[i])
            vkDestroyFramebuffer(device, frames[i], NULL);
        vkDestroyImageView(device, views[i], NULL);
        vkDestroyImage(device, images[i], NULL);
        vkFreeMemory(device, imageMemory[i], NULL);
        for (unsigned j = 0; j < (mesh ? 3u : 2u); j++) {
            vkDestroyBuffer(device, buffers[i][j], NULL);
            vkFreeMemory(device, memories[i][j], NULL);
        }
    }
    if (pass)
        vkDestroyRenderPass(device, pass, NULL);
    if (privateFence)
        line("PASS: ready textured native graphics with private fence, queue/device idle and pixels");
    else if (observedPending)
        line("PASS: ready native graphics fence observed NOT_READY before wait");
    else
        line("INFO: ready graphics completed before guest fence polling");
    if (dynamic)
        line("PASS: ready textured dynamic rendering, exact UV pixels and pending attachment view");
    else if (mesh)
        line("PASS: ready textured non-indexed native graphics, distinct vertex+texture resources, per-pixel UV oracle "
             "and pending guards");
    else if (promoted)
        line("PASS: ready legacy/submit2 graphics, two native frames plus FIFO reservation, exact red/green pixel "
             "oracles, per-set retirement");
    else
        line("PASS: Vulkan 1.0 ready legacy graphics, two native frames without enabled timeline extension");
    return 0;
}
