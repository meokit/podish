// Sample an actual color or depth image produced by the previous native scope.
// In the depth case two typed descriptors share the view, not the sampler.
#include "shaders/depth-shadow-spirv.h"
#include "shaders/hdr-spirv.h"
#include "shaders/input-attachment-spirv.h"

static int sample_rendered_image(void* loader, VkDevice device, VkQueue queue, VkCommandPool pool, VkImage depth,
                                 VkImageView depthView, VkImage output, VkImageView outputView, VkBuffer readback,
                                 VkDeviceMemory memory, VkMemoryPropertyFlags flags, bool hdr, bool pcf,
                                 bool arrayShadow, VkImageView undefinedView) {
    LOAD(vkCreateSampler);
    LOAD(vkDestroySampler);
    LOAD(vkCreateDescriptorSetLayout);
    LOAD(vkDestroyDescriptorSetLayout);
    LOAD(vkCreateDescriptorPool);
    LOAD(vkDestroyDescriptorPool);
    LOAD(vkAllocateDescriptorSets);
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
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdBindDescriptorSets);
    LOAD(vkCmdDraw);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    VkSampler samplers[3] = {0};
    VkSamplerCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
                              .addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                              .addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                              .addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                              .compareEnable = !hdr,
                              .compareOp = VK_COMPARE_OP_LESS};
    CHECK(vkCreateSampler(device, &si, NULL, &samplers[0]) == VK_SUCCESS);
    si.compareEnable = hdr;
    if (pcf)
        si.magFilter = si.minFilter = VK_FILTER_LINEAR;
    CHECK(vkCreateSampler(device, &si, NULL, &samplers[1]) == VK_SUCCESS);
    if (pcf) {
        si.compareEnable = VK_TRUE;
        si.magFilter = si.minFilter = VK_FILTER_LINEAR;
        CHECK(vkCreateSampler(device, &si, NULL, &samplers[2]) == VK_SUCCESS);
    }
    VkDescriptorSetLayoutBinding bindings[3] = {
        {3, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, NULL},
        {7, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, NULL},
        {9, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, NULL}};
    unsigned bindingCount = hdr ? 1 : pcf ? 3 : 2;
    VkDescriptorSetLayoutCreateInfo dli = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                                           .bindingCount = bindingCount,
                                           .pBindings = bindings};
    VkDescriptorSetLayout dsl;
    CHECK(vkCreateDescriptorSetLayout(device, &dli, NULL, &dsl) == VK_SUCCESS);
    VkDescriptorPoolSize ps = {VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, bindingCount};
    VkDescriptorPoolCreateInfo dpi = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, .maxSets = 1, .poolSizeCount = 1, .pPoolSizes = &ps};
    VkDescriptorPool dp;
    CHECK(vkCreateDescriptorPool(device, &dpi, NULL, &dp) == VK_SUCCESS);
    VkDescriptorSetAllocateInfo dai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                       .descriptorPool = dp,
                                       .descriptorSetCount = 1,
                                       .pSetLayouts = &dsl};
    VkDescriptorSet set;
    CHECK(vkAllocateDescriptorSets(device, &dai, &set) == VK_SUCCESS);
    VkDescriptorImageInfo infos[3] = {{samplers[0], depthView, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL},
                                      {samplers[1], depthView, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL},
                                      {samplers[2], depthView, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL}};
    VkWriteDescriptorSet writes[3];
    for (unsigned i = 0; i < bindingCount; i++)
        writes[i] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                           .dstSet = set,
                                           .dstBinding = bindings[i].binding,
                                           .descriptorCount = 1,
                                           .descriptorType = bindings[i].descriptorType,
                                           .pImageInfo = &infos[i]};
    VkPipelineLayoutCreateInfo pli = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &dsl};
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &pli, NULL, &layout) == VK_SUCCESS);
    VkAttachmentDescription a = {.format = VK_FORMAT_R8G8B8A8_UNORM,
                                 .samples = VK_SAMPLE_COUNT_1_BIT,
                                 .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                 .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                 .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                                 .stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                 .initialLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                 .finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkAttachmentReference cr = {0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription sub = {
        .pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS, .colorAttachmentCount = 1, .pColorAttachments = &cr};
    VkRenderPassCreateInfo rpi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                  .attachmentCount = 1,
                                  .pAttachments = &a,
                                  .subpassCount = 1,
                                  .pSubpasses = &sub};
    VkRenderPass pass;
    CHECK(vkCreateRenderPass(device, &rpi, NULL, &pass) == VK_SUCCESS);
    VkFramebufferCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                   .renderPass = pass,
                                   .attachmentCount = 1,
                                   .pAttachments = &outputView,
                                   .width = 32,
                                   .height = 32,
                                   .layers = 1};
    VkFramebuffer frame;
    CHECK(vkCreateFramebuffer(device, &fci, NULL, &frame) == VK_SUCCESS);
    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .pName = "main"},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .pName = "main"}};
    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .pCode = input_attachment_vert,
                                   .codeSize = sizeof(input_attachment_vert)};
    CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[0].module) == VK_SUCCESS);
    sm.pCode = hdr           ? hdr_sample_frag
               : arrayShadow ? depth_shadow_array_frag
               : pcf         ? depth_shadow_pcf_frag
                             : depth_shadow_frag;
    sm.codeSize = hdr           ? sizeof(hdr_sample_frag)
                  : arrayShadow ? sizeof(depth_shadow_array_frag)
                  : pcf         ? sizeof(depth_shadow_pcf_frag)
                                : sizeof(depth_shadow_frag);
    CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[1].module) == VK_SUCCESS);
    VkPipelineVertexInputStateCreateInfo vsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo asi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                  .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport vp = {.width = 32, .height = 32, .maxDepth = 1};
    VkRect2D sc = {.extent = {32, 32}};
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
    VkPipeline pipeline;
    CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipeline) == VK_SUCCESS);
    for (unsigned i = 0; i < 2; i++)
        vkDestroyShaderModule(device, stages[i].module, NULL);
    unsigned attempts = 1;
