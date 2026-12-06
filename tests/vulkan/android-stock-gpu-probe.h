#ifdef PODISH_VK_LIMITS_PROBE
#include "memory-limits-probe.h"
#endif
// Valid Vulkan 1.0 transfer program using only public entrypoints of the
// unmodified Android loader. The loader itself owns dispatch-word setup.
#ifdef PODISH_VK_STOCK_DRAW
#include "android-stock-draw-probe.h"
#ifndef PODISH_VK_STOCK_PROMOTED
#include "async-graphics-probe.h"
#endif
#ifdef PODISH_VK_STOCK_PROMOTED
#include "mrt-probe.h"
#endif
#endif
#ifdef PODISH_VK_STOCK_PROMOTED
#include "array-image-probe.h"
#include "async-graphics-probe.h"
#include "depth-resolve-probe.h"
#include "descriptor-array-probe.h"
#include "descriptor-template-probe.h"
#include "descriptor-uniform-minima-probe.h"
#include "four-sets-probe.h"
#include "input-attachment-probe.h"
#include "multi-invocation-probe.h"
#include "multiview-probe.h"
#include "pending-images-probe.h"
#include "pending-resources-probe.h"
#include "sync2-probe.h"
#include "timeline-probe.h"
#endif
static int stock_gpu(void* loader, VkPhysicalDevice physical, VkDevice device, uint32_t family, int instanceFd) {
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkGetDeviceQueue);
    LOAD(vkCreateBuffer);
    LOAD(vkDestroyBuffer);
    LOAD(vkGetBufferMemoryRequirements);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkBindBufferMemory);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkCreateCommandPool);
    LOAD(vkDestroyCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdFillBuffer);
    LOAD(vkCmdCopyBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCreateFence);
    LOAD(vkDestroyFence);
    LOAD(vkWaitForFences);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
#ifdef PODISH_VK_STOCK_PROMOTED
#define EXT(name)                                                                                                      \
    PFN_##name name = (PFN_##name)vkGetDeviceProcAddr(device, #name);                                                  \
    CHECK(name)
    EXT(vkGetBufferMemoryRequirements2KHR);
    EXT(vkGetImageMemoryRequirements2KHR);
    EXT(vkGetImageSparseMemoryRequirements2KHR);
    EXT(vkBindImageMemory2KHR);
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkCmdClearColorImage);
    LOAD(vkCmdCopyImageToBuffer);
    EXT(vkBindBufferMemory2KHR);
    EXT(vkMapMemory2KHR);
    EXT(vkUnmapMemory2KHR);
    EXT(vkCmdCopyBuffer2KHR);
    EXT(vkCmdCopyImage2KHR);
    EXT(vkCmdCopyBufferToImage2KHR);
    EXT(vkCmdCopyImageToBuffer2KHR);
    EXT(vkCmdBlitImage2KHR);
    EXT(vkCmdResolveImage2KHR);
    EXT(vkCmdPipelineBarrier2KHR);
    EXT(vkSignalSemaphoreKHR);
    EXT(vkTrimCommandPoolKHR);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    EXT(vkGetDescriptorSetLayoutSupportKHR);
    LOAD(vkCreateDescriptorSetLayout);
    LOAD(vkDestroyDescriptorSetLayout);
    LOAD(vkCreateDescriptorPool);
    LOAD(vkDestroyDescriptorPool);
    LOAD(vkAllocateDescriptorSets);
    VkDescriptorSetLayoutBinding binding = {.binding = 0,
                                            .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                            .descriptorCount = 1,
                                            .stageFlags = VK_SHADER_STAGE_VERTEX_BIT};
    VkDescriptorSetLayoutCreateInfo layoutInfo = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &binding};
    VkDescriptorSetLayoutSupport support = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_SUPPORT};
    vkGetDescriptorSetLayoutSupportKHR(device, &layoutInfo, &support);
    CHECK(support.supported);
    VkDescriptorSetLayout layout = VK_NULL_HANDLE;
    CHECK(vkCreateDescriptorSetLayout(device, &layoutInfo, NULL, &layout) == VK_SUCCESS && layout);
    VkDescriptorPoolSize size = {.type = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, .descriptorCount = 1};
    VkDescriptorPoolCreateInfo poolInfo = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, .maxSets = 1, .poolSizeCount = 1, .pPoolSizes = &size};
    VkDescriptorPool descriptorPool;
    CHECK(vkCreateDescriptorPool(device, &poolInfo, NULL, &descriptorPool) == VK_SUCCESS);
    VkDescriptorSetAllocateInfo setInfo = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                           .descriptorPool = descriptorPool,
                                           .descriptorSetCount = 1,
                                           .pSetLayouts = &layout};
    VkDescriptorSet set;
    CHECK(vkAllocateDescriptorSets(device, &setInfo, &set) == VK_SUCCESS);
    CHECK(vkAllocateDescriptorSets(device, &setInfo, &set) == VK_ERROR_OUT_OF_POOL_MEMORY);
    vkDestroyDescriptorPool(device, descriptorPool, NULL);
    vkDestroyDescriptorSetLayout(device, layout, NULL);
    line("PASS: maintenance1 descriptor pool exhaustion real OUT_OF_POOL_MEMORY");
    binding.descriptorCount = 1025; // Exceeds the current per-set cap.
    vkGetDescriptorSetLayoutSupportKHR(device, &layoutInfo, &support);
    CHECK(!support.supported);
    line("PASS: native maintenance3 properties/descriptor layout support and actual creation");
    VkBindBufferMemoryInfo bindings[2] = {0};
