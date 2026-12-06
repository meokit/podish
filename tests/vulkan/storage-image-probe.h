// Produce a real owned RGBA8 texture by compute; retain it in shader-read
// layout for the stock graphics draw, after checking native raw readback.
#include "shaders/compute-sampled-image-spirv.h"
#include "shaders/storage-image-spirv.h"
#include <stdbool.h>

static int storage_image_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                               VkCommandPool pool, VkBuffer readback, VkDeviceMemory readMemory,
                               VkMemoryPropertyFlags readFlags, bool sync2, bool sampledInput, bool arraySeparate,
                               bool fourStorage, uint32_t texels[4], VkImage* outImage, VkDeviceMemory* outMemory,
                               VkImageView* outView) {
    LOAD(vkGetPhysicalDeviceFormatProperties);
    LOAD(vkGetPhysicalDeviceProperties);
    LOAD(vkGetPhysicalDeviceImageFormatProperties);
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkBindImageMemory);
    LOAD(vkCreateSampler);
    LOAD(vkDestroySampler);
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
    LOAD(vkFlushMappedMemoryRanges);
    LOAD(vkInvalidateMappedMemoryRanges);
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
    LOAD(vkCreateComputePipelines);
    LOAD(vkDestroyPipeline);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdBindDescriptorSets);
    LOAD(vkCmdDispatch);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdCopyBufferToImage);
    LOAD(vkCmdClearColorImage);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    PFN_vkCmdPipelineBarrier2KHR barrier2 =
        sync2 ? (PFN_vkCmdPipelineBarrier2KHR)vkGetDeviceProcAddr(device, "vkCmdPipelineBarrier2KHR") : NULL;
    CHECK(!sync2 || barrier2);
    VkFormatProperties fp;
    vkGetPhysicalDeviceFormatProperties(physical, VK_FORMAT_R8G8B8A8_UNORM, &fp);
    CHECK(fp.optimalTilingFeatures & VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT);
    CHECK(!(fp.linearTilingFeatures & VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT));
    VkImageUsageFlags usage = VK_IMAGE_USAGE_STORAGE_BIT | VK_IMAGE_USAGE_SAMPLED_BIT |
                              VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
    VkImageFormatProperties format;
    CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D,
                                                   VK_IMAGE_TILING_OPTIMAL, usage, 0, &format) == VK_SUCCESS);
    CHECK(format.maxMipLevels == 1 && format.maxArrayLayers == 1 && format.sampleCounts == VK_SAMPLE_COUNT_1_BIT &&
          format.maxExtent.width >= 8);
    CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D,
                                                   VK_IMAGE_TILING_LINEAR, usage, 0, &format) != VK_SUCCESS);
    VkPhysicalDeviceProperties pp;
    vkGetPhysicalDeviceProperties(physical, &pp);
    CHECK(!fourStorage ||
          (pp.limits.maxPerStageDescriptorStorageImages >= 4 && pp.limits.maxDescriptorSetStorageImages >= 4));
    unsigned imageCount = fourStorage ? 4 : 2;
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkImage images[4];
    VkDeviceMemory memory[4];
    VkImageView views[4];
    for (unsigned i = 0; i < imageCount; ++i) {
        VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                                .imageType = VK_IMAGE_TYPE_2D,
                                .format = VK_FORMAT_R8G8B8A8_UNORM,
                                .extent = {8, 8, 1},
                                .mipLevels = 1,
                                .arrayLayers = 1,
                                .samples = VK_SAMPLE_COUNT_1_BIT,
                                .usage = usage};
        if (!i && arraySeparate) {
            ci.mipLevels = 3;
            ci.arrayLayers = 4;
            ci.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
            CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, ci.format, ci.imageType, ci.tiling, ci.usage, 0,
                                                           &format) == VK_SUCCESS);
            CHECK(format.maxMipLevels >= 3 && format.maxArrayLayers >= 4);
        }
        CHECK(vkCreateImage(device, &ci, NULL, &images[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetImageMemoryRequirements(device, images[i], &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
            ++type;
        CHECK(type < mp.memoryTypeCount);
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &memory[i]) == VK_SUCCESS);
        CHECK(vkBindImageMemory(device, images[i], memory[i], 0) == VK_SUCCESS);
        VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                    .image = images[i],
                                    .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                    .format = ci.format,
                                    .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
        if (!i && arraySeparate) {
            vi.viewType = VK_IMAGE_VIEW_TYPE_2D_ARRAY;
            vi.subresourceRange = (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 1, 2, 1, 2};
        }
        CHECK(vkCreateImageView(device, &vi, NULL, &views[i]) == VK_SUCCESS);
    }
    VkBuffer upload = VK_NULL_HANDLE;
    VkDeviceMemory uploadMemory = VK_NULL_HANDLE;
    uint32_t* map;
    if (!arraySeparate) {
        VkBufferCreateInfo bi = {
            .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = 256, .usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT};
        CHECK(vkCreateBuffer(device, &bi, NULL, &upload) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetBufferMemoryRequirements(device, upload, &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) ||
                !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
            ++type;
        CHECK(type < mp.memoryTypeCount);
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &uploadMemory) == VK_SUCCESS);
        CHECK(vkBindBufferMemory(device, upload, uploadMemory, 0) == VK_SUCCESS);
        CHECK(vkMapMemory(device, uploadMemory, 0, VK_WHOLE_SIZE, 0, (void**)&map) == VK_SUCCESS);
        for (unsigned y = 0; y < 8; ++y)
            for (unsigned x = 0; x < 8; ++x)
                map[y * 8 + x] = texels[(y >= 4 ? 2 : 0) + (x >= 4 ? 1 : 0)];
        if (!(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = uploadMemory, .size = VK_WHOLE_SIZE};
            CHECK(vkFlushMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
        vkUnmapMemory(device, uploadMemory);
    }
    VkCommandBufferAllocateInfo cai = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkCommandBuffer cmd;
    VkImageMemoryBarrier ib = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                               .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                               .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                               .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    // One typed barrier in each call, with the same resource state model
    // for the ordinary and synchronization2 promoted spellings.
#define STORAGE_BARRIER(imageHandle, oldL, newL, srcS, dstS, srcA, dstA)                                               \
    do {                                                                                                               \
        if (sync2) {                                                                                                   \
            VkImageMemoryBarrier2 b2 = {                                                                               \
                .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,                                                     \
                .srcStageMask = (srcS),                                                                                \
                .dstStageMask = (dstS),                                                                                \
                .srcAccessMask = (oldL) == VK_IMAGE_LAYOUT_GENERAL                                                     \
                                     ? ((srcA) & VK_ACCESS_SHADER_READ_BIT ? VK_ACCESS_2_SHADER_STORAGE_READ_BIT       \
                                                                           : VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT)     \
                                     : (srcA),                                                                         \
                .dstAccessMask = (newL) == VK_IMAGE_LAYOUT_GENERAL                                                     \
                                     ? ((dstA) & VK_ACCESS_SHADER_READ_BIT ? VK_ACCESS_2_SHADER_STORAGE_READ_BIT       \
                                                                           : VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT)     \
                                     : (dstA),                                                                         \
                .oldLayout = (oldL),                                                                                   \
                .newLayout = (newL),                                                                                   \
                .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,                                                        \
                .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,                                                        \
                .image = (imageHandle),                                                                                \
                .subresourceRange = ib.subresourceRange};                                                              \
            VkDependencyInfo dep = {.sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,                                        \
                                    .imageMemoryBarrierCount = 1,                                                      \
                                    .pImageMemoryBarriers = &b2};                                                      \
            barrier2(cmd, &dep);                                                                                       \
        } else {                                                                                                       \
            ib.image = (imageHandle);                                                                                  \
            ib.oldLayout = (oldL);                                                                                     \
            ib.newLayout = (newL);                                                                                     \
            ib.srcAccessMask = (VkAccessFlags)(srcA);                                                                  \
            ib.dstAccessMask = (VkAccessFlags)(dstA);                                                                  \
            vkCmdPipelineBarrier(cmd, (srcS), (dstS), 0, 0, NULL, 0, NULL, 1, &ib);                                    \
        }                                                                                                              \
    } while (0)
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    if (arraySeparate)
        ib.subresourceRange = (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 1, 2, 1, 2};
    STORAGE_BARRIER(images[0], VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, VK_ACCESS_TRANSFER_WRITE_BIT);
    VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, .imageExtent = {8, 8, 1}};
    if (arraySeparate) {
        for (unsigned layer = 0; layer < 2; ++layer)
            for (unsigned mip = 0; mip < 2; ++mip) {
                uint32_t c = texels[layer * 2 + mip];
                VkClearColorValue v = {
                    .float32 = {(c & 255) / 255.0f, ((c >> 8) & 255) / 255.0f, ((c >> 16) & 255) / 255.0f, 1}};
                VkImageSubresourceRange cell = {VK_IMAGE_ASPECT_COLOR_BIT, mip + 1, 1, layer + 1, 1};
                vkCmdClearColorImage(cmd, images[0], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &v, 1, &cell);
            }
    } else
        vkCmdCopyBufferToImage(cmd, upload, images[0], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copy);
    STORAGE_BARRIER(images[0], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    sampledInput ? VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_GENERAL,
                    VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT,
                    sampledInput && sync2 ? VK_ACCESS_2_SHADER_SAMPLED_READ_BIT : VK_ACCESS_SHADER_READ_BIT);
    if (fourStorage) {
        STORAGE_BARRIER(images[2], VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0,
                        VK_ACCESS_TRANSFER_WRITE_BIT);
        VkClearColorValue second = {.float32 = {128 / 255.0f, 64 / 255.0f, 192 / 255.0f, 1}};
        vkCmdClearColorImage(cmd, images[2], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &second, 1, &ib.subresourceRange);
        STORAGE_BARRIER(images[2], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_GENERAL,
                        VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                        VK_ACCESS_TRANSFER_WRITE_BIT, VK_ACCESS_SHADER_READ_BIT);
    }
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    ib.subresourceRange = (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    if (upload) {
        vkDestroyBuffer(device, upload, NULL);
        vkFreeMemory(device, uploadMemory, NULL);
    }
    VkSampler sampler = VK_NULL_HANDLE;
    if (sampledInput) {
        VkSamplerCreateInfo sci = {.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
                                   .magFilter = VK_FILTER_NEAREST,
                                   .minFilter = VK_FILTER_NEAREST,
                                   .mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST,
                                   .addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                   .addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                   .addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                   .maxLod = arraySeparate ? 1.0f : 0};
        CHECK(vkCreateSampler(device, &sci, NULL, &sampler) == VK_SUCCESS);
    }
    VkDescriptorSetLayoutBinding bindings[4] = {
        {0,
         arraySeparate  ? VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE
         : sampledInput ? VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER
                        : VK_DESCRIPTOR_TYPE_STORAGE_IMAGE,
         1, VK_SHADER_STAGE_COMPUTE_BIT, NULL},
        {1, VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL},
        {2, VK_DESCRIPTOR_TYPE_SAMPLER, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL}};
    unsigned bindingCount = fourStorage ? 4 : arraySeparate ? 3 : 2;
    if (fourStorage) {
        bindings[2] =
            (VkDescriptorSetLayoutBinding){2, VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL};
        bindings[3] =
            (VkDescriptorSetLayoutBinding){3, VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL};
    }
    VkDescriptorSetLayoutCreateInfo si = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                                          .bindingCount = bindingCount,
                                          .pBindings = bindings};
    VkDescriptorSetLayout setLayout;
    CHECK(vkCreateDescriptorSetLayout(device, &si, NULL, &setLayout) == VK_SUCCESS);
    VkDescriptorPoolSize ps[3] = {
        {VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, fourStorage    ? 4
                                           : sampledInput ? 1
                                                          : 2},
        {arraySeparate ? VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE : VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1},
        {VK_DESCRIPTOR_TYPE_SAMPLER, 1}};
    VkDescriptorPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                     .maxSets = 1,
                                     .poolSizeCount = arraySeparate  ? 3
                                                      : sampledInput ? 2
                                                                     : 1,
                                     .pPoolSizes = ps};
    VkDescriptorPool descriptorPool;
    CHECK(vkCreateDescriptorPool(device, &pi, NULL, &descriptorPool) == VK_SUCCESS);
    VkDescriptorSetAllocateInfo dai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                       .descriptorPool = descriptorPool,
                                       .descriptorSetCount = 1,
                                       .pSetLayouts = &setLayout};
    VkDescriptorSet set;
    CHECK(vkAllocateDescriptorSets(device, &dai, &set) == VK_SUCCESS);
    VkDescriptorImageInfo infos[4] = {
        {arraySeparate ? VK_NULL_HANDLE : sampler, views[0],
         sampledInput ? VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_GENERAL},
        {0, views[1], VK_IMAGE_LAYOUT_GENERAL},
        {sampler, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED}};
    if (fourStorage) {
        infos[2] = (VkDescriptorImageInfo){0, views[2], VK_IMAGE_LAYOUT_GENERAL};
        infos[3] = (VkDescriptorImageInfo){0, views[3], VK_IMAGE_LAYOUT_GENERAL};
    }
    VkWriteDescriptorSet writes[4];
    for (unsigned i = 0; i < bindingCount; ++i)
        writes[i] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                           .dstSet = set,
                                           .dstBinding = i,
                                           .descriptorCount = 1,
                                           .descriptorType = bindings[i].descriptorType,
                                           .pImageInfo = &infos[i]};
    vkUpdateDescriptorSets(device, bindingCount, writes, 0, NULL);
    VkPipelineLayoutCreateInfo pli = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &setLayout};
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &pli, NULL, &layout) == VK_SUCCESS);
    VkShaderModuleCreateInfo mi = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = sampledInput ? sizeof(compute_sampled_image_comp)
                                                            : sizeof(storage_image_transform),
                                   .pCode = sampledInput ? compute_sampled_image_comp : storage_image_transform};
    if (arraySeparate) {
        mi.pCode = compute_sampled_array_separate_comp;
        mi.codeSize = sizeof(compute_sampled_array_separate_comp);
    }
    if (fourStorage) {
        mi.pCode = storage_image_four_comp;
        mi.codeSize = sizeof(storage_image_four_comp);
    }
    VkShaderModule shader = VK_NULL_HANDLE;
