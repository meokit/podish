#pragma once
#include "shaders/compressed-fixtures.h"
// Actual compressed source decode via native nearest and linear blits into
// a separate owned R8G8B8A8_UNORM image, including KHR and edge mip.
static float compressed_blit_channel(const CompressedFixture* f, unsigned cell, unsigned ch) {
    unsigned c = (f->pixel[cell] >> (8 * ch)) & 255;
    // The signed sample fixture remaps R/G to [0,1] for visibility.
    // Blits instead convert the native signed normalized sample directly.
    if (f->signedChannels && ch < 2)
        return (float)c * 2 - 255;
    return (float)c;
}
static int compressed_blit_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                                 VkCommandPool pool, VkImage source, VkBuffer readback, VkDeviceMemory memory,
                                 VkMemoryPropertyFlags flags, const CompressedFixture* format, VkExtent3D base,
                                 VkExtent3D edge) {
    LOAD(vkGetPhysicalDeviceFormatProperties);
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkBindImageMemory);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdBlitImage);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    VkFormatProperties fp, target;
    vkGetPhysicalDeviceFormatProperties(physical, format->format, &fp);
    vkGetPhysicalDeviceFormatProperties(physical, VK_FORMAT_R8G8B8A8_UNORM, &target);
    CHECK((fp.optimalTilingFeatures & (VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT | VK_FORMAT_FEATURE_BLIT_SRC_BIT |
                                       VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT)) ==
          (VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT | VK_FORMAT_FEATURE_BLIT_SRC_BIT |
           VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT));
    CHECK(target.optimalTilingFeatures & VK_FORMAT_FEATURE_BLIT_DST_BIT);
    const unsigned width = base.width + 1, height = base.height, bw = format->width, bh = format->height;
    const VkExtent3D extent = {width, height, 1};
    CHECK(width * height * 3 * 4 <= 4096);
    VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                            .imageType = VK_IMAGE_TYPE_2D,
                            .format = VK_FORMAT_R8G8B8A8_UNORM,
                            .extent = extent,
                            .mipLevels = 1,
                            .arrayLayers = 3,
                            .samples = VK_SAMPLE_COUNT_1_BIT,
                            .usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT};
    VkImage dst;
    CHECK(vkCreateImage(device, &ci, NULL, &dst) == VK_SUCCESS);
    VkMemoryRequirements req;
    VkPhysicalDeviceMemoryProperties mp;
    vkGetImageMemoryRequirements(device, dst, &req);
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    unsigned type = 0;
    while (type < mp.memoryTypeCount &&
           (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
        type++;
    CHECK(type < mp.memoryTypeCount);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    VkDeviceMemory alloc;
    CHECK(vkAllocateMemory(device, &ai, NULL, &alloc) == VK_SUCCESS);
    CHECK(vkBindImageMemory(device, dst, alloc, 0) == VK_SUCCESS);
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
    VkImageMemoryBarrier dest = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                 .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                 .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                 .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                 .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                 .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                 .image = dst,
                                 .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 3}};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &dest);
    VkImageBlit nearest = {.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                           .srcOffsets = {{0, 0, 0}, {(int)base.width, (int)base.height, 1}},
                           .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                           .dstOffsets = {{0, 0, 0}, {(int)width, (int)height, 1}}};
    vkCmdBlitImage(cmd, source, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, dst, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1,
                   &nearest, VK_FILTER_NEAREST);
    PFN_vkCmdBlitImage2KHR blit2 = (PFN_vkCmdBlitImage2KHR)vkGetDeviceProcAddr(device, "vkCmdBlitImage2KHR");
    CHECK(blit2);
    VkImageBlit2 linear = {.sType = VK_STRUCTURE_TYPE_IMAGE_BLIT_2,
                           .srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                           .srcOffsets = {{0, 0, 0}, {(int)base.width, (int)base.height, 1}},
                           .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 1},
                           .dstOffsets = {{0, 0, 0}, {(int)width, (int)height, 1}}};
    VkBlitImageInfo2 bi = {.sType = VK_STRUCTURE_TYPE_BLIT_IMAGE_INFO_2,
                           .srcImage = source,
                           .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                           .dstImage = dst,
                           .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                           .regionCount = 1,
                           .pRegions = &linear,
                           .filter = VK_FILTER_LINEAR};
    blit2(cmd, &bi);
    nearest.srcSubresource.mipLevel = 1;
    nearest.srcOffsets[1] = (VkOffset3D){(int)edge.width, (int)edge.height, 1};
    nearest.dstSubresource.baseArrayLayer = 2;
    vkCmdBlitImage(cmd, source, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, dst, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1,
                   &nearest, VK_FILTER_LINEAR);
    dest.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    dest.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    dest.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    dest.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &dest);
    VkBufferImageCopy region = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 3}, .imageExtent = extent};
    vkCmdCopyImageToBuffer(cmd, dst, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &region);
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
    unsigned interpolationPixels = 0;
    for (unsigned layer = 0; layer < 3; layer++)
        for (unsigned y = 0; y < height; y++)
            for (unsigned x = 0; x < width; x++) {
                unsigned row = y >= bh ? 2 : 0;
                unsigned nearestX = (2 * x + 1) * base.width / (2 * width);
                unsigned a = row + (nearestX >= bw), b = a;
                float w = 0;
                if (layer == 1) {
                    float sx = ((float)x + .5f) * base.width / width - .5f;
                    int lo = (int)sx;
                    if (sx < lo)
                        lo--;
                    int hi = lo + 1;
                    w = sx - lo;
                    a = row + (lo >= (int)bw);
                    b = row + (hi >= (int)bw);
                    if (a != b)
                        interpolationPixels++;
                } else if (layer == 2)
                    a = b = 4;
                uint32_t pix = ((const uint32_t*)map)[layer * width * height + y * width + x];
                for (unsigned ch = 0; ch < 4; ch++) {
                    float expect =
                        compressed_blit_channel(format, a, ch) * (1 - w) + compressed_blit_channel(format, b, ch) * w;
                    expect = expect < 0 ? 0 : expect > 255 ? 255 : expect;
                    float delta = (float)((pix >> (ch * 8)) & 255) - expect;
                    CHECK(delta >= -2.5f && delta <= 2.5f);
                }
            }
    CHECK(interpolationPixels > 0);
    vkUnmapMemory(device, memory);
    vkDestroyImage(device, dst, NULL);
    vkFreeMemory(device, alloc, NULL);
    line("PASS: native compressed NEAREST/LINEAR source blit, interpolated boundary and edge mip RGBA8 pixels");
    return 0;
}