#endif
    VkQueue queue = NULL;
    vkGetDeviceQueue(device, family, 0, &queue);
    CHECK(queue);
#ifndef PODISH_VK_DIRECT_PROMOTED
    CHECK(HAL_WRAPPER_WORDS(queue)[0] && HAL_WRAPPER_WORDS(queue)[0] != PODISH_HAL_MAGIC);
    CHECK(HAL_WRAPPER_FD(queue) == instanceFd);
#else
    (void)instanceFd;
#endif
    CHECK(vkGetDeviceProcAddr(device, "vkCmdFillBuffer") && vkGetDeviceProcAddr(device, "vkQueueSubmit"));
    VkPhysicalDeviceMemoryProperties mp = {0};
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
#ifdef PODISH_VK_LIMITS_PROBE
    CHECK(memory_limits_probe(loader, physical, device, queue, family) == 0);
#endif
    VkBuffer buffers[2] = {0};
    VkDeviceMemory memory[2] = {0};
    VkMemoryPropertyFlags flags[2] = {0};
    enum { Bytes = 4096 };
    for (unsigned i = 0; i < 2; ++i) {
        VkBufferCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                                 .size = Bytes,
                                 .usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT};
        CHECK(vkCreateBuffer(device, &ci, NULL, &buffers[i]) == VK_SUCCESS);
        VkMemoryRequirements req = {0};
        vkGetBufferMemoryRequirements(device, buffers[i], &req);
#ifdef PODISH_VK_STOCK_PROMOTED
        VkBufferMemoryRequirementsInfo2 ri = {.sType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_REQUIREMENTS_INFO_2,
                                              .buffer = buffers[i]};
        VkMemoryDedicatedRequirements dedicatedReq = {.sType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_REQUIREMENTS,
                                                      .prefersDedicatedAllocation = UINT32_MAX,
                                                      .requiresDedicatedAllocation = UINT32_MAX};
        VkMemoryRequirements2 req2 = {.sType = VK_STRUCTURE_TYPE_MEMORY_REQUIREMENTS_2, .pNext = &dedicatedReq};
        vkGetBufferMemoryRequirements2KHR(device, &ri, &req2);
        CHECK(dedicatedReq.prefersDedicatedAllocation <= 1 && dedicatedReq.requiresDedicatedAllocation <= 1);
        CHECK(req2.memoryRequirements.size == req.size && req2.memoryRequirements.alignment == req.alignment &&
              req2.memoryRequirements.memoryTypeBits == req.memoryTypeBits);
#endif
        uint32_t best = UINT32_MAX;
        int rank = -1;
        for (uint32_t j = 0; j < mp.memoryTypeCount; ++j) {
            VkMemoryPropertyFlags f = mp.memoryTypes[j].propertyFlags;
            if (!(req.memoryTypeBits & (1u << j)) || (f & ~0xfu) ||
                (i == 1 && !(f & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
                continue;
            int score = i == 0 ? ((f & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT) ? 4 : 0) +
                                     ((f & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) ? 0 : 2)
                               : ((f & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) ? 2 : 1);
            if (score > rank) {
                best = j;
                rank = score;
            }
        }
        CHECK(best != UINT32_MAX);
        flags[i] = mp.memoryTypes[best].propertyFlags;
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = best};
#ifdef PODISH_VK_STOCK_PROMOTED
        VkMemoryAllocateFlagsInfo groupAlloc = {.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_FLAGS_INFO,
                                                .flags = VK_MEMORY_ALLOCATE_DEVICE_MASK_BIT,
                                                .deviceMask = 1};
        VkMemoryDedicatedAllocateInfo dedicated = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO, .pNext = &groupAlloc, .buffer = buffers[i]};
        ai.pNext = &dedicated;
#ifdef PODISH_VK_DIRECT_PROMOTED
        VkDeviceMemory rejected = VK_NULL_HANDLE;
        groupAlloc.deviceMask = 2;
        CHECK(vkAllocateMemory(device, &ai, NULL, &rejected) != VK_SUCCESS && !rejected);
        groupAlloc.deviceMask = 1;
        ai.allocationSize += req.alignment;
        CHECK(vkAllocateMemory(device, &ai, NULL, &rejected) != VK_SUCCESS && !rejected);
        ai.allocationSize = req.size;
        dedicated.image = (VkImage)buffers[i]; // wrong typed handle + two resources
        CHECK(vkAllocateMemory(device, &ai, NULL, &rejected) != VK_SUCCESS && !rejected);
        dedicated.image = VK_NULL_HANDLE;
#endif
#endif
        CHECK(vkAllocateMemory(device, &ai, NULL, &memory[i]) == VK_SUCCESS);
#ifdef PODISH_VK_STOCK_PROMOTED
        bindings[i] = (VkBindBufferMemoryInfo){
            .sType = VK_STRUCTURE_TYPE_BIND_BUFFER_MEMORY_INFO, .buffer = buffers[i], .memory = memory[i]};
#else
        CHECK(vkBindBufferMemory(device, buffers[i], memory[i], 0) == VK_SUCCESS);
#endif
    }
