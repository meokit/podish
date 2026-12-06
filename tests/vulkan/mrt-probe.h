// Actual multiple color attachment graphics, per-slot LOAD/CLEAR and
// batch CmdClearAttachments; all three native render-scope ABIs.
#include "depth-shadow-sample.h"
#include "shaders/layer3-spirv.h"
#include "shaders/mrt-format-spirv.h"
#include "shaders/mrt-spirv.h"
#include <stdbool.h>
static uint32_t mrt_swap_rb(uint32_t pixel) {
    return (pixel & 0xff00ff00u) | ((pixel & 0x000000ffu) << 16) | ((pixel & 0x00ff0000u) >> 16);
}
static bool mrt_pixel_eq(uint32_t actual, uint32_t expected, bool allowRounding) {
    if (!allowRounding)
        return actual == expected;
    for (unsigned ch = 0; ch < 4; ch++) {
        int diff = (int)((actual >> (ch * 8)) & 255) - (int)((expected >> (ch * 8)) & 255);
        if (diff < -1 || diff > 1)
            return false;
    }
    return true;
}
static int mrt_probe_depth_ex(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                              VkCommandPool pool, unsigned count, unsigned mode, bool independent, unsigned layers,
                              bool layerOutput, VkFormat extraFormat, VkFormat depthFormat, bool arrayShadow) {
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetPhysicalDeviceProperties);
    LOAD(vkGetPhysicalDeviceFormatProperties);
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
    LOAD(vkCmdClearColorImage);
    LOAD(vkCmdClearDepthStencilImage);
    LOAD(vkCmdClearAttachments);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdDraw);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkCreateBuffer);
    LOAD(vkDestroyBuffer);
    LOAD(vkGetBufferMemoryRequirements);
    LOAD(vkBindBufferMemory);
    PFN_vkCreateRenderPass2KHR create2 =
        (PFN_vkCreateRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCreateRenderPass2KHR");
    PFN_vkCmdBeginRenderPass2KHR begin2 =
        (PFN_vkCmdBeginRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCmdBeginRenderPass2KHR");
    PFN_vkCmdEndRenderPass2KHR end2 = (PFN_vkCmdEndRenderPass2KHR)vkGetDeviceProcAddr(device, "vkCmdEndRenderPass2KHR");
    PFN_vkCmdBeginRenderingKHR beginDynamic =
        (PFN_vkCmdBeginRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdBeginRenderingKHR");
    PFN_vkCmdEndRenderingKHR endDynamic = (PFN_vkCmdEndRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdEndRenderingKHR");
    CHECK(create2 && begin2 && end2 && beginDynamic && endDynamic);
    CHECK((count == 2 || count == 4 || count == 8) && mode <= 2 &&
          (layers == 1 || layers >= 16 && count == 2 && !independent));
    const bool depthOnly = depthFormat != VK_FORMAT_D32_SFLOAT_S8_UINT;
    const VkImageAspectFlags depthAspect = VK_IMAGE_ASPECT_DEPTH_BIT | (depthOnly ? 0 : VK_IMAGE_ASPECT_STENCIL_BIT);
    const bool hdr = extraFormat == VK_FORMAT_R16G16B16A16_SFLOAT;
    const bool extraAttachment = extraFormat != VK_FORMAT_R8G8B8A8_UNORM;
    const bool extraSrgb = extraFormat == VK_FORMAT_R8G8B8A8_SRGB || extraFormat == VK_FORMAT_B8G8R8A8_SRGB;
    const bool extraBgra = extraFormat == VK_FORMAT_B8G8R8A8_UNORM || extraFormat == VK_FORMAT_B8G8R8A8_SRGB;
    if (extraAttachment) {
        CHECK(count == 2 && layers == 1 && !independent && !layerOutput);
        VkFormatProperties fp;
        vkGetPhysicalDeviceFormatProperties(physical, extraFormat, &fp);
        CHECK(fp.optimalTilingFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT);
        if (hdr)
            CHECK(fp.optimalTilingFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT);
    }
    bool pcf = false;
    if (depthOnly) {
        VkFormatProperties fp;
        VkImageFormatProperties ip;
        vkGetPhysicalDeviceFormatProperties(physical, depthFormat, &fp);
        pcf = !arrayShadow && (fp.optimalTilingFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT) != 0;
        CHECK((fp.optimalTilingFeatures & VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT) && !fp.linearTilingFeatures);
        CHECK(vkGetPhysicalDeviceImageFormatProperties(
                  physical, depthFormat, VK_IMAGE_TYPE_2D, VK_IMAGE_TILING_OPTIMAL,
                  VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, 0, &ip) == VK_SUCCESS);
        CHECK((ip.sampleCounts & VK_SAMPLE_COUNT_1_BIT) && ip.maxArrayLayers == 1 && ip.maxMipLevels == 1);
        if (arrayShadow) {
            CHECK(vkGetPhysicalDeviceImageFormatProperties(
                      physical, depthFormat, VK_IMAGE_TYPE_2D, VK_IMAGE_TILING_OPTIMAL,
                      VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_SAMPLED_BIT |
                          VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                      0, &ip) == VK_SUCCESS);
            if (ip.maxArrayLayers < 4) {
                line("SKIP: native depth sampled array has fewer than four layers");
                return 0;
            }
            CHECK(ip.maxMipLevels == 1 && ip.sampleCounts == VK_SAMPLE_COUNT_1_BIT);
        }
    }
    VkPhysicalDeviceProperties props;
    vkGetPhysicalDeviceProperties(physical, &props);
    CHECK(props.limits.maxColorAttachments >= count && props.limits.maxFragmentOutputAttachments >= count &&
          props.limits.maxFramebufferLayers >= layers);
    enum { Side = 32, Pixels = Side * Side, Slice = Pixels * 4, Max = 8 };
    const unsigned depth = count < Max, total = count + depth;
    const VkDeviceSize budget = layers <= 64 ? 2u * 1024 * 1024 : layers <= 128 ? 4u * 1024 * 1024 : 8u * 1024 * 1024;
    VkDeviceSize charged = 0;
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkImage images[Max + 1];
    VkDeviceMemory memories[Max + 1];
    VkImageView views[Max + 1], singleViews[Max + 1] = {0};
    VkFormat formats[Max];
    VkClearValue clear[Max];
    VkClearAttachment rectClear[Max];
    uint32_t background[Max], patch[Max], drawn[Max];
    VkImageSubresourceRange colorRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, layers};
    VkImageSubresourceRange depthRange = {depthAspect, 0, 1, arrayShadow ? 1 : 0, layers};
    for (unsigned i = 0; i < total; i++) {
        VkImageCreateInfo ci = {
            .sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
            .imageType = VK_IMAGE_TYPE_2D,
            .format = i < count ? (i == 1 ? extraFormat : VK_FORMAT_R8G8B8A8_UNORM) : depthFormat,
            .extent = {Side, Side, 1},
            .mipLevels = 1,
            .arrayLayers = arrayShadow && i == count ? 4 : layers,
            .samples = VK_SAMPLE_COUNT_1_BIT,
            .usage = i < count ? VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT |
                                     VK_IMAGE_USAGE_TRANSFER_DST_BIT | (i == 1 && hdr ? VK_IMAGE_USAGE_SAMPLED_BIT : 0)
                               : VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT |
                                     (depthOnly ? VK_IMAGE_USAGE_SAMPLED_BIT : 0)};
        CHECK(vkCreateImage(device, &ci, NULL, &images[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetImageMemoryRequirements(device, images[i], &req);
        CHECK(req.size <= budget - charged);
        charged += req.size;
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
            ++type;
        CHECK(type < mp.memoryTypeCount);
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &memories[i]) == VK_SUCCESS);
        CHECK(vkBindImageMemory(device, images[i], memories[i], 0) == VK_SUCCESS);
        VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                    .image = images[i],
                                    .viewType = layers == 1 ? VK_IMAGE_VIEW_TYPE_2D : VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                                    .format = ci.format,
                                    .subresourceRange = i < count ? colorRange : depthRange};
#ifdef PODISH_VK_DIRECT_PROMOTED
        if (depthOnly && i == count) {
            VkImageView bad = VK_NULL_HANDLE;
            vi.subresourceRange.aspectMask = VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT;
            CHECK(vkCreateImageView(device, &vi, NULL, &bad) != VK_SUCCESS && !bad);
            vi.subresourceRange = depthRange;
        }
#endif
        CHECK(vkCreateImageView(device, &vi, NULL, &views[i]) == VK_SUCCESS);
        if (layers > 1 && !layerOutput) {
            vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
            vi.subresourceRange.baseArrayLayer = layers - 1;
            vi.subresourceRange.layerCount = 1;
            CHECK(vkCreateImageView(device, &vi, NULL, &singleViews[i]) == VK_SUCCESS);
        }
        if (i < count) {
            formats[i] = ci.format;
            unsigned r = 16 + 7 * i, g = 32 + i, b = 48;
            background[i] = 0xff000000u | (b << 16) | (g << 8) | r;
            clear[i] = (VkClearValue){.color.float32 = {r / 255.0f, g / 255.0f, b / 255.0f, 1}};
            patch[i] = 0xff204000u | (128 + i);
            rectClear[i] =
                (VkClearAttachment){.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                                    .colorAttachment = i,
                                    .clearValue.color.float32 = {(128 + i) / 255.0f, 64 / 255.0f, 32 / 255.0f, 1}};
            drawn[i] = 0xff000000u | ((i & 1) ? 255u : 0) | ((i & 2) ? 0xff00u : 0) | ((i & 4) ? 0xff0000u : 0);
            if (i == 1 && extraAttachment)
                drawn[i] = extraSrgb ? 0x9fe1bc89u : 0x9fbf8040u;
            if (i == 1 && extraSrgb) {
                // Independently calculated linear-to-sRGB conversion of
                // background RGB=(23,33,48), patch RGB=(129,64,32).
                background[i] = 0xff786555u;
                patch[i] = 0xff6389bdu;
            }
            if (i == 1 && hdr) {
                clear[i].color = (VkClearColorValue){.float32 = {2, -1, .5, 1}};
                rectClear[i].clearValue.color = (VkClearColorValue){.float32 = {-1, 3, 0, .5}};
            }
            if (i == 1 && extraBgra) {
                background[i] = mrt_swap_rb(background[i]);
                patch[i] = mrt_swap_rb(patch[i]);
                drawn[i] = mrt_swap_rb(drawn[i]);
            }
        }
    }
    VkBuffer buffer;
    VkDeviceMemory memory;
    VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                             .size = (VkDeviceSize)(count + (hdr ? 1 : 0)) * Slice * layers,
                             .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    CHECK(vkCreateBuffer(device, &bi, NULL, &buffer) == VK_SUCCESS);
    VkMemoryRequirements req;
    vkGetBufferMemoryRequirements(device, buffer, &req);
    CHECK(req.size <= budget - charged);
    charged += req.size;
    uint32_t type = 0;
    while (type < mp.memoryTypeCount && (!(req.memoryTypeBits & (1u << type)) ||
                                         !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
        ++type;
    CHECK(type < mp.memoryTypeCount);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    CHECK(vkAllocateMemory(device, &ai, NULL, &memory) == VK_SUCCESS);
    CHECK(vkBindBufferMemory(device, buffer, memory, 0) == VK_SUCCESS);
    VkMemoryPropertyFlags flags = mp.memoryTypes[type].propertyFlags;
    VkRenderPass pass = VK_NULL_HANDLE;
    VkFramebuffer frame = VK_NULL_HANDLE, singleFrame = VK_NULL_HANDLE;
    VkAttachmentDescription at[Max + 1] = {0};
    VkAttachmentReference refs[Max], dr = {count, VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL};
    VkAttachmentDescription2 at2[Max + 1] = {0};
    VkAttachmentReference2 refs2[Max], dr2 = {.sType = VK_STRUCTURE_TYPE_ATTACHMENT_REFERENCE_2,
                                              .attachment = count,
                                              .layout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                                              .aspectMask = depthAspect};
    VkRenderingAttachmentInfo rendering[Max], depthRendering = {.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};
    for (unsigned i = 0; i < total; i++) {
        bool isColor = i < count;
        at[i] = (VkAttachmentDescription){
            .format = isColor ? formats[i] : depthFormat,
            .samples = VK_SAMPLE_COUNT_1_BIT,
            .loadOp = isColor && !(i & 1) ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
            .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
            .stencilLoadOp = isColor || depthOnly ? VK_ATTACHMENT_LOAD_OP_DONT_CARE : VK_ATTACHMENT_LOAD_OP_LOAD,
            .stencilStoreOp = isColor || depthOnly ? VK_ATTACHMENT_STORE_OP_DONT_CARE : VK_ATTACHMENT_STORE_OP_STORE,
            .initialLayout = isColor && !(i & 1) ? VK_IMAGE_LAYOUT_UNDEFINED
                             : isColor           ? VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
                                                 : VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
            .finalLayout =
                isColor ? VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL : VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL};
        at2[i] = (VkAttachmentDescription2){.sType = VK_STRUCTURE_TYPE_ATTACHMENT_DESCRIPTION_2,
                                            .format = at[i].format,
                                            .samples = at[i].samples,
                                            .loadOp = at[i].loadOp,
                                            .storeOp = at[i].storeOp,
                                            .stencilLoadOp = at[i].stencilLoadOp,
                                            .stencilStoreOp = at[i].stencilStoreOp,
                                            .initialLayout = at[i].initialLayout,
                                            .finalLayout = at[i].finalLayout};
        if (isColor) {
            refs[i] = (VkAttachmentReference){i, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
            refs2[i] = (VkAttachmentReference2){.sType = VK_STRUCTURE_TYPE_ATTACHMENT_REFERENCE_2,
                                                .attachment = i,
                                                .layout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                                .aspectMask = VK_IMAGE_ASPECT_COLOR_BIT};
            rendering[i] = (VkRenderingAttachmentInfo){.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                                                       .imageView = views[i],
                                                       .imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                                       .loadOp = at[i].loadOp,
                                                       .storeOp = at[i].storeOp,
                                                       .clearValue = clear[i]};
        } else {
            depthRendering.imageView = views[i];
            depthRendering.imageLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
            depthRendering.loadOp = VK_ATTACHMENT_LOAD_OP_LOAD;
            depthRendering.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
        }
    }
    if (mode == 0) {
        VkSubpassDescription sub = {.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                    .colorAttachmentCount = count,
                                    .pColorAttachments = refs,
                                    .pDepthStencilAttachment = depth ? &dr : NULL};
        VkRenderPassCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                     .attachmentCount = total,
                                     .pAttachments = at,
                                     .subpassCount = 1,
                                     .pSubpasses = &sub};
        CHECK(vkCreateRenderPass(device, &ci, NULL, &pass) == VK_SUCCESS);
    } else if (mode == 1) {
        VkSubpassDescription2 sub = {.sType = VK_STRUCTURE_TYPE_SUBPASS_DESCRIPTION_2,
                                     .pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                     .colorAttachmentCount = count,
                                     .pColorAttachments = refs2,
                                     .pDepthStencilAttachment = depth ? &dr2 : NULL};
        VkRenderPassCreateInfo2 ci = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO_2,
                                      .attachmentCount = total,
                                      .pAttachments = at2,
                                      .subpassCount = 1,
                                      .pSubpasses = &sub};
        CHECK(create2(device, &ci, NULL, &pass) == VK_SUCCESS);
    }
    if (mode != 2) {
        VkFramebufferCreateInfo fi = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                      .renderPass = pass,
                                      .attachmentCount = total,
                                      .pAttachments = views,
                                      .width = Side,
                                      .height = Side,
                                      .layers = layers};
#ifdef PODISH_VK_DIRECT_PROMOTED
        // Same extents and usage are not enough: attachment format identity
        // must match the corresponding render-pass slot before native create.
        if (extraAttachment) {
            VkImageView wrong[3] = {views[1], views[0], views[2]};
            fi.pAttachments = wrong;
            VkFramebuffer rejected = VK_NULL_HANDLE;
            CHECK(vkCreateFramebuffer(device, &fi, NULL, &rejected) != VK_SUCCESS && rejected == VK_NULL_HANDLE);
            fi.pAttachments = views;
        }
#endif
        CHECK(vkCreateFramebuffer(device, &fi, NULL, &frame) == VK_SUCCESS);
        if (layers > 1 && !layerOutput) {
            fi.layers = 1;
            fi.pAttachments = singleViews;
            CHECK(vkCreateFramebuffer(device, &fi, NULL, &singleFrame) == VK_SUCCESS);
        }
    }
    VkPipelineLayoutCreateInfo li = {.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &li, NULL, &layout) == VK_SUCCESS);
    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .pName = "main"},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .pName = "main"}};
    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .pCode = layerOutput ? layer3_vert
                                            : depthOnly ? shadow_depth_vert
                                                        : triangle_vert,
                                   .codeSize = layerOutput ? sizeof(layer3_vert)
                                               : depthOnly ? sizeof(shadow_depth_vert)
                                                           : sizeof(triangle_vert)};
    CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[0].module) == VK_SUCCESS);
    sm.pCode = count == 2 ? mrt_2_frag : count == 4 ? mrt_4_frag : mrt_8_frag;
    sm.codeSize = count == 2 ? sizeof(mrt_2_frag) : count == 4 ? sizeof(mrt_4_frag) : sizeof(mrt_8_frag);
    if (extraAttachment) {
        sm.pCode = hdr ? hdr_output_frag : mrt_format_frag;
        sm.codeSize = hdr ? sizeof(hdr_output_frag) : sizeof(mrt_format_frag);
    }
    CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[1].module) == VK_SUCCESS);
    VkPipelineVertexInputStateCreateInfo vsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo asi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                  .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport vp = {.width = Side, .height = Side, .maxDepth = 1};
    VkRect2D scissor = {.extent = {Side, Side}};
    VkPipelineViewportStateCreateInfo vpi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                             .viewportCount = 1,
                                             .pViewports = &vp,
                                             .scissorCount = 1,
                                             .pScissors = &scissor};
    VkPipelineRasterizationStateCreateInfo rsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                                                  .lineWidth = 1};
    VkPipelineMultisampleStateCreateInfo msi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                                .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
    VkPipelineColorBlendAttachmentState cba[Max] = {0};
    for (unsigned i = 0; i < count; i++)
        cba[i].colorWriteMask = 15;
    VkPipelineColorBlendStateCreateInfo cbi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO,
                                               .attachmentCount = count,
                                               .pAttachments = cba};
    if (independent) {
        // Attachment zero uses constant-destination blending; attachment
        // one has blending disabled. Black shader output at zero becomes
        // half the independently cleared background; one remains red.
        cba[0].blendEnable = VK_TRUE;
        cba[0].srcColorBlendFactor = VK_BLEND_FACTOR_ZERO;
        cba[0].dstColorBlendFactor = VK_BLEND_FACTOR_CONSTANT_COLOR;
        cba[0].colorBlendOp = VK_BLEND_OP_ADD;
        cba[0].srcAlphaBlendFactor = VK_BLEND_FACTOR_ONE;
        cba[0].dstAlphaBlendFactor = VK_BLEND_FACTOR_ZERO;
        cba[0].alphaBlendOp = VK_BLEND_OP_ADD;
        cbi.blendConstants[0] = cbi.blendConstants[1] = cbi.blendConstants[2] = 0.5f;
        cbi.blendConstants[3] = 1;
        drawn[0] = 0xff181008u;
    }
    VkPipelineDepthStencilStateCreateInfo dsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,
                                                 .depthTestEnable = VK_TRUE,
                                                 .depthWriteEnable = VK_TRUE,
                                                 .depthCompareOp = VK_COMPARE_OP_LESS};
    VkPipelineRenderingCreateInfo ri = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO,
                                        .colorAttachmentCount = count,
                                        .pColorAttachmentFormats = formats,
                                        .depthAttachmentFormat = depth ? depthFormat : VK_FORMAT_UNDEFINED,
                                        .stencilAttachmentFormat =
                                            depth && !depthOnly ? depthFormat : VK_FORMAT_UNDEFINED};
    VkGraphicsPipelineCreateInfo gpi = {.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                                        .pNext = mode == 2 ? &ri : NULL,
                                        .stageCount = 2,
                                        .pStages = stages,
                                        .pVertexInputState = &vsi,
                                        .pInputAssemblyState = &asi,
                                        .pViewportState = &vpi,
                                        .pRasterizationState = &rsi,
                                        .pMultisampleState = &msi,
                                        .pColorBlendState = &cbi,
                                        .pDepthStencilState = depth ? &dsi : NULL,
                                        .layout = layout,
                                        .renderPass = pass,
                                        .basePipelineIndex = -1};
    VkPipeline pipeline;
