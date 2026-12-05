#pragma once
#include "shaders/compressed-fixtures.h"
#include <string.h>
// Native same-format copy across nonzero mip/layers, plus aligned partial
// edge block overwrite into an already-defined destination cell.
static int compressed_copy_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                                 VkCommandPool pool, VkImage source, VkBuffer upload, VkBuffer readback,
                                 VkDeviceMemory memory, VkMemoryPropertyFlags flags, const CompressedFixture* format,
                                 VkExtent3D base, VkExtent3D edge) {
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkBindImageMemory);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdUpdateBuffer);
    LOAD(vkCmdCopyBufferToImage);
    LOAD(vkCmdCopyImage);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    const unsigned bytes = format->bytes, bw = format->width, bh = format->height;
    VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                            .imageType = VK_IMAGE_TYPE_2D,
                            .format = format->format,
                            .extent = base,
                            .mipLevels = 2,
                            .arrayLayers = 3,
                            .samples = VK_SAMPLE_COUNT_1_BIT,
                            .usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT |
                                     VK_IMAGE_USAGE_TRANSFER_DST_BIT};
    VkImage clone;
    CHECK(vkCreateImage(device, &ci, NULL, &clone) == VK_SUCCESS);
    VkMemoryRequirements req;
    VkPhysicalDeviceMemoryProperties mp;
    vkGetImageMemoryRequirements(device, clone, &req);
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    unsigned type = 0;
    while (type < mp.memoryTypeCount &&
           (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
        type++;
    CHECK(type < mp.memoryTypeCount);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    VkDeviceMemory allocation;
    CHECK(vkAllocateMemory(device, &ai, NULL, &allocation) == VK_SUCCESS);
    CHECK(vkBindImageMemory(device, clone, allocation, 0) == VK_SUCCESS);
    VkCommandBuffer cmd;
    VkCommandBufferAllocateInfo cai = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    VkImageMemoryBarrier src = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                .oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                                .newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
                                .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
                                .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                .image = source,
                                .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 2, 0, 1}};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                         NULL, 1, &src);
    VkImageMemoryBarrier dst = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                .image = clone,
                                .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 2}};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &dst);
    dst.subresourceRange = (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, 2, 1};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &dst);
    uint8_t initial[64];
    for (unsigned i = 0; i < 4; i++)
        memcpy(initial + i * bytes, format->block[i + 1], bytes);
    vkCmdUpdateBuffer(cmd, upload, 0, 4 * bytes, initial);
    VkMemoryBarrier buf = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                           .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                           .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &buf, 0, NULL, 0,
                         NULL);
    VkBufferImageCopy init = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, .imageExtent = base};
    vkCmdCopyBufferToImage(cmd, upload, clone, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &init);
    // Partial terminal block, legal because both source and destination
    // extents end at their respective mip edges. All other blocks preserved.
    VkImageCopy part = {.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                        .srcOffset = {(int32_t)bw, (int32_t)bh, 0},
                        .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                        .dstOffset = {(int32_t)bw, (int32_t)bh, 0},
                        .extent = {base.width - bw, base.height - bh, 1}};
    vkCmdCopyImage(cmd, source, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, clone, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1,
                   &part);
    VkImageCopy full = {.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                        .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 1},
                        .extent = base};
    vkCmdCopyImage(cmd, source, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, clone, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1,
                   &full);
    PFN_vkCmdCopyImage2KHR copy2 = (PFN_vkCmdCopyImage2KHR)vkGetDeviceProcAddr(device, "vkCmdCopyImage2KHR");
    CHECK(copy2);
    VkImageCopy2 tail = {.sType = VK_STRUCTURE_TYPE_IMAGE_COPY_2,
                         .srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 1, 0, 1},
                         .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 1, 2, 1},
                         .extent = edge};
    VkCopyImageInfo2 info = {.sType = VK_STRUCTURE_TYPE_COPY_IMAGE_INFO_2,
                             .srcImage = source,
                             .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                             .dstImage = clone,
                             .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                             .regionCount = 1,
                             .pRegions = &tail};
    copy2(cmd, &info);
    dst.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    dst.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    dst.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    dst.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    dst.subresourceRange = (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 2};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &dst);
    dst.subresourceRange = (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 1, 1, 2, 1};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &dst);
    VkBufferImageCopy read = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 2}, .imageExtent = base};
    vkCmdCopyImageToBuffer(cmd, clone, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &read);
    read = (VkBufferImageCopy){
        .bufferOffset = 8 * bytes, .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 1, 2, 1}, .imageExtent = edge};
    vkCmdCopyImageToBuffer(cmd, clone, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &read);
    src.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    src.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    src.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    src.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, NULL, 0,
                         NULL, 1, &src);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    void* map;
    CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS);
    if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange inv = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &inv) == VK_SUCCESS);
    }
    const unsigned oracle[9] = {1, 2, 3, 3, 0, 1, 2, 3, 4};
    for (unsigned i = 0; i < 9; i++)
        for (unsigned b = 0; b < bytes; b++)
            CHECK(((const uint8_t*)map)[i * bytes + b] == ((const uint8_t*)format->block[oracle[i]])[b]);
    vkUnmapMemory(device, memory);
    vkDestroyImage(device, clone, NULL);
    vkFreeMemory(device, allocation, NULL);
    line("PASS: native compressed same-format copy, partial edge update and nonzero mip/layer raw blocks");
    return 0;
}