#ifdef PODISH_VK_STOCK_PROMOTED
#ifdef PODISH_VK_DIRECT_PROMOTED
    VkBindBufferMemoryInfo duplicate[2] = {bindings[0], bindings[0]};
    CHECK(vkBindBufferMemory2KHR(device, 2, duplicate) != VK_SUCCESS);
    VkBindBufferMemoryInfo wrong = bindings[0];
    wrong.memory = bindings[1].memory;
    CHECK(vkBindBufferMemory2KHR(device, 1, &wrong) != VK_SUCCESS);
    CHECK(vkBindBufferMemory(device, wrong.buffer, wrong.memory, 0) != VK_SUCCESS);
#endif
    uint32_t singleDevice = 0;
    VkBindBufferMemoryDeviceGroupInfo groupBind = {.sType = VK_STRUCTURE_TYPE_BIND_BUFFER_MEMORY_DEVICE_GROUP_INFO,
                                                   .deviceIndexCount = 1,
                                                   .pDeviceIndices = &singleDevice};
    bindings[0].pNext = bindings[1].pNext = &groupBind;
#ifdef PODISH_VK_DIRECT_PROMOTED
    singleDevice = 1;
    CHECK(vkBindBufferMemory2KHR(device, 2, bindings) != VK_SUCCESS);
    singleDevice = 0;
#endif
    CHECK(vkBindBufferMemory2KHR(device, 2, bindings) == VK_SUCCESS);
    VkImage image = VK_NULL_HANDLE;
    VkDeviceMemory imageMemory = VK_NULL_HANDLE;
    VkImageCreateInfo ici = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                             .imageType = VK_IMAGE_TYPE_2D,
                             .format = VK_FORMAT_R8G8B8A8_UNORM,
                             .extent = {32, 32, 1},
                             .mipLevels = 1,
                             .arrayLayers = 1,
                             .samples = VK_SAMPLE_COUNT_1_BIT,
                             .tiling = VK_IMAGE_TILING_OPTIMAL,
                             .usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT};
    CHECK(vkCreateImage(device, &ici, NULL, &image) == VK_SUCCESS);
    VkImageMemoryRequirementsInfo2 iri = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_REQUIREMENTS_INFO_2, .image = image};
    VkMemoryDedicatedRequirements imageDedicated = {.sType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_REQUIREMENTS,
                                                    .prefersDedicatedAllocation = UINT32_MAX,
                                                    .requiresDedicatedAllocation = UINT32_MAX};
    VkMemoryRequirements2 ir = {.sType = VK_STRUCTURE_TYPE_MEMORY_REQUIREMENTS_2, .pNext = &imageDedicated};
    VkMemoryRequirements old = {0};
    vkGetImageMemoryRequirements(device, image, &old);
    vkGetImageMemoryRequirements2KHR(device, &iri, &ir);
    CHECK(imageDedicated.prefersDedicatedAllocation <= 1 && imageDedicated.requiresDedicatedAllocation <= 1);
    CHECK(ir.memoryRequirements.size == old.size && ir.memoryRequirements.alignment == old.alignment &&
          ir.memoryRequirements.memoryTypeBits == old.memoryTypeBits);
    uint32_t index = 0;
    while (index < mp.memoryTypeCount &&
           (!(old.memoryTypeBits & (1u << index)) || (mp.memoryTypes[index].propertyFlags & ~0xfu)))
        ++index;
    CHECK(index < mp.memoryTypeCount);
    VkMemoryAllocateInfo ia = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = old.size, .memoryTypeIndex = index};
    VkMemoryDedicatedAllocateInfo dedicatedImage = {.sType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO,
                                                    .image = image};
    VkMemoryAllocateFlagsInfo imageAlloc = {.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_FLAGS_INFO,
                                            .pNext = &dedicatedImage,
                                            .flags = VK_MEMORY_ALLOCATE_DEVICE_MASK_BIT,
                                            .deviceMask = 1};
    ia.pNext = &imageAlloc;
    CHECK(vkAllocateMemory(device, &ia, NULL, &imageMemory) == VK_SUCCESS);
    ia.pNext = NULL; // following ordinary images preserve legacy allocation coverage