#ifdef PODISH_VK_DIRECT_PROMOTED
    attempts = undefinedView ? 3 : 2;
#endif
    for (unsigned attempt = 0; attempt < attempts; attempt++) {
        bool bad = attempt + 1 < attempts;
        bool badView = undefinedView && attempt == 1;
        infos[0].sampler = bad && !badView ? samplers[1] : samplers[0];
        infos[0].imageView = badView ? undefinedView : depthView;
        vkUpdateDescriptorSets(device, bindingCount, writes, 0, NULL);
        VkCommandBufferAllocateInfo cai = {
            .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
        VkCommandBufferBeginInfo bi = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        VkCommandBuffer cmd;
        CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &bi) == VK_SUCCESS);
        VkImageMemoryBarrier ib = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                   .srcAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT |
                                                    VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
                                   .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
                                   .oldLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                                   .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                                   .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                   .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                   .image = depth,
                                   .subresourceRange = {VK_IMAGE_ASPECT_DEPTH_BIT, 0, 1, 0, 1}};
        if (arrayShadow) {
            ib.subresourceRange.baseArrayLayer = 1;
            ib.subresourceRange.layerCount = 2;
        }
        if (hdr) {
            ib.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            ib.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            ib.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
        }
        vkCmdPipelineBarrier(cmd,
                             hdr ? VK_PIPELINE_STAGE_TRANSFER_BIT
                                 : VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT |
                                       VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
                             VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, NULL, 0, NULL, 1, &ib);
        VkClearValue clear = {.color.float32 = {1, 0, 1, 1}};
        VkRenderPassBeginInfo rbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                     .renderPass = pass,
                                     .framebuffer = frame,
                                     .renderArea = {.extent = {32, 32}},
                                     .clearValueCount = 1,
                                     .pClearValues = &clear};
        vkCmdBeginRenderPass(cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &set, 0, NULL);
        vkCmdDraw(cmd, 3, 1, 0, 0);
        vkCmdEndRenderPass(cmd);
        if (bad) {
            CHECK(vkEndCommandBuffer(cmd) != VK_SUCCESS);
            vkFreeCommandBuffers(device, pool, 1, &cmd);
            continue;
        }
        ib.image = output;
        ib.subresourceRange = (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        ib.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        ib.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        ib.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        ib.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0,
                             NULL, 0, NULL, 1, &ib);
        VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, .imageExtent = {32, 32, 1}};
        vkCmdCopyImageToBuffer(cmd, output, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &copy);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS && vkQueueWaitIdle(queue) == VK_SUCCESS);
        vkFreeCommandBuffers(device, pool, 1, &cmd);
    }
    uint32_t* pixels;
    CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, (void**)&pixels) == VK_SUCCESS);
    if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange mr = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mr) == VK_SUCCESS);
    }
    unsigned occluded = 0, fractional = 0;
    for (unsigned y = 0; y < 32; y++)
        for (unsigned x = 0; x < 32; x++) {
            float px = x + .5f, py = y + .5f;
            bool inside = py >= 4 && py < 28 && px >= 4 + (py - 4) * .5f && px < 28 - (py - 4) * .5f;
            bool patch = x >= 12 && x < 16 && y >= 12 && y < 16;
            if (hdr) {
                bool corner = x < 4 && y < 4;
                uint32_t expect = inside ? 0xbf0060ffu : corner ? 0x8040ff00u : 0xff6000bfu;
                for (unsigned ch = 0; ch < 4; ch++) {
                    int diff = (int)((pixels[y * 32 + x] >> (ch * 8)) & 255) - (int)((expect >> (ch * 8)) & 255);
                    CHECK(diff >= -1 && diff <= 1);
                }
            } else if (arrayShadow) {
                uint32_t expected = x >= 16 ? 0xffffffbfu : inside ? (patch ? 0xff000000u : 0xff000040u) : 0xff00ffffu;
                CHECK(pixels[y * 32 + x] == expected);
            } else if (pcf) {
                unsigned lit = 0;
                for (unsigned dy = 0; dy < 2; dy++)
                    for (unsigned dx = 0; dx < 2; dx++) {
                        float sx = (x + dx < 32 ? x + dx : 31) + .5f, sy = (y + dy < 32 ? y + dy : 31) + .5f;
                        bool occludedTap = sy >= 4 && sy < 28 && sx >= 4 + (sy - 4) * .5f && sx < 28 - (sy - 4) * .5f;
                        lit += !occludedTap;
                    }
                uint32_t actual = pixels[y * 32 + x],
                         expected = inside ? (patch ? 0xff000000u : 0xff000040u) : 0xff00ffffu;
                CHECK((actual & 0xff00ffffu) == expected);
                int diff = (int)((actual >> 16) & 255) - (int)((lit * 255 + 2) / 4);
                CHECK(diff >= -1 && diff <= 1);
                fractional += lit > 0 && lit < 4;
            } else
                CHECK(pixels[y * 32 + x] == (inside ? (patch ? 0xff000000u : 0xff000040u) : 0xffffffffu));
            occluded += inside;
        }
    CHECK(occluded == 288);
    if (pcf)
        CHECK(fractional > 0);
    vkUnmapMemory(device, memory);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyFramebuffer(device, frame, NULL);
    vkDestroyRenderPass(device, pass, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyDescriptorPool(device, dp, NULL);
    vkDestroyDescriptorSetLayout(device, dsl, NULL);
    for (unsigned i = 0; i < (pcf ? 3u : 2u); i++)
        vkDestroySampler(device, samplers[i], NULL);
    if (arrayShadow)
        line("PASS: native depth array shadow, physical layers 1/2, 1024 raw+compare pixels");
    else if (pcf)
        line("PASS: native hardware PCF, 1024 four-tap comparison pixels including fractional edge values");
    else
        line(hdr ? "PASS: native RGBA16F rendered values sampled into RGBA8, 1024 HDR-to-color pixels"
                 : "PASS: actual depth attachment -> raw depth and implicit/explicit compare sampler, 288 occluded / "
                   "736 "
                   "lit pixels");
    return 0;
}