#ifdef PODISH_VK_DIRECT_PROMOTED
    VkShaderModuleCreateInfo unsafe = mi;
    if (sampledInput) {
        unsafe.codeSize = sizeof(compute_sampled_image_unsupported_comp);
        unsafe.pCode = compute_sampled_image_unsupported_comp;
        CHECK(vkCreateShaderModule(device, &unsafe, NULL, &shader) == VK_ERROR_FEATURE_NOT_PRESENT && !shader);
    }
    unsafe.codeSize = sizeof(storage_image_unsafe_coordinate);
    unsafe.pCode = storage_image_unsafe_coordinate;
    CHECK(vkCreateShaderModule(device, &unsafe, NULL, &shader) == VK_ERROR_FEATURE_NOT_PRESENT && !shader);
    unsafe.codeSize = sizeof(storage_image_unsafe_conditional);
    unsafe.pCode = storage_image_unsafe_conditional;
    CHECK(vkCreateShaderModule(device, &unsafe, NULL, &shader) == VK_ERROR_FEATURE_NOT_PRESENT && !shader);
#endif
    CHECK(vkCreateShaderModule(device, &mi, NULL, &shader) == VK_SUCCESS);
    VkComputePipelineCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                                      .stage = {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                .stage = VK_SHADER_STAGE_COMPUTE_BIT,
                                                .module = shader,
                                                .pName = "main"},
                                      .layout = layout,
                                      .basePipelineIndex = -1};
    VkPipeline pipeline;
    CHECK(vkCreateComputePipelines(device, 0, 1, &ci, NULL, &pipeline) == VK_SUCCESS);
    vkDestroyShaderModule(device, shader, NULL);