#ifdef PODISH_VK_DIRECT_PROMOTED
    void* invalidMap = NULL;
    CHECK(vkMapMemory(device, imageMemory, 0, VK_WHOLE_SIZE, 0, &invalidMap) != VK_SUCCESS && !invalidMap);
#endif
    VkBindImageMemoryInfo ib = {
        .sType = VK_STRUCTURE_TYPE_BIND_IMAGE_MEMORY_INFO, .image = image, .memory = imageMemory};
    VkBindImageMemoryDeviceGroupInfo imageGroup = {.sType = VK_STRUCTURE_TYPE_BIND_IMAGE_MEMORY_DEVICE_GROUP_INFO,
                                                   .deviceIndexCount = 1,
                                                   .pDeviceIndices = &singleDevice};
    ib.pNext = &imageGroup;
#ifdef PODISH_VK_DIRECT_PROMOTED
    imageGroup.splitInstanceBindRegionCount = 1;
    CHECK(vkBindImageMemory2KHR(device, 1, &ib) != VK_SUCCESS);
    imageGroup.splitInstanceBindRegionCount = 0;
#endif
    CHECK(vkBindImageMemory2KHR(device, 1, &ib) == VK_SUCCESS);
    VkImage other[4] = {0};
    VkDeviceMemory otherMemory[4] = {0};
    for (unsigned i = 0; i < 4; ++i) {
        ici.samples = i == 2 ? VK_SAMPLE_COUNT_4_BIT : VK_SAMPLE_COUNT_1_BIT;
        ici.usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT |
                    (i == 2 ? VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT : 0);
        CHECK(vkCreateImage(device, &ici, NULL, &other[i]) == VK_SUCCESS);
        vkGetImageMemoryRequirements(device, other[i], &old);
        ia.allocationSize = old.size;
        CHECK(old.memoryTypeBits & (1u << index));
        CHECK(vkAllocateMemory(device, &ia, NULL, &otherMemory[i]) == VK_SUCCESS);
        ib.image = other[i];
        ib.memory = otherMemory[i];
        CHECK(vkBindImageMemory2KHR(device, 1, &ib) == VK_SUCCESS);
    }
    VkImageSparseMemoryRequirementsInfo2 sri = {.sType = VK_STRUCTURE_TYPE_IMAGE_SPARSE_MEMORY_REQUIREMENTS_INFO_2,
                                                .image = image};
    uint32_t sparse = 99;
    vkGetImageSparseMemoryRequirements2KHR(device, &sri, &sparse, NULL);
    CHECK(sparse == 0);
#endif
    VkCommandPoolCreateInfo pci = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
    VkCommandPool pool = 0;
    CHECK(vkCreateCommandPool(device, &pci, NULL, &pool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo cai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                       .commandPool = pool,
                                       .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                       .commandBufferCount = 1};
    VkCommandBuffer cmd = NULL;
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS && cmd);
#ifndef PODISH_VK_DIRECT_PROMOTED
    CHECK(HAL_WRAPPER_WORDS(cmd)[0] && HAL_WRAPPER_WORDS(cmd)[0] != PODISH_HAL_MAGIC);
    CHECK(HAL_WRAPPER_FD(cmd) == instanceFd);
#endif
#ifndef PODISH_VK_DIRECT_PROMOTED
    line("PASS: stock queue and command-buffer loader dispatch words");