#ifdef PODISH_VK_DIRECT_PROMOTED
    if (depthOnly) {
        VkPipeline bad = VK_NULL_HANDLE;
        dsi.stencilTestEnable = VK_TRUE;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &bad) != VK_SUCCESS && !bad);
        dsi.stencilTestEnable = VK_FALSE;
    }
#endif
    CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipeline) == VK_SUCCESS);
    for (unsigned i = 0; i < 2; i++)
        vkDestroyShaderModule(device, stages[i].module, NULL);
    VkCommandBufferAllocateInfo cai = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkCommandBuffer cmd;
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
    // Initialize LOAD colors/depth in separate bounded batches. CLEAR
    // attachments remain undefined (or transitioned for dynamic rendering).
    for (unsigned i = 0; i < total; i++) {
        if (i < count && !(i & 1) && mode != 2)
            continue;
        CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        bool isColor = i < count, init = !isColor || (i & 1);
        uint32_t stage = isColor
                             ? VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT
                             : VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
        uint32_t access =
            isColor ? VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT
                    : VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
        VkImageLayout final =
            isColor ? VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL : VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
        VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                        .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                        .newLayout = init ? VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL : final,
                                        .dstAccessMask = init ? VK_ACCESS_TRANSFER_WRITE_BIT : access,
                                        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .image = images[i],
                                        .subresourceRange = isColor ? colorRange : depthRange};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, init ? VK_PIPELINE_STAGE_TRANSFER_BIT : stage, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        if (init) {
            if (isColor)
                vkCmdClearColorImage(cmd, images[i], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clear[i].color, 1,
                                     &colorRange);
            else {
                VkClearDepthStencilValue ds = {1, 0};
                vkCmdClearDepthStencilImage(cmd, images[i], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &ds, 1, &depthRange);
            }
            barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            barrier.newLayout = final;
            barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            barrier.dstAccessMask = access;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, stage, 0, 0, NULL, 0, NULL, 1, &barrier);
        }
        if (!isColor && arrayShadow) {
            // Only the two visible layers are initialized; physical layers 0/3 stay undefined.
            VkImageSubresourceRange second = {depthAspect, 0, 1, 2, 1};
            barrier.subresourceRange = second;
            barrier.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
            barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            barrier.srcAccessMask = 0;
            barrier.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                                 NULL, 1, &barrier);
            VkClearDepthStencilValue value = {.75f, 0};
            vkCmdClearDepthStencilImage(cmd, images[i], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &value, 1, &second);
            barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            barrier.newLayout = final;
            barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            barrier.dstAccessMask = access;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, stage, 0, 0, NULL, 0, NULL, 1, &barrier);
        }
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        vkFreeCommandBuffers(device, pool, 1, &cmd);
    }
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    if (depth) {
        VkPipelineStageFlags stage =
            VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
        VkAccessFlags access =
            VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
        VkImageMemoryBarrier db = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                   .oldLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                                   .newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                                   .srcAccessMask = access,
                                   .dstAccessMask = access,
                                   .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                   .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                   .image = images[count],
                                   .subresourceRange = depthRange};
        vkCmdPipelineBarrier(cmd, stage, stage, 0, 0, NULL, 0, NULL, 1, &db);
    }
    VkRenderPassBeginInfo rp = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                .renderPass = pass,
                                .framebuffer = frame,
                                .renderArea = {.extent = {Side, Side}},
                                .clearValueCount = count,
                                .pClearValues = clear};
    VkSubpassBeginInfo sb = {.sType = VK_STRUCTURE_TYPE_SUBPASS_BEGIN_INFO, .contents = VK_SUBPASS_CONTENTS_INLINE};
    VkSubpassEndInfo se = {.sType = VK_STRUCTURE_TYPE_SUBPASS_END_INFO};
    VkRenderingInfo dyn = {.sType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                           .renderArea = {.extent = {Side, Side}},
                           .layerCount = layers,
                           .colorAttachmentCount = count,
                           .pColorAttachments = rendering,
                           .pDepthAttachment = depth ? &depthRendering : NULL,
                           .pStencilAttachment = depth && !depthOnly ? &depthRendering : NULL};
    if (mode == 0)
        vkCmdBeginRenderPass(cmd, &rp, VK_SUBPASS_CONTENTS_INLINE);
    else if (mode == 1)
        begin2(cmd, &rp, &sb);
    else
        beginDynamic(cmd, &dyn);
    VkClearRect rect = {
        .rect = {.extent = {4, 4}}, .baseArrayLayer = layers > 1 ? layers / 2 : 0, .layerCount = layers > 1 ? 4 : 1};
    vkCmdClearAttachments(cmd, count, rectClear, 1, &rect);
    if (depthOnly) {
        VkClearAttachment dc = {.aspectMask = VK_IMAGE_ASPECT_DEPTH_BIT, .clearValue.depthStencil = {0, 0}};
        VkClearRect drc = {.rect = {.offset = {12, 12}, .extent = {4, 4}}, .layerCount = 1};
        vkCmdClearAttachments(cmd, 1, &dc, 1, &drc);
    }
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
    vkCmdDraw(cmd, 3, 1, 0, 0);
    if (mode == 0)
        vkCmdEndRenderPass(cmd);
    else if (mode == 1)
        end2(cmd, &se);
    else
        endDynamic(cmd);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    if (layers > 1 && !layerOutput) {
        // Second scope targets just the last underlying layer through
        // a 2D view. Depth at layer zero was written by the first draw;
        // the last layer still has depth=1, so its LESS draw must pass.
        CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        if (depth) {
            VkPipelineStageFlags stage =
                VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
            VkAccessFlags access =
                VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
            VkImageMemoryBarrier db = {
                .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                .oldLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                .newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                .srcAccessMask = access,
                .dstAccessMask = access,
                .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                .image = images[count],
                .subresourceRange = {VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, 0, 1, layers - 1, 1}};
            vkCmdPipelineBarrier(cmd, stage, stage, 0, 0, NULL, 0, NULL, 1, &db);
        }
        if (mode == 0 || mode == 1)
            rp.framebuffer = singleFrame;
        else {
            dyn.layerCount = 1;
            for (unsigned i = 0; i < count; i++)
                rendering[i].imageView = singleViews[i];
            if (depth)
                depthRendering.imageView = singleViews[count];
        }
        if (mode == 0)
            vkCmdBeginRenderPass(cmd, &rp, VK_SUBPASS_CONTENTS_INLINE);
        else if (mode == 1)
            begin2(cmd, &rp, &sb);
        else
            beginDynamic(cmd, &dyn);
        rect.baseArrayLayer = 0;
        rect.layerCount = 1;
        vkCmdClearAttachments(cmd, count, rectClear, 1, &rect);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        vkCmdDraw(cmd, 3, 1, 0, 0);
        if (mode == 0)
            vkCmdEndRenderPass(cmd);
        else if (mode == 1)
            end2(cmd, &se);
        else
            endDynamic(cmd);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        vkFreeCommandBuffers(device, pool, 1, &cmd);
    }
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    for (unsigned i = 0; i < count; i++) {
        VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                        .oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                        .newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                        .srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                        .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
                                        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .image = images[i],
                                        .subresourceRange = colorRange};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0,
                             NULL, 0, NULL, 1, &barrier);
        VkBufferImageCopy region = {.bufferOffset = i * Slice * layers,
                                    .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, layers},
                                    .imageExtent = {Side, Side, 1}};
        vkCmdCopyImageToBuffer(cmd, images[i], VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buffer, 1, &region);
    }
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    void* map;
    CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS);
    if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    for (unsigned i = 0; i < count; i++) {
        if (hdr && i == 1) {
            const uint16_t* half = (const uint16_t*)((const uint8_t*)map + Slice);
            const uint16_t drawnHalf[4] = {0x4200, 0x3800, 0xbc00, 0x3a00};
            const uint16_t clearHalf[4] = {0x4000, 0xbc00, 0x3800, 0x3c00};
            const uint16_t patchHalf[4] = {0xbc00, 0x4200, 0, 0x3800};
            for (unsigned y = 0; y < Side; y++)
                for (unsigned x = 0; x < Side; x++) {
                    float px = x + .5f, py = y + .5f;
                    bool inside = py >= 4 && py < 28 && px >= 4 + (py - 4) * .5f && px < 28 - (py - 4) * .5f;
                    const uint16_t* expected = inside ? drawnHalf : x < 4 && y < 4 ? patchHalf : clearHalf;
                    for (unsigned ch = 0; ch < 4; ch++)
                        CHECK(half[(y * Side + x) * 4 + ch] == expected[ch]);
                }
            continue;
        }
        for (unsigned layer = 0; layer < layers; layer++) {
            const uint32_t* pixels = (const uint32_t*)map + (i * layers + layer) * Pixels;
            bool drawLayer = layerOutput ? layer == 3 : layer == 0 || layer == layers - 1;
            bool patchLayer =
                layers == 1 || (!layerOutput && layer == layers - 1) || (layer >= layers / 2 && layer < layers / 2 + 4);
            unsigned covered = 0, cleared = 0, unchanged = 0;
            for (unsigned j = 0; j < Pixels; j++) {
                if (patchLayer && j / Side < 4 && j % Side < 4) {
                    CHECK(mrt_pixel_eq(pixels[j], patch[i], i == 1 && extraSrgb));
                    ++cleared;
                } else if (depthOnly && j / Side >= 12 && j / Side < 16 && j % Side >= 12 && j % Side < 16) {
                    CHECK(pixels[j] == background[i]);
                    ++unchanged;
                } else if (drawLayer && mrt_pixel_eq(pixels[j], drawn[i], i == 1 && extraAttachment))
                    ++covered;
                else {
                    CHECK(mrt_pixel_eq(pixels[j], background[i], i == 1 && extraSrgb));
                    ++unchanged;
                }
            }
            CHECK(
                covered == (drawLayer ? (depthOnly ? 272u : 288u) : 0u) && cleared == (patchLayer ? 16u : 0u) &&
                unchanged == Pixels - covered - cleared &&
                mrt_pixel_eq(pixels[16 * Side + 16], drawLayer ? drawn[i] : background[i], i == 1 && extraAttachment));
        }
    }
    vkUnmapMemory(device, memory);
    if (depthOnly && !pcf && !arrayShadow)
        line("SKIP: native depth format has no linear filtering; nearest compare remains verified");
    if (depthOnly) {
        VkImageView sampled = views[count], badView = VK_NULL_HANDLE;
        if (arrayShadow) {
            VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                        .image = images[count],
                                        .viewType = VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                                        .format = depthFormat,
                                        .subresourceRange = {depthAspect, 0, 1, 1, 2}};
            CHECK(vkCreateImageView(device, &vi, NULL, &sampled) == VK_SUCCESS);
#ifdef PODISH_VK_DIRECT_PROMOTED
            vi.subresourceRange.baseArrayLayer = 0;
            CHECK(vkCreateImageView(device, &vi, NULL, &badView) == VK_SUCCESS);
#endif
        }
        CHECK(sample_rendered_image(loader, device, queue, pool, images[count], sampled, images[0], views[0], buffer,
                                    memory, flags, false, pcf, arrayShadow, badView) == 0);
        if (arrayShadow)
            vkDestroyImageView(device, sampled, NULL);
        if (badView)
            vkDestroyImageView(device, badView, NULL);
    }
    if (hdr) {
        CHECK(sample_rendered_image(loader, device, queue, pool, images[1], views[1], images[0], views[0], buffer,
                                    memory, flags, true, false, false, VK_NULL_HANDLE) == 0);
        line("PASS: native RGBA16F all 4096 half-float channel words, negative and above-one values");
    }
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    if (singleFrame)
        vkDestroyFramebuffer(device, singleFrame, NULL);
    if (frame)
        vkDestroyFramebuffer(device, frame, NULL);
    if (pass)
        vkDestroyRenderPass(device, pass, NULL);
    for (unsigned i = 0; i < total; i++) {
        if (singleViews[i])
            vkDestroyImageView(device, singleViews[i], NULL);
        vkDestroyImageView(device, views[i], NULL);
        vkDestroyImage(device, images[i], NULL);
        vkFreeMemory(device, memories[i], NULL);
    }
    vkDestroyBuffer(device, buffer, NULL);
    vkFreeMemory(device, memory, NULL);
    if (depthOnly) {
        line(depthFormat == VK_FORMAT_D16_UNORM ? "PASS: native D16 depth-only attachment, 16 depth-rejected pixels"
                                                : "PASS: native D32 depth-only attachment, 16 depth-rejected pixels");
        line(mode == 0   ? "PASS: depth-only RenderPass, 272 drawn + 16 depth-rejected"
             : mode == 1 ? "PASS: depth-only RenderPass2, 272 drawn + 16 depth-rejected"
                         : "PASS: depth-only dynamic rendering, 272 drawn + 16 depth-rejected");
    } else if (hdr) {
        line(mode == 0 ? "PASS: HDR RenderPass" : mode == 1 ? "PASS: HDR RenderPass2" : "PASS: HDR dynamic rendering");
    } else if (extraAttachment) {
        line(extraFormat == VK_FORMAT_R8G8B8A8_SRGB ? "PASS: RGBA8 sRGB native attachment transfer/clear/draw encoding"
             : extraFormat == VK_FORMAT_B8G8R8A8_SRGB
                 ? "PASS: BGRA8 sRGB native attachment transfer/clear/draw encoding"
                 : "PASS: BGRA8 UNORM native attachment transfer/clear/draw byte order");
        line(mode == 0   ? "PASS: mixed-format RenderPass GPU output and raw pixel oracle"
             : mode == 1 ? "PASS: mixed-format RenderPass2 GPU output and raw pixel oracle"
                         : "PASS: mixed-format dynamic rendering GPU output and raw pixel oracle");
    } else if (layerOutput)
        line(mode == 0   ? "PASS: EXT vertex Layer=3/ViewportIndex=0 native RenderPass, all layers"
             : mode == 1 ? "PASS: EXT vertex Layer=3/ViewportIndex=0 native RenderPass2, all layers"
                         : "PASS: EXT vertex Layer=3/ViewportIndex=0 native dynamic rendering, all layers");
    else if (layers > 1) {
        line(layers == 128   ? "PASS: 128 ordinary array/framebuffer layers, native allocation sum <= 4 MiB"
             : layers == 256 ? "PASS: 256 ordinary array/framebuffer layers, native allocation sum <= 8 MiB"
                             : "PASS: ordinary array/framebuffer native allocation sum <= 2 MiB");
        line(mode == 0   ? "PASS: ordinary layered RenderPass default layer draw, partial clear and last-layer 2D "
                           "view/depth, all pixels"
             : mode == 1 ? "PASS: ordinary layered RenderPass2 default layer draw, partial clear and last-layer 2D "
                           "view/depth, all pixels"
                         : "PASS: ordinary layered dynamic rendering default layer draw, partial clear and last-layer "
                           "2D view/depth, all pixels");
    } else if (independent)
        line(mode == 0   ? "PASS: native independentBlend RenderPass, half destination vs unblended red"
             : mode == 1 ? "PASS: native independentBlend RenderPass2, half destination vs unblended red"
                         : "PASS: native independentBlend dynamic rendering, half destination vs unblended red");
    else if (count == 2)
        line(mode == 0   ? "PASS: 2 color attachments RenderPass GPU output/LOAD/CLEAR/clear batch"
             : mode == 1 ? "PASS: 2 color attachments RenderPass2 GPU output/LOAD/CLEAR/clear batch"
                         : "PASS: 2 color attachments dynamic rendering GPU output/LOAD/CLEAR/clear batch");
    else if (count == 4)
        line(mode == 0   ? "PASS: 4 color attachments RenderPass GPU output/LOAD/CLEAR/clear batch"
             : mode == 1 ? "PASS: 4 color attachments RenderPass2 GPU output/LOAD/CLEAR/clear batch"
                         : "PASS: 4 color attachments dynamic rendering GPU output/LOAD/CLEAR/clear batch");
    else
        line(mode == 0   ? "PASS: 8 color attachments RenderPass GPU output/LOAD/CLEAR/clear batch"
             : mode == 1 ? "PASS: 8 color attachments RenderPass2 GPU output/LOAD/CLEAR/clear batch"
                         : "PASS: 8 color attachments dynamic rendering GPU output/LOAD/CLEAR/clear batch");
    return 0;
}

static int mrt_probe_depth(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue, VkCommandPool pool,
                           unsigned count, unsigned mode, bool independent, unsigned layers, bool layerOutput,
                           VkFormat extraFormat, VkFormat depthFormat) {
    return mrt_probe_depth_ex(loader, physical, device, queue, pool, count, mode, independent, layers, layerOutput,
                              extraFormat, depthFormat, false);
}

static int mrt_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue, VkCommandPool pool,
                     unsigned count, unsigned mode, bool independent, unsigned layers, bool layerOutput,
                     VkFormat extraFormat) {
    return mrt_probe_depth(loader, physical, device, queue, pool, count, mode, independent, layers, layerOutput,
                           extraFormat, VK_FORMAT_D32_SFLOAT_S8_UINT);
}