#ifdef PODISH_VK_DIRECT_PROMOTED
    for (unsigned invalid = 0; invalid < (fourStorage ? 6u : 5u); ++invalid) {
        if (arraySeparate && invalid == 2)
            continue; // source lacks storage usage
        infos[0].imageView = invalid == 3 ? views[1] : views[0];
        infos[1].imageView = invalid == 2 ? views[0] : views[1];
        if (fourStorage)
            infos[3].imageView = invalid == 5 ? views[1] : views[3];
        vkUpdateDescriptorSets(device, bindingCount, writes, 0, NULL);
        CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        STORAGE_BARRIER(images[1], VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL,
                        VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, 0,
                        VK_ACCESS_SHADER_WRITE_BIT);
        if (fourStorage)
            STORAGE_BARRIER(images[3], VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL,
                            VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, 0,
                            VK_ACCESS_SHADER_WRITE_BIT);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
        vkCmdDispatch(cmd, invalid == 0 ? 3 : invalid == 1 ? 1 : 2, invalid < 2 ? 1 : 2, 1);
        if (invalid == 4)
            vkCmdDispatch(cmd, 2, 2, 1);
        CHECK(vkEndCommandBuffer(cmd) != VK_SUCCESS);
        vkFreeCommandBuffers(device, pool, 1, &cmd);
    }
    infos[0].imageView = views[0];
    infos[1].imageView = views[1];
    if (fourStorage)
        infos[3].imageView = views[3];
    vkUpdateDescriptorSets(device, bindingCount, writes, 0, NULL);