#endif
    VkFenceCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fence = 0;
    CHECK(vkCreateFence(device, &fci, NULL, &fence) == VK_SUCCESS);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
                                      .flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT};
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    const uint32_t pattern = 0x51b7329e;
#ifdef PODISH_VK_STOCK_PROMOTED
    (void)pattern;
    VkImageMemoryBarrier ibar = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                 .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                 .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                 .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                 .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                 .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                 .image = image,
                                 .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    VkImageMemoryBarrier2 imageBarrier2 = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                                           .srcStageMask = VK_PIPELINE_STAGE_2_NONE,
                                           .dstStageMask = VK_PIPELINE_STAGE_2_CLEAR_BIT,
                                           .dstAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                           .oldLayout = ibar.oldLayout,
                                           .newLayout = ibar.newLayout,
                                           .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                           .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                           .image = image,
                                           .subresourceRange = ibar.subresourceRange};
    VkDependencyInfo dependency2 = {.sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                                    .imageMemoryBarrierCount = 1,
                                    .pImageMemoryBarriers = &imageBarrier2};
    vkCmdPipelineBarrier2KHR(cmd, &dependency2);
    VkClearColorValue red = {.float32 = {1, 0, 0, 1}};
    vkCmdClearColorImage(cmd, image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &red, 1, &ibar.subresourceRange);
    ibar.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    ibar.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                         VK_DEPENDENCY_DEVICE_GROUP_BIT, 0, NULL, 0, NULL, 1, &ibar);
    VkBufferImageCopy2 region = {.sType = VK_STRUCTURE_TYPE_BUFFER_IMAGE_COPY_2,
                                 .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                 .imageExtent = {32, 32, 1}};
    VkCopyImageToBufferInfo2 readImage = {.sType = VK_STRUCTURE_TYPE_COPY_IMAGE_TO_BUFFER_INFO_2,
                                          .srcImage = image,
                                          .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                          .dstBuffer = buffers[0],
                                          .regionCount = 1,
                                          .pRegions = &region};
    vkCmdCopyImageToBuffer2KHR(cmd, &readImage);
    ibar.image = other[0];
    ibar.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.srcAccessMask = 0;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ibar);
    VkCopyBufferToImageInfo2 upload = {.sType = VK_STRUCTURE_TYPE_COPY_BUFFER_TO_IMAGE_INFO_2,
                                       .srcBuffer = buffers[0],
                                       .dstImage = other[0],
                                       .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                       .regionCount = 1,
                                       .pRegions = &region};
    vkCmdCopyBufferToImage2KHR(cmd, &upload);
    ibar.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    ibar.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ibar);
    ibar.image = other[1];
    ibar.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.srcAccessMask = 0;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ibar);
    VkImageCopy2 pair = {.sType = VK_STRUCTURE_TYPE_IMAGE_COPY_2,
                         .srcSubresource = region.imageSubresource,
                         .dstSubresource = region.imageSubresource,
                         .extent = region.imageExtent};
    VkCopyImageInfo2 imageCopy = {.sType = VK_STRUCTURE_TYPE_COPY_IMAGE_INFO_2,
                                  .srcImage = other[0],
                                  .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                  .dstImage = other[1],
                                  .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                  .regionCount = 1,
                                  .pRegions = &pair};
    vkCmdCopyImage2KHR(cmd, &imageCopy);
    ibar.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    ibar.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ibar);
    ibar.image = other[3];
    ibar.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.srcAccessMask = 0;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ibar);
    VkImageBlit2 blitRegion = {.sType = VK_STRUCTURE_TYPE_IMAGE_BLIT_2,
                               .srcSubresource = region.imageSubresource,
                               .dstSubresource = region.imageSubresource,
                               .srcOffsets = {{0, 0, 0}, {32, 32, 1}},
                               .dstOffsets = {{0, 0, 0}, {32, 32, 1}}};
    VkBlitImageInfo2 blit = {.sType = VK_STRUCTURE_TYPE_BLIT_IMAGE_INFO_2,
                             .srcImage = other[1],
                             .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                             .dstImage = other[3],
                             .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                             .regionCount = 1,
                             .pRegions = &blitRegion,
                             .filter = VK_FILTER_NEAREST};
    vkCmdBlitImage2KHR(cmd, &blit);
    ibar.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    ibar.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ibar);
    vkCmdFillBuffer(cmd, buffers[0], 0, Bytes, 0xdeadbeef);
    readImage.srcImage = other[3];
    vkCmdCopyImageToBuffer2KHR(cmd, &readImage);
#else
    vkCmdFillBuffer(cmd, buffers[0], 0, Bytes, pattern);
#endif
    VkMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                               .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                               .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &barrier, 0, NULL,
                         0, NULL);
    VkBufferCopy copy = {.size = Bytes};
#ifdef PODISH_VK_STOCK_PROMOTED
    VkBufferCopy2 copyRegion = {.sType = VK_STRUCTURE_TYPE_BUFFER_COPY_2, .size = copy.size};
    VkCopyBufferInfo2 copyInfo = {.sType = VK_STRUCTURE_TYPE_COPY_BUFFER_INFO_2,
                                  .srcBuffer = buffers[0],
                                  .dstBuffer = buffers[1],
                                  .regionCount = 1,
                                  .pRegions = &copyRegion};
    vkCmdCopyBuffer2KHR(cmd, &copyInfo);
#else
    vkCmdCopyBuffer(cmd, buffers[0], buffers[1], 1, &copy);
#endif
    barrier.dstAccessMask = VK_ACCESS_HOST_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &barrier, 0, NULL, 0,
                         NULL);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
#ifdef PODISH_VK_STOCK_PROMOTED
    // Exercise the entire existing promoted transfer domain through future
    // native admission, not only the short buffer/image projection probes.
    VkSemaphoreTypeCreateInfo st = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                    .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE};
    VkSemaphoreCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &st};
    VkSemaphore transferTimeline;
    CHECK(vkCreateSemaphore(device, &si, NULL, &transferTimeline) == VK_SUCCESS);
    uint64_t transferWait = 1;
    VkTimelineSemaphoreSubmitInfo timelineInfo = {.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                                                  .waitSemaphoreValueCount = 1,
                                                  .pWaitSemaphoreValues = &transferWait};
    VkPipelineStageFlags transferStage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    submit.pNext = &timelineInfo;
    submit.waitSemaphoreCount = 1;
    submit.pWaitSemaphores = &transferTimeline;
    submit.pWaitDstStageMask = &transferStage;
#endif
    CHECK(vkQueueSubmit(queue, 1, &submit, fence) == VK_SUCCESS);
