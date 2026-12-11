// Included by the Bionic transfer probe. The host GPU clears an optimal-tiled
// image, performs layout transitions, and copies to a mapped readback buffer.
_Static_assert(sizeof(VkImageCreateInfo) == 88, "LP64 image create");
_Static_assert(sizeof(VkImageMemoryBarrier) == 72, "LP64 image barrier");
_Static_assert(sizeof(VkBufferImageCopy) == 56, "LP64 image copy");
_Static_assert(sizeof(VkImageFormatProperties) == 32, "LP64 image format");
_Static_assert(offsetof(VkImageMemoryBarrier, image) == 40, "image handle offset");

#include "direct-descriptor-probe.h"
#include "direct-lazy-probe.h"
#include "direct-resource-view-probe.h"
#include "direct-transfer-probe.h"
#ifdef PODISH_VK_DRAW
#include "direct-draw-probe.h"
#ifndef PODISH_VK_SHADER_DISABLED
#include "direct-depth-probe.h"
#include "direct-subpass-probe.h"
#endif
#endif

static int run_image(PFN_vkGetInstanceProcAddr get, VkInstance instance, VkPhysicalDevice physical,
                     PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkQueue queue, uint32_t family,
                     const VkPhysicalDeviceMemoryProperties* mp, VkDeviceSize atom, const struct api* api,
                     unsigned seed, VkDevice foreignDevice) {
    INSTANCE(vkGetPhysicalDeviceFormatProperties);
    INSTANCE(vkGetPhysicalDeviceImageFormatProperties);
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkGetImageSparseMemoryRequirements);
    LOAD(vkBindImageMemory);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkCreateCommandPool);
    LOAD(vkDestroyCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdClearColorImage);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    enum { Side = 32 };
    const VkImageUsageFlags usage =
        VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
    VkFormatProperties format = {0};
    vkGetPhysicalDeviceFormatProperties(physical, VK_FORMAT_R8G8B8A8_UNORM, &format);
    CHECK(format.optimalTilingFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT);
    CHECK(run_resource_views(vkGetPhysicalDeviceImageFormatProperties, physical, deviceGet, device, foreignDevice, api,
                             mp, atom, format) == 0);
    VkImageFormatProperties ip = {0};
    CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D,
                                                   VK_IMAGE_TILING_OPTIMAL, usage, 0, &ip) == VK_SUCCESS &&
          ip.maxExtent.width >= Side && ip.maxExtent.height >= Side);
    CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, VK_FORMAT_D32_SFLOAT, VK_IMAGE_TYPE_2D,
                                                   VK_IMAGE_TILING_OPTIMAL, usage, 0,
                                                   &ip) == VK_ERROR_FORMAT_NOT_SUPPORTED);
    VkImageCreateInfo ic = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                            .imageType = VK_IMAGE_TYPE_2D,
                            .format = VK_FORMAT_R8G8B8A8_UNORM,
                            .extent = {Side, Side, 1},
                            .mipLevels = 1,
                            .arrayLayers = 1,
                            .samples = VK_SAMPLE_COUNT_1_BIT,
                            .tiling = VK_IMAGE_TILING_OPTIMAL,
                            .usage = usage,
                            .sharingMode = VK_SHARING_MODE_EXCLUSIVE,
                            .initialLayout = VK_IMAGE_LAYOUT_UNDEFINED};
    VkImage image = VK_NULL_HANDLE;
    ic.mipLevels = 2;
    CHECK(vkCreateImage(device, &ic, NULL, &image) != VK_SUCCESS && !image);
    ic.mipLevels = 1;
    ic.pNext = (const void*)(uintptr_t)1;
    CHECK(vkCreateImage(device, &ic, NULL, &image) != VK_SUCCESS && !image);
    ic.pNext = NULL;
    CHECK(vkCreateImage(device, &ic, NULL, (VkImage*)(uintptr_t)1) != VK_SUCCESS);
    CHECK(vkCreateImage(device, &ic, NULL, &image) == VK_SUCCESS && image);
    VkMemoryRequirements req = {0};
    vkGetImageMemoryRequirements(device, image, &req);
    uint32_t sparseCount = 99;
    vkGetImageSparseMemoryRequirements(device, image, &sparseCount, NULL);
    CHECK(sparseCount == 0);
    CHECK(req.size && req.alignment && req.memoryTypeBits);
    int best = -1;
    for (uint32_t i = 0; i < mp->memoryTypeCount; ++i) {
        if (!(req.memoryTypeBits & (1u << i)) || (mp->memoryTypes[i].propertyFlags & ~0x0fu))
            continue;
        if (best < 0 || (mp->memoryTypes[i].propertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT))
            best = (int)i;
        if (mp->memoryTypes[i].propertyFlags == VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)
            break;
    }
    CHECK(best >= 0);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = (uint32_t)best};
    VkDeviceMemory memory = VK_NULL_HANDLE;
    CHECK(api->allocate(device, &ai, NULL, &memory) == VK_SUCCESS && memory);
    if (foreignDevice)
        CHECK(vkBindImageMemory(foreignDevice, image, memory, 0) != VK_SUCCESS);
    CHECK(vkBindImageMemory(device, image, memory, 1) != VK_SUCCESS);
    CHECK(vkBindImageMemory(device, image, memory, 0) == VK_SUCCESS);
    void* map = NULL;
    CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &map) != VK_SUCCESS && !map);
    api->freeMemory(device, memory, NULL); // bound memory must stay live
    struct resource readback = {0};
    CHECK(make_resource(api, device, mp, atom, 1, &readback) == 0);
    CHECK(vkBindImageMemory(device, image, readback.memory, 0) != VK_SUCCESS);
    CHECK(vkMapMemory(device, readback.memory, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS && map);
    VkCommandPoolCreateInfo pci = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                                   .flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                                   .queueFamilyIndex = family};
    VkCommandPool pool = VK_NULL_HANDLE;
    CHECK(vkCreateCommandPool(device, &pci, NULL, &pool) == VK_SUCCESS && pool);
    VkCommandBufferAllocateInfo cai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                       .commandPool = pool,
                                       .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                       .commandBufferCount = 1};
    VkCommandBuffer command = NULL;
    CHECK(vkAllocateCommandBuffers(device, &cai, &command) == VK_SUCCESS);
    CHECK(run_descriptors(deviceGet, device, foreignDevice, queue, command, api, mp, atom, format, seed) == 0);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                    .srcAccessMask = 0,
                                    .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                    .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                    .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                    .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .image = image,
                                    .subresourceRange = range};
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                         NULL, 0, NULL);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                         NULL, 1, &barrier);
    VkClearColorValue color = {.float32 = {0.25f, 0.5f, 0.75f, 1.0f}};
    vkCmdClearColorImage(command, image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &color, 1, &range);
    barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL,
                         1, &barrier);
    VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, .imageExtent = {Side, Side, 1}};
    vkCmdCopyImageToBuffer(command, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback.buffer, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    if (!(readback.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange mapped = whole_range(&readback);
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
    }
    const unsigned char* pixels = (const unsigned char*)map + readback.bindOffset;
    for (unsigned i = 0; i < Side * Side; ++i) {
        CHECK((pixels[i * 4] == 63 || pixels[i * 4] == 64) && (pixels[i * 4 + 1] == 127 || pixels[i * 4 + 1] == 128) &&
              (pixels[i * 4 + 2] == 191 || pixels[i * 4 + 2] == 192) && pixels[i * 4 + 3] == 255);
    }
    if (seed == 0)
        line("PASS: real GPU optimal RGBA image clear, layout transitions, and all 1024 pixel readbacks");
    // Actual layout persists across submits; separate recording copies without a transition.
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdCopyImageToBuffer(command, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback.buffer, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    // Another command changes the layout after this recording. The stale
    // recorded layout must be rejected before native submit.
    VkCommandBuffer transition = NULL;
    CHECK(vkAllocateCommandBuffers(device, &cai, &transition) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(transition, &begin) == VK_SUCCESS);
    barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    barrier.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    vkCmdPipelineBarrier(transition, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                         NULL, 1, &barrier);
    CHECK(vkEndCommandBuffer(transition) == VK_SUCCESS);
    VkSubmitInfo transitionSubmit = submit;
    transitionSubmit.pCommandBuffers = &transition;
    CHECK(vkQueueSubmit(queue, 1, &transitionSubmit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(transition, &begin) == VK_SUCCESS);
    barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(transition, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                         NULL, 1, &barrier);
    CHECK(vkEndCommandBuffer(transition) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &transitionSubmit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(run_lazy(vkGetPhysicalDeviceImageFormatProperties, physical, deviceGet, device, queue, command, api, mp,
                   memory, foreignDevice, seed) == 0);
    CHECK(run_transfer_images(deviceGet, device, queue, command, image, &readback, map, api, mp,
                              format.optimalTilingFeatures) == 0);
#ifdef PODISH_VK_DRAW
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 0, api, mp,
                   atom, 0) == 0);
#ifndef PODISH_VK_SHADER_DISABLED
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 1, api, mp,
                   atom, 0) == 0);
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 2, api, mp,
                   atom, 0) == 0);
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 3, api, mp,
                   atom, 0) == 0);
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 4, api, mp,
                   atom, 0) == 0);
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 5, api, mp,
                   atom, 0) == 0);
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 6, api, mp,
                   atom, 0) == 0);
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 7, api, mp,
                   atom, 0) == 0);
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 8, api, mp,
                   atom, 0) == 0);
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 9, api, mp,
                   atom, 0) == 0);
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 10, api, mp,
                   atom, 0) == 0);
    CHECK(run_draw(deviceGet, device, queue, command, image, Side, &readback, map, seed, foreignDevice, 12, api, mp,
                   atom, 0) == 0);
    const VkImageUsageFlags msUsage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
    VkImageFormatProperties msProps = {0};
    if (vkGetPhysicalDeviceImageFormatProperties(physical, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D,
                                                 VK_IMAGE_TILING_OPTIMAL, msUsage, 0, &msProps) == VK_SUCCESS &&
        (msProps.sampleCounts & VK_SAMPLE_COUNT_4_BIT)) {
        VkImage msImage = 0;
        VkDeviceMemory msMemory = 0;
        CHECK(make_image_resource(deviceGet, device, api, mp, Side, VK_FORMAT_R8G8B8A8_UNORM, VK_SAMPLE_COUNT_4_BIT,
                                  msUsage, &msImage, &msMemory) == 0);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        transfer_transition(vkCmdPipelineBarrier, command, msImage, VK_IMAGE_LAYOUT_UNDEFINED,
                            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        CHECK(run_draw(deviceGet, device, queue, command, msImage, Side, &readback, map, seed, foreignDevice, 14, api,
                       mp, atom, image) == 0);
        vkDestroyImage(device, msImage, NULL);
        api->freeMemory(device, msMemory, NULL);
    } else
        line("SKIP: host does not support 4x RGBA8 multisample resolve domain");
    VkImageFormatProperties dsProps = {0};
    if (vkGetPhysicalDeviceImageFormatProperties(
            physical, VK_FORMAT_D32_SFLOAT_S8_UINT, VK_IMAGE_TYPE_2D, VK_IMAGE_TILING_OPTIMAL,
            VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, 0, &dsProps) == VK_SUCCESS) {
        CHECK(run_depth(deviceGet, device, queue, command, image, Side, &readback, map, api, mp, seed) == 0);
    } else
        line("SKIP: host does not support D32_SFLOAT_S8_UINT depth/stencil domain");
    CHECK(run_subpass(deviceGet, device, queue, command, image, Side, &readback, map, seed, family, 0) == 0);
    CHECK(run_subpass(deviceGet, device, queue, command, image, Side, &readback, map, seed, family, 1) == 0);
#endif
#endif
    if (seed == 4) {
#if defined(PODISH_VK_DRAW) && !defined(PODISH_VK_SHADER_DISABLED)
        line("PASS: SMP fixture abandons live image, native graphics descendants and readback mapping");
#else
        line("PASS: SMP fixture abandons live image and readback mapping");
#endif
        return 0; // stage-three worker later closes descriptor with all these resources live
    }
    vkDestroyImage(device, image, NULL);
    vkDestroyImage(device, image, NULL);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
    api->freeMemory(device, memory, NULL);
    vkDestroyCommandPool(device, pool, NULL);
    vkUnmapMemory(device, readback.memory);
    api->destroyBuffer(device, readback.buffer, NULL);
    api->freeMemory(device, readback.memory, NULL);
    return 0;
}