#endif
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    STORAGE_BARRIER(images[1], VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                    VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, 0, VK_ACCESS_SHADER_WRITE_BIT);
    if (fourStorage)
        STORAGE_BARRIER(images[3], VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL,
                        VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, 0,
                        VK_ACCESS_SHADER_WRITE_BIT);
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
    vkCmdDispatch(cmd, 2, 2, 1);
    STORAGE_BARRIER(images[1], VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_SHADER_WRITE_BIT,
                    VK_ACCESS_TRANSFER_READ_BIT);
    vkCmdCopyImageToBuffer(cmd, images[1], VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &copy);
    STORAGE_BARRIER(images[1], VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                    VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, VK_ACCESS_TRANSFER_READ_BIT,
                    VK_ACCESS_SHADER_READ_BIT);
    if (fourStorage) {
        STORAGE_BARRIER(images[3], VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                        VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                        VK_ACCESS_SHADER_WRITE_BIT, VK_ACCESS_TRANSFER_READ_BIT);
        VkBufferImageCopy second = copy;
        second.bufferOffset = 256;
        vkCmdCopyImageToBuffer(cmd, images[3], VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &second);
    }
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    CHECK(vkMapMemory(device, readMemory, 0, VK_WHOLE_SIZE, 0, (void**)&map) == VK_SUCCESS);
    if (!(readFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = readMemory, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    uint32_t secondExpected[4];
    for (unsigned i = 0; i < 4; ++i) {
        uint32_t c = texels[i];
        secondExpected[i] = 0xff4000c0u | ((c & 255) << 8);
        texels[i] = 0xff000000u | ((c >> 16) & 255) | (fourStorage ? 0x8000u : ((c & 255) << 8)) | ((c & 0xff00) << 8);
    }
    for (unsigned y = 0; y < 8; ++y)
        for (unsigned x = 0; x < 8; ++x) {
            unsigned q = (y >= 4 ? 2 : 0) + (x >= 4 ? 1 : 0);
            CHECK(map[y * 8 + x] == texels[q]);
            if (fourStorage)
                CHECK(map[64 + y * 8 + x] == secondExpected[q]);
        }
    vkUnmapMemory(device, readMemory);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyDescriptorPool(device, descriptorPool, NULL);
    vkDestroyDescriptorSetLayout(device, setLayout, NULL);
    if (sampler)
        vkDestroySampler(device, sampler, NULL);
    vkDestroyImageView(device, views[0], NULL);
    vkDestroyImage(device, images[0], NULL);
    vkFreeMemory(device, memory[0], NULL);
    if (fourStorage)
        for (unsigned i = 2; i < 4; ++i) {
            vkDestroyImageView(device, views[i], NULL);
            vkDestroyImage(device, images[i], NULL);
            vkFreeMemory(device, memory[i], NULL);
        }
    *outImage = images[1];
    *outMemory = memory[1];
    *outView = views[1];
#undef STORAGE_BARRIER
    line(sync2 ? "PASS: native storage imageLoad/imageStore 64 texels, sync2 GENERAL transitions and raw readback"
               : "PASS: native storage imageLoad/imageStore 64 texels, legacy GENERAL transitions and raw readback");
    return 0;
}