#ifdef PODISH_VK_STOCK_PROMOTED
    CHECK(vkWaitForFences(device, 1, &fence, VK_TRUE, 0) == VK_TIMEOUT);
    vkTrimCommandPoolKHR(device, pool, 0);
    VkSemaphoreSignalInfo transferSignal = {
        .sType = VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO, .semaphore = transferTimeline, .value = transferWait};
    CHECK(vkSignalSemaphoreKHR(device, &transferSignal) == VK_SUCCESS);
#endif
    CHECK(vkWaitForFences(device, 1, &fence, VK_TRUE, UINT64_MAX) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    void* map = NULL;
#ifdef PODISH_VK_STOCK_PROMOTED
    VkMemoryMapInfo mapInfo = {.sType = VK_STRUCTURE_TYPE_MEMORY_MAP_INFO, .memory = memory[1], .size = VK_WHOLE_SIZE};
    CHECK(vkMapMemory2KHR(device, &mapInfo, &map) == VK_SUCCESS && map);
#else
    CHECK(vkMapMemory(device, memory[1], 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS && map);
#endif
    if (!(flags[1] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange range = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory[1], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    }
    for (unsigned i = 0; i < Bytes / 4; ++i)
#ifdef PODISH_VK_STOCK_PROMOTED
        CHECK(((const uint32_t*)map)[i] == 0xff0000ffu);
#else
        CHECK(((const uint32_t*)map)[i] == pattern);
#endif
#ifdef PODISH_VK_STOCK_PROMOTED
    VkMemoryUnmapInfo unmapInfo = {.sType = VK_STRUCTURE_TYPE_MEMORY_UNMAP_INFO, .memory = memory[1]};
    CHECK(vkUnmapMemory2KHR(device, &unmapInfo) == VK_SUCCESS);
    line("PASS: actual deferred copy_commands2 buffer/image upload/copy/blit/readback");
    vkTrimCommandPoolKHR(device, pool, 0);
    line("PASS: real maintenance1 command pool trim retains valid submitted commands");
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    ibar.image = other[2];
    ibar.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.srcAccessMask = 0;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ibar);
    VkClearColorValue green = {.float32 = {0, 1, 0, 1}};
    vkCmdClearColorImage(cmd, other[2], VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &green, 1, &ibar.subresourceRange);
    ibar.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    ibar.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ibar);
    ibar.image = image;
    ibar.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ibar);
    VkImageResolve2 resolveRegion = {.sType = VK_STRUCTURE_TYPE_IMAGE_RESOLVE_2,
                                     .srcSubresource = region.imageSubresource,
                                     .dstSubresource = region.imageSubresource,
                                     .extent = region.imageExtent};
    VkResolveImageInfo2 resolve = {.sType = VK_STRUCTURE_TYPE_RESOLVE_IMAGE_INFO_2,
                                   .srcImage = other[2],
                                   .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                   .dstImage = image,
                                   .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                   .regionCount = 1,
                                   .pRegions = &resolveRegion};
    vkCmdResolveImage2KHR(cmd, &resolve);
    ibar.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    ibar.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    ibar.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    ibar.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1,
                         &ibar);
    readImage.srcImage = image;
    readImage.dstBuffer = buffers[1];
    vkCmdCopyImageToBuffer2KHR(cmd, &readImage);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    transferWait = 2;
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    transferSignal.value = transferWait;
    CHECK(vkSignalSemaphoreKHR(device, &transferSignal) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    vkDestroySemaphore(device, transferTimeline, NULL);
    CHECK(vkMapMemory2KHR(device, &mapInfo, &map) == VK_SUCCESS && map);
    if (!(flags[1] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange range = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory[1], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
    }
    for (unsigned i = 0; i < Bytes / 4; ++i)
        CHECK(((const uint32_t*)map)[i] == 0xff00ff00u);
    CHECK(vkUnmapMemory2KHR(device, &unmapInfo) == VK_SUCCESS);
    line("PASS: actual deferred 4x MSAA resolve2 green pixels");
#ifdef PODISH_VK_DIRECT_PROMOTED
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    copyRegion.pNext = &copyRegion;
    vkCmdCopyBuffer2KHR(cmd, &copyInfo);
    CHECK(vkEndCommandBuffer(cmd) != VK_SUCCESS);
    line("PASS: copy2 rejects cyclic nested pNext and invalidates recording");
#endif
    for (unsigned i = 0; i < 4; ++i) {
        vkDestroyImage(device, other[i], NULL);
        vkFreeMemory(device, otherMemory[i], NULL);
    }
    vkDestroyImage(device, image, NULL);
    vkFreeMemory(device, imageMemory, NULL);
    line("PASS: requirements2, dedicated buffer/image allocation, native bind2, map_memory2 readback (1024 red + 1024 "
         "green pixels)");
#else
    vkUnmapMemory(device, memory[1]);
#endif
    vkDestroyFence(device, fence, NULL);
    vkFreeCommandBuffers(device, pool, 1, &cmd);
#ifdef PODISH_VK_STOCK_DRAW
#ifdef PODISH_VK_IMAGE_LIMITS_PROBE
    {
        // Separate opt-in maximum extent check: 16 MiB color image plus
        // 16 MiB readback buffer, no increase to the old device budget.
        LOAD(vkGetPhysicalDeviceProperties);
        LOAD(vkGetPhysicalDeviceImageFormatProperties);
        VkPhysicalDeviceProperties properties;
        vkGetPhysicalDeviceProperties(physical, &properties);
        CHECK(properties.limits.maxImageDimension2D == 2048 && properties.limits.maxFramebufferWidth == 2048 &&
              properties.limits.maxFramebufferHeight == 2048);
        VkImageFormatProperties fp;
        CHECK(vkGetPhysicalDeviceImageFormatProperties(
                  physical, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D, VK_IMAGE_TILING_OPTIMAL,
                  VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT, 0, &fp) == VK_SUCCESS);
        CHECK(fp.maxExtent.width == 2048 && fp.maxExtent.height == 2048 && fp.maxResourceSize >= 16u * 1024u * 1024u);
        VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                                 .size = 2048u * 2048u * 4u,
                                 .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT};
        VkBuffer largeReadback;
        CHECK(vkCreateBuffer(device, &bi, NULL, &largeReadback) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetBufferMemoryRequirements(device, largeReadback, &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) ||
                !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
            type++;
        CHECK(type < mp.memoryTypeCount);
        CHECK(mp.memoryHeaps[mp.memoryTypes[type].heapIndex].size >= 64u * 1024u * 1024u);
        VkMemoryAllocateInfo mi = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        VkDeviceMemory largeMemory;
        CHECK(vkAllocateMemory(device, &mi, NULL, &largeMemory) == VK_SUCCESS);
        CHECK(vkBindBufferMemory(device, largeReadback, largeMemory, 0) == VK_SUCCESS);
        CHECK(stock_draw(loader, physical, device, queue, pool, largeReadback, largeMemory,
                         mp.memoryTypes[type].propertyFlags, 0, 2048) == 0);
        vkDestroyBuffer(device, largeReadback, NULL);
        vkFreeMemory(device, largeMemory, NULL);
    }
#endif
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 0, 32) == 0);
#ifndef PODISH_VK_STOCK_PROMOTED
    CHECK(async_graphics_probe(loader, physical, device, queue, family, false, false, false) == 0);
    CHECK(async_graphics_probe(loader, physical, device, queue, family, true, false, false) == 0);
    CHECK(async_graphics_probe(loader, physical, device, queue, family, true, false, true) == 0);
#endif
#ifdef PODISH_VK_STOCK_PROMOTED
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 1, 32) == 0);
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 2, 32) == 0);
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 3, 32) == 0);
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 4, 32) == 0);
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 5, 32) == 0);
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 6, 32) == 0);
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 7, 32) == 0);
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 8, 32) == 0);
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 9, 32) == 0);
    CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], 10, 32) == 0);
    for (unsigned mode = 11; mode < 77 + 2 * sizeof(compressedFixtures) / sizeof(compressedFixtures[0]); ++mode)
        CHECK(stock_draw(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], mode, 32) == 0);
    CHECK(input_attachment_probe(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], false, 1) ==
          0);
    CHECK(input_attachment_probe(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], true, 1) == 0);
    CHECK(input_attachment_probe(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], false, 4) ==
          0);
    CHECK(input_attachment_probe(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1], true, 4) == 0);
    for (unsigned mode = 0; mode < 3; ++mode)
        CHECK(mrt_probe(loader, physical, device, queue, pool, 2, mode, false, 1, false,
                        VK_FORMAT_R16G16B16A16_SFLOAT) == 0);
    for (unsigned mode = 0; mode < 3; ++mode) {
        CHECK(mrt_probe_depth_ex(loader, physical, device, queue, pool, 2, mode, false, 1, false,
                                 VK_FORMAT_R8G8B8A8_UNORM, VK_FORMAT_D16_UNORM, true) == 0);
        CHECK(mrt_probe_depth_ex(loader, physical, device, queue, pool, 2, mode, false, 1, false,
                                 VK_FORMAT_R8G8B8A8_UNORM, VK_FORMAT_D32_SFLOAT, true) == 0);
    }
    for (unsigned mode = 0; mode < 3; ++mode) {
        CHECK(mrt_probe_depth(loader, physical, device, queue, pool, 2, mode, false, 1, false, VK_FORMAT_R8G8B8A8_UNORM,
                              VK_FORMAT_D16_UNORM) == 0);
        CHECK(mrt_probe_depth(loader, physical, device, queue, pool, 2, mode, false, 1, false, VK_FORMAT_R8G8B8A8_UNORM,
                              VK_FORMAT_D32_SFLOAT) == 0);
    }
    for (unsigned mode = 0; mode < 3; ++mode)
        CHECK(mrt_probe(loader, physical, device, queue, pool, 2, mode, false, 1, false, VK_FORMAT_R8G8B8A8_UNORM) ==
              0);
    const VkFormat colorFormats[] = {VK_FORMAT_R8G8B8A8_SRGB, VK_FORMAT_B8G8R8A8_UNORM, VK_FORMAT_B8G8R8A8_SRGB};
    for (unsigned f = 0; f < 3; f++)
        for (unsigned mode = 0; mode < 3; ++mode)
            CHECK(mrt_probe(loader, physical, device, queue, pool, 2, mode, false, 1, false, colorFormats[f]) == 0);
    for (unsigned mode = 0; mode < 3; ++mode)
        CHECK(mrt_probe(loader, physical, device, queue, pool, 4, mode, false, 1, false, VK_FORMAT_R8G8B8A8_UNORM) ==
              0);
    for (unsigned mode = 0; mode < 3; ++mode)
        CHECK(mrt_probe(loader, physical, device, queue, pool, 8, mode, false, 1, false, VK_FORMAT_R8G8B8A8_UNORM) ==
              0);
    for (unsigned mode = 0; mode < 3; ++mode)
        CHECK(mrt_probe(loader, physical, device, queue, pool, 2, mode, true, 1, false, VK_FORMAT_R8G8B8A8_UNORM) == 0);
    for (unsigned mode = 0; mode < 3; ++mode)
        CHECK(mrt_probe(loader, physical, device, queue, pool, 2, mode, false, 256, false, VK_FORMAT_R8G8B8A8_UNORM) ==
              0);
    for (unsigned mode = 0; mode < 3; mode++)
        CHECK(mrt_probe(loader, physical, device, queue, pool, 2, mode, false, 16, true, VK_FORMAT_R8G8B8A8_UNORM) ==
              0);
#endif
#endif
#ifdef PODISH_VK_STOCK_PROMOTED
    CHECK(sync2_probe(loader, device, queue, pool, buffers, memory[1], flags[1]) == 0);
    CHECK(timeline_probe(loader, device, queue, pool, buffers, memory[1], flags[1]) == 0);
    CHECK(pending_resources_probe(loader, physical, device, queue, pool, buffers, memory, flags) == 0);
    CHECK(pending_images_probe(loader, physical, device, queue, pool, buffers[1], memory[1], flags[1]) == 0);
    CHECK(async_graphics_probe(loader, physical, device, queue, family, false, false, false) == 0);
    CHECK(async_graphics_probe(loader, physical, device, queue, family, true, false, false) == 0);
    CHECK(async_graphics_probe(loader, physical, device, queue, family, true, true, false) == 0);
    CHECK(async_graphics_probe(loader, physical, device, queue, family, true, true, true) == 0);
    CHECK(array_image_probe(loader, physical, device, queue, pool, 6) == 0);
    CHECK(array_image_probe(loader, physical, device, queue, pool, 16) == 0);
    CHECK(multiview_probe(loader, physical, device, queue, pool, 0) == 0);
    CHECK(multiview_probe(loader, physical, device, queue, pool, 1) == 0);
    CHECK(depth_resolve_probe(loader, physical, device, queue, pool) == 0);
    CHECK(descriptor_template_probe(loader, physical, device, queue, pool) == 0);
    CHECK(four_sets_probe(loader, physical, device, queue, pool, false) == 0);
    CHECK(descriptor_uniform_minima_probe(loader, physical, device, queue, pool, 12, false) == 0);
    CHECK(descriptor_uniform_minima_probe(loader, physical, device, queue, pool, 24, false) == 0);
    CHECK(descriptor_uniform_minima_probe(loader, physical, device, queue, pool, 72, false) == 0);
    CHECK(descriptor_uniform_minima_probe(loader, physical, device, queue, pool, 3, true) == 0);
    CHECK(descriptor_uniform_minima_probe(loader, physical, device, queue, pool, 24, true) == 0);
    CHECK(descriptor_uniform_minima_probe(loader, physical, device, queue, pool, 127, false) == 0);
    CHECK(four_sets_probe(loader, physical, device, queue, pool, true) == 0);
    CHECK(multi_invocation_probe(loader, physical, device, queue, pool) == 0);
    CHECK(descriptor_array_probe(loader, physical, device, queue, pool, 16) == 0);
    CHECK(descriptor_array_probe(loader, physical, device, queue, pool, 64) == 0);
    CHECK(descriptor_array_probe(loader, physical, device, queue, pool, 256) == 0);
    CHECK(descriptor_array_probe(loader, physical, device, queue, pool, 1024) == 0);
#endif
    vkDestroyCommandPool(device, pool, NULL);
    for (unsigned i = 0; i < 2; ++i) {
        vkDestroyBuffer(device, buffers[i], NULL);
        vkFreeMemory(device, memory[i], NULL);
    }
#ifndef PODISH_VK_STOCK_PROMOTED
    line("PASS: standard stock-loader native fenced GPU fill/copy, explicit transfer/host dependencies and 4096-byte "
         "mapped readback");
#endif
    return 0;
}
