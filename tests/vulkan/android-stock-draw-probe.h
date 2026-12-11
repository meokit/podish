// Legal public-loader triangle probe. Deliberate invalid arguments remain
// in direct bridge fixtures because a stock loader may dereference invalid
// dispatchable handles before reaching the HAL.
#include "compressed-blit-probe.h"
#include "compressed-copy-probe.h"
#include "shaders/address-sample-spirv.h"
#include "shaders/array-sample-spirv.h"
#include "shaders/compressed-fixtures.h"
#include "shaders/compressed-linear-edge-spirv.h"
#include "shaders/compressed-signed-linear-edge-spirv.h"
#include "shaders/cube-sample-spirv.h"
#include "shaders/descriptor-sampler-minima-spirv.h"
#include "shaders/descriptor-uniform-minima-spirv.h"
#include "shaders/eac-signed-edge-spirv.h"
#include "shaders/etc2-edge-spirv.h"
#include "shaders/graphics-storage-read-spirv.h"
#include "shaders/instanced-mesh-spirv.h"
#include "shaders/interpolation-spirv.h"
#include "shaders/mip-chain-spirv.h"
#include "shaders/multi-vertex-spirv.h"
#include "shaders/packed-mesh-spirv.h"
#include "shaders/primitive-position-spirv.h"
#include "shaders/relaxed-block-spirv.h"
#include "shaders/sample-texture-spirv.h"
#include "shaders/triangle-spirv.h"
#include "shaders/varying-mesh-spirv.h"
#include "shaders/vertex-dynamic-spirv.h"
#include "shaders/vertex-matrix-spirv.h"
#include "shaders/vertex-push-spirv.h"
#include "shaders/vertex-texture-lod-spirv.h"
#include "shaders/vertex-uniform-spirv.h"
#include "shaders/wide-vertex-spirv.h"
#include "storage-image-probe.h"
#include <string.h>
static void wide_uniform_value(unsigned i, float* a) {
    a[0] = (i + 1) / 4096.0f;
    a[1] = (i % 7 + 1) / 512.0f;
    a[2] = (i % 5 + 1) / 512.0f;
    a[3] = (i % 11 + 1) / 1024.0f;
}
static void graphics_storage_value(unsigned i, float* a) {
    const float values[3][4] = {{.25f, .125f, .5f, .25f}, {.125f, .25f, .125f, .5f}, {.5f, .25f, .25f, .25f}};
    memcpy(a, values[i], 16);
}
static uint32_t wide_sample_pixel(unsigned layer, unsigned x, unsigned y) {
    uint32_t r = 24 + 5 * layer + 16 * x + 8 * y, g = 16 + 3 * layer + 8 * x + 32 * y,
             b = 32 + 2 * layer + 32 * x + 8 * y, a = 96 + 3 * layer + 4 * x + 8 * y;
    return r | (g << 8) | (b << 16) | (a << 24);
}
static int stock_draw(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue, VkCommandPool pool,
                      VkBuffer readback, VkDeviceMemory memory, VkMemoryPropertyFlags flags, unsigned viewportMode,
                      unsigned side) {
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetPhysicalDeviceProperties);
    LOAD(vkGetPhysicalDeviceFormatProperties);
    LOAD(vkGetPhysicalDeviceImageFormatProperties);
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
    LOAD(vkCmdClearDepthStencilImage);
    LOAD(vkCmdClearColorImage);
    LOAD(vkCreateSemaphore);
    LOAD(vkDestroySemaphore);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdDraw);
    LOAD(vkCmdBindVertexBuffers);
    LOAD(vkCmdBindIndexBuffer);
    LOAD(vkCmdDrawIndexed);
    LOAD(vkCmdSetViewport);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkCmdCopyBufferToImage);
    LOAD(vkCmdCopyImage);
    LOAD(vkCmdBlitImage);
    LOAD(vkCmdUpdateBuffer);
    LOAD(vkCreateSampler);
    LOAD(vkDestroySampler);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkFlushMappedMemoryRanges);
    LOAD(vkCreateBuffer);
    LOAD(vkDestroyBuffer);
    LOAD(vkGetBufferMemoryRequirements);
    LOAD(vkBindBufferMemory);
    LOAD(vkCreateDescriptorSetLayout);
    LOAD(vkDestroyDescriptorSetLayout);
    LOAD(vkCreateDescriptorPool);
    LOAD(vkDestroyDescriptorPool);
    LOAD(vkAllocateDescriptorSets);
    LOAD(vkUpdateDescriptorSets);
    LOAD(vkCmdBindDescriptorSets);
    LOAD(vkCmdPushConstants);
    CHECK(side == 32 || (side == 2048 && viewportMode == 0));
    const unsigned compressedCount = sizeof(compressedFixtures) / sizeof(compressedFixtures[0]);
    const unsigned vertexResourceBase = 47 + 2 * compressedCount;
    const int dynamicShared = viewportMode == vertexResourceBase + 6,
              dynamicArray = viewportMode == vertexResourceBase + 7;
    const int dynamicUniform = dynamicShared || dynamicArray;
    const int uniformShared = viewportMode == vertexResourceBase || dynamicShared;
    const int matrixUniform = viewportMode == vertexResourceBase + 4;
    const int matrixPush = viewportMode == vertexResourceBase + 5;
    const int matrixTransformMode = matrixUniform || matrixPush;
    const int vertexUniform = uniformShared || viewportMode == vertexResourceBase + 1 || matrixUniform || dynamicArray;
    const int pushOverlap = viewportMode == vertexResourceBase + 3;
    const int vertexPush = viewportMode == vertexResourceBase + 2 || pushOverlap || matrixPush;
    const int vertexArraySeparate = viewportMode == vertexResourceBase + 24 || viewportMode == vertexResourceBase + 25;
    const int vertexSample =
        viewportMode == vertexResourceBase + 8 || viewportMode == vertexResourceBase + 9 || vertexArraySeparate;
    const int vertexSampleSync2 = viewportMode == vertexResourceBase + 9 || viewportMode == vertexResourceBase + 25;
    const int vertexResources = vertexUniform || vertexPush || vertexSample;
    const int computeArraySeparate = viewportMode == vertexResourceBase + 26 || viewportMode == vertexResourceBase + 27;
    const int computeSample =
        viewportMode == vertexResourceBase + 20 || viewportMode == vertexResourceBase + 21 || computeArraySeparate;
    const int fourStorage = viewportMode == vertexResourceBase + 28 || viewportMode == vertexResourceBase + 29;
    const int storageSample = viewportMode == vertexResourceBase + 10 || viewportMode == vertexResourceBase + 11 ||
                              computeSample || fourStorage;
    const int storageSync2 = viewportMode == vertexResourceBase + 11 || viewportMode == vertexResourceBase + 21 ||
                             viewportMode == vertexResourceBase + 27 || viewportMode == vertexResourceBase + 29;
    const int wideVertex = viewportMode == vertexResourceBase + 12;
    const int wideStride = viewportMode == vertexResourceBase + 14;
    const int sparseVertex = viewportMode == vertexResourceBase + 13 || wideStride;
    const int wideVaryings = viewportMode == vertexResourceBase + 15;
    const int wideUniforms = viewportMode == vertexResourceBase + 16;
    const int graphicsDynamicStorage = viewportMode == vertexResourceBase + 23;
    const int graphicsStorage = viewportMode == vertexResourceBase + 22 || graphicsDynamicStorage;
    const int wideBuffers = wideUniforms || graphicsStorage;
    const unsigned wideCount = graphicsStorage ? 3 : 72;
    const VkDescriptorType graphicsStorageType =
        graphicsDynamicStorage ? VK_DESCRIPTOR_TYPE_STORAGE_BUFFER_DYNAMIC : VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
    const int wideArray = viewportMode == vertexResourceBase + 19;
    const int wideCombined = viewportMode == vertexResourceBase + 17 || wideArray;
    const int wideSeparate = viewportMode == vertexResourceBase + 18;
    const int wideSamples = wideCombined || wideSeparate;
    const int uvStreams = wideVaryings || wideBuffers || wideSamples;
    const int wideMesh = wideVertex || sparseVertex || uvStreams;
    // Column-major matrix: rotate 90 degrees, scale by .5, translate.
    const float matrixTransform[16] = {0, -.5f, 0, 0, .5f, 0, 0, 0, 0, 0, 1, 0, .25f, -.125f, 0, 1};
    const unsigned vertexBytes = matrixUniform ? 64 : 16;
    const int compressedTexture = viewportMode >= 47 && viewportMode - 47 < 2 * compressedCount;
    const int linearCompressed = compressedTexture && viewportMode - 47 >= compressedCount;
    const CompressedFixture* compressed =
        compressedTexture ? &compressedFixtures[(viewportMode - 47) % compressedCount] : NULL;
    unsigned blockWidth = compressed ? compressed->width : 4, blockHeight = compressed ? compressed->height : 4,
             blockBytes = compressed ? compressed->bytes : 8;
    const VkExtent3D baseExtent = {2 * blockWidth - 1, blockHeight + 1, 1},
                     edgeExtent = {baseExtent.width / 2, baseExtent.height / 2, 1};
    const int extraTexture = viewportMode >= 44 && viewportMode <= 46;
    const int srgbTexture = viewportMode == 44 || viewportMode == 46;
    const int bgraTexture = viewportMode == 45 || viewportMode == 46;
    const VkFormat textureFormat = compressedTexture ? compressed->format
                                   : bgraTexture ? (srgbTexture ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM)
                                                 : (srgbTexture ? VK_FORMAT_R8G8B8A8_SRGB : VK_FORMAT_R8G8B8A8_UNORM);
    const int cubeSample = viewportMode == 39;
    const int addressSample = viewportMode >= 40 && viewportMode <= 43;
    const int arraySample = viewportMode == 37 || viewportMode == 38 || vertexArraySeparate;
    const int varying = (viewportMode >= 18 && viewportMode <= 36) || vertexResources || wideMesh,
              uvTexture = viewportMode == 19;
    const int packed = viewportMode == 23, instanced = viewportMode == 24 || viewportMode == 25;
    const int multiDraw = viewportMode >= 20 && viewportMode <= 22, sharedIndices = viewportMode >= 21;
    const unsigned drawCount = viewportMode == 22 ? 4 : multiDraw ? 2 : 1;
    const int restart = viewportMode >= 31 && viewportMode <= 34, restartFan = viewportMode == 32,
              restartLine = viewportMode == 33, restartEmpty = viewportMode == 34;
    const int strip = viewportMode == 26 || viewportMode == 31 || restartEmpty, fan = viewportMode == 27 || restartFan,
              triangleTopology = strip || fan;
    const int lineList = viewportMode == 28, lineStrip = viewportMode == 29 || restartLine, point = viewportMode == 30,
              smallPrimitive = lineList || lineStrip || point;
    const int interpolation = viewportMode == 35 || viewportMode == 36, decoratedProducer = viewportMode == 36;
    const int mesh = (viewportMode >= 16 && viewportMode <= 36) || vertexResources || wideMesh,
              meshIndexed = mesh && viewportMode >= 17 && viewportMode != 25 && viewportMode != 35 &&
                            (!strip || restart) && !lineList && !point;
    const unsigned restartCount = restartEmpty ? 4 : restartLine ? 7 : 14;
    const int mixed = viewportMode == 3 || viewportMode == 4;
    const int relaxed = viewportMode == 5;
    const int chain = (viewportMode >= 11 && viewportMode <= 15) || arraySample || cubeSample || vertexSample;
    const int mipLinear = viewportMode == 12, mipImplicit = viewportMode == 13;
    const int mipDynamic = viewportMode == 14, mipGrad = viewportMode == 15;
    const int sampled = (viewportMode >= 6 && viewportMode <= 10) || chain || uvTexture || addressSample ||
                        extraTexture || compressedTexture || vertexResources || storageSample || wideMesh;
    const int separate = viewportMode == 7 || viewportMode == 38 || vertexArraySeparate;
    const int linear = viewportMode == 8;
    const int mipmapped = viewportMode == 9;
    const int attachmentSample = viewportMode == 10;
    const int negativeViewport = viewportMode == 1 || viewportMode == 2;
    VkImageLayout depthLayout = viewportMode == 3 ? VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_STENCIL_ATTACHMENT_OPTIMAL
                                                  : VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_STENCIL_READ_ONLY_OPTIMAL;
    VkImageCreateInfo ici = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                             .imageType = VK_IMAGE_TYPE_2D,
                             .format = VK_FORMAT_R8G8B8A8_UNORM,
                             .extent = {side, side, 1},
                             .mipLevels = 1,
                             .arrayLayers = 1,
                             .samples = VK_SAMPLE_COUNT_1_BIT,
                             .usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT};
    if (mixed)
        ici.usage |= VK_IMAGE_USAGE_SAMPLED_BIT;
    VkImage image = 0;
    CHECK(vkCreateImage(device, &ici, NULL, &image) == VK_SUCCESS);
    VkPhysicalDeviceMemoryProperties mp = {0};
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkMemoryRequirements req = {0};
    vkGetImageMemoryRequirements(device, image, &req);
    uint32_t type = 0;
    while (type < mp.memoryTypeCount &&
           (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
        ++type;
    CHECK(type < mp.memoryTypeCount);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    VkDeviceMemory imageMemory = 0;
    CHECK(vkAllocateMemory(device, &ai, NULL, &imageMemory) == VK_SUCCESS);
    CHECK(vkBindImageMemory(device, image, imageMemory, 0) == VK_SUCCESS);
    VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                .image = image,
                                .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                .format = VK_FORMAT_R8G8B8A8_UNORM,
                                .subresourceRange = range};
    VkImageViewUsageCreateInfo viewUsage = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_USAGE_CREATE_INFO,
                                            .usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT};
    if (mixed)
        vi.pNext = &viewUsage;
    VkImageView view = 0;
#ifdef PODISH_VK_DIRECT_PROMOTED
    VkImageView sampledOnly = VK_NULL_HANDLE;
    if (mixed) {
        viewUsage.usage = VK_IMAGE_USAGE_STORAGE_BIT;
        CHECK(vkCreateImageView(device, &vi, NULL, &view) != VK_SUCCESS);
        viewUsage.usage = VK_IMAGE_USAGE_SAMPLED_BIT;
        CHECK(vkCreateImageView(device, &vi, NULL, &sampledOnly) == VK_SUCCESS);
        viewUsage.usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
    }
#endif
    CHECK(vkCreateImageView(device, &vi, NULL, &view) == VK_SUCCESS);
    VkImage depth = VK_NULL_HANDLE;
    VkDeviceMemory depthMemory = VK_NULL_HANDLE;
    VkImageView depthView = VK_NULL_HANDLE;
    VkImageSubresourceRange depthRange = {VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, 0, 1, 0, 1};
    if (mixed) {
        ici.format = VK_FORMAT_D32_SFLOAT_S8_UINT;
        ici.usage = VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
        CHECK(vkCreateImage(device, &ici, NULL, &depth) == VK_SUCCESS);
        vkGetImageMemoryRequirements(device, depth, &req);
        type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu)))
            type++;
        CHECK(type < mp.memoryTypeCount);
        ai.allocationSize = req.size;
        ai.memoryTypeIndex = type;
        CHECK(vkAllocateMemory(device, &ai, NULL, &depthMemory) == VK_SUCCESS);
        CHECK(vkBindImageMemory(device, depth, depthMemory, 0) == VK_SUCCESS);
        vi.image = depth;
        vi.format = ici.format;
        vi.subresourceRange = depthRange;
        viewUsage.usage = VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT;
        CHECK(vkCreateImageView(device, &vi, NULL, &depthView) == VK_SUCCESS);
    }
    VkAttachmentDescription attachment = {.format = VK_FORMAT_R8G8B8A8_UNORM,
                                          .samples = VK_SAMPLE_COUNT_1_BIT,
                                          .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                          .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                          .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                                          .stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                          .initialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                          .finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkAttachmentDescription attachments[2] = {attachment,
                                              {.format = VK_FORMAT_D32_SFLOAT_S8_UINT,
                                               .samples = VK_SAMPLE_COUNT_1_BIT,
                                               .loadOp = VK_ATTACHMENT_LOAD_OP_LOAD,
                                               .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                               .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_LOAD,
                                               .stencilStoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                                               .initialLayout = depthLayout,
                                               .finalLayout = depthLayout}};
    VkAttachmentReference ref = {0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkAttachmentReference depthRef = {1, depthLayout};
    VkSubpassDescription sub = {.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
                                .colorAttachmentCount = 1,
                                .pColorAttachments = &ref,
                                .pDepthStencilAttachment = mixed ? &depthRef : NULL};
    VkRenderPassCreateInfo rci = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                  .attachmentCount = mixed ? 2 : 1,
                                  .pAttachments = attachments,
                                  .subpassCount = 1,
                                  .pSubpasses = &sub};
    VkRenderPass pass = 0;
    CHECK(vkCreateRenderPass(device, &rci, NULL, &pass) == VK_SUCCESS);
    VkImageView views[2] = {view, depthView};
    VkFramebufferCreateInfo fci = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                   .renderPass = pass,
                                   .attachmentCount = mixed ? 2 : 1,
                                   .pAttachments = views,
                                   .width = side,
                                   .height = side,
                                   .layers = 1};
    VkFramebuffer frame = 0;
#ifdef PODISH_VK_DIRECT_PROMOTED
    if (mixed) {
        views[0] = sampledOnly;
        CHECK(vkCreateFramebuffer(device, &fci, NULL, &frame) != VK_SUCCESS);
        views[0] = view;
        vkDestroyImageView(device, sampledOnly, NULL);
    }
#endif
    CHECK(vkCreateFramebuffer(device, &fci, NULL, &frame) == VK_SUCCESS);
    VkPipelineLayoutCreateInfo lci = {.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    VkBuffer uniformBuffer = VK_NULL_HANDLE;
    VkDeviceMemory uniformMemory = VK_NULL_HANDLE;
    VkDescriptorSetLayout setLayout = VK_NULL_HANDLE;
    VkDescriptorPool descriptorPool = VK_NULL_HANDLE;
    VkDescriptorSet descriptorSet = VK_NULL_HANDLE, extraSet = VK_NULL_HANDLE;
    VkDescriptorSetLayout extraSetLayout = VK_NULL_HANDLE, dynamicLayouts[2];
    uint32_t dynamicStep = 0;
    VkPushConstantRange pushRange = {VK_SHADER_STAGE_FRAGMENT_BIT, 0, 16};
    VkImage texture = VK_NULL_HANDLE;
    VkDeviceMemory textureMemory = VK_NULL_HANDLE;
    VkImageView textureView = VK_NULL_HANDLE;
    VkSampler sampler = VK_NULL_HANDLE;
    VkSampler wideSamplers[4];
    VkImageView wideViews[16];
    VkDescriptorSetLayout wideLayouts[4];
    VkDescriptorSet wideSets[4];
    uint32_t wideTexels[16 * 4];
    if (wideSamples)
        for (unsigned l = 0; l < 16; ++l)
            for (unsigned y = 0; y < 2; ++y)
                for (unsigned x = 0; x < 2; ++x)
                    wideTexels[l * 4 + y * 2 + x] = wide_sample_pixel(l, x, y);
    VkFramebuffer textureFrame = VK_NULL_HANDLE;
    uint32_t texels[4] = {0xff0000ff, 0xff00ff00, 0xff00ffff, 0xffff00ff};
    if (storageSample || wideMesh) {
        const uint32_t source[4] = {0xff204080u, 0xff408020u, 0xff802040u, 0xffa0c060u};
        memcpy(texels, source, sizeof(texels));
    }
    const uint32_t srgbEncoded[4] = {0xa0c04080, 0x6080c040, 0xe04080c0, 0xc0e0a020};
    const uint32_t srgbDecoded[4] = {0xa0860d37, 0x6037860d, 0xe00d3786, 0xc0be5a04};
    if (extraTexture)
        memcpy(texels, srgbEncoded, sizeof(texels));
    // Padded upload: nonzero initial offset, 3 blocks of row pitch,
    // unused guard blocks, and a separate sub-block edge mip.
    uint8_t compressedWords[128];
    if (compressedTexture) {
        memset(compressedWords, 0xab, sizeof(compressedWords));
        const unsigned slots[] = {1, 2, 4, 5, 7};
        for (unsigned i = 0; i < 5; i++)
            memcpy(compressedWords + slots[i] * blockBytes, compressed->block[i], blockBytes);
    }
    if (storageSample) {
        CHECK(storage_image_probe(loader, physical, device, queue, pool, readback, memory, flags, storageSync2,
                                  computeSample, computeArraySeparate, fourStorage, texels, &texture, &textureMemory,
                                  &textureView) == 0);
    }
    if (sampled && !storageSample) {
        VkFormatProperties fp;
        vkGetPhysicalDeviceFormatProperties(physical, textureFormat, &fp);
        CHECK(fp.optimalTilingFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT);
        if (linear || mipLinear || linearCompressed)
            CHECK(fp.optimalTilingFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT);
        VkImageCreateInfo ti = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                                .imageType = VK_IMAGE_TYPE_2D,
                                .format = VK_FORMAT_R8G8B8A8_UNORM,
                                .extent = {2, 2, 1},
                                .mipLevels = 1,
                                .arrayLayers = 1,
                                .samples = VK_SAMPLE_COUNT_1_BIT,
                                .usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_SAMPLED_BIT};
        if (compressedTexture) {
            ti.format = textureFormat;
            ti.extent = baseExtent;
            ti.mipLevels = 2;
            ti.usage |= VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
            VkImageFormatProperties props;
            CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, ti.format, ti.imageType, ti.tiling, ti.usage, 0,
                                                           &props) == VK_SUCCESS);
            CHECK(props.maxExtent.width >= baseExtent.width && props.maxMipLevels >= 2 &&
                  props.sampleCounts == VK_SAMPLE_COUNT_1_BIT);
            CHECK(!(fp.optimalTilingFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT));
        }
        if (extraTexture) {
            ti.format = textureFormat;
            ti.usage |= VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
            VkImageFormatProperties props;
            CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, ti.format, ti.imageType, ti.tiling, ti.usage, 0,
                                                           &props) == VK_SUCCESS &&
                  props.maxExtent.width >= 2 && props.sampleCounts == VK_SAMPLE_COUNT_1_BIT);
            CHECK(fp.optimalTilingFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT);
        }
        if (attachmentSample)
            ti.usage |= VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
        if (chain) {
            ti.extent.width = ti.extent.height = 16;
            ti.mipLevels = 4;
        }
        if (arraySample)
            ti.arrayLayers = 4;
        if (wideSamples)
            ti.arrayLayers = 16;
        if (cubeSample) {
            ti.flags = VK_IMAGE_CREATE_CUBE_COMPATIBLE_BIT;
            ti.extent.width = ti.extent.height = 512;
            ti.arrayLayers = 6;
            VkImageFormatProperties props;
            CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, ti.format, ti.imageType, ti.tiling, ti.usage,
                                                           ti.flags, &props) == VK_SUCCESS);
            CHECK(props.maxExtent.width == 512 && props.maxExtent.height == 512 && props.maxArrayLayers >= 6 &&
                  props.maxMipLevels >= 4 && props.sampleCounts == VK_SAMPLE_COUNT_1_BIT);
        }
        if (mipmapped) {
            ti.extent.width = ti.extent.height = 16;
            ti.mipLevels = 4;
            ti.arrayLayers = 16;
            ti.usage |= VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
            VkImageFormatProperties props;
            CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, ti.format, ti.imageType, ti.tiling, ti.usage, 0,
                                                           &props) == VK_SUCCESS);
            CHECK(props.maxMipLevels == 4 && props.maxArrayLayers >= 16);
            VkImageFormatProperties linearProps;
            CHECK(vkGetPhysicalDeviceImageFormatProperties(physical, ti.format, ti.imageType, VK_IMAGE_TILING_LINEAR,
                                                           VK_IMAGE_USAGE_TRANSFER_SRC_BIT |
                                                               VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                                                           0, &linearProps) == VK_SUCCESS);
            CHECK(linearProps.maxMipLevels == 1 && linearProps.maxArrayLayers == 1);
        }
        CHECK(vkCreateImage(device, &ti, NULL, &texture) == VK_SUCCESS);
        vkGetImageMemoryRequirements(device, texture, &req);
        for (type = 0; type < mp.memoryTypeCount &&
                       (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu));
             ++type) {
        }
        CHECK(type < mp.memoryTypeCount);
        ai.allocationSize = req.size;
        ai.memoryTypeIndex = type;
        CHECK(vkAllocateMemory(device, &ai, NULL, &textureMemory) == VK_SUCCESS);
        CHECK(vkBindImageMemory(device, texture, textureMemory, 0) == VK_SUCCESS);
        VkImageViewCreateInfo tv = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                    .image = texture,
                                    .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                    .format = ti.format,
                                    .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
        if (mipmapped) {
            tv.subresourceRange.baseMipLevel = 3;
            tv.subresourceRange.baseArrayLayer = 15;
        }
        if (chain) {
            tv.subresourceRange.baseMipLevel = mipImplicit ? 1 : 0;
            tv.subresourceRange.levelCount = VK_REMAINING_MIP_LEVELS;
        }
        if (compressedTexture)
            tv.subresourceRange.levelCount = 2;
        if (arraySample) {
            tv.viewType = VK_IMAGE_VIEW_TYPE_2D_ARRAY;
            tv.subresourceRange = (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 1, 2, 1, 2};
        }
        if (cubeSample) {
            tv.viewType = VK_IMAGE_VIEW_TYPE_CUBE;
            tv.subresourceRange = (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 1, 2, 0, 6};
        }
        if (wideSamples) {
            for (unsigned i = 0; i < 16; ++i) {
                tv.subresourceRange.baseArrayLayer = i;
                CHECK(vkCreateImageView(device, &tv, NULL, &wideViews[i]) == VK_SUCCESS);
            }
            tv.subresourceRange.baseArrayLayer = 0;
            tv.subresourceRange.layerCount = 16;
        } else
            CHECK(vkCreateImageView(device, &tv, NULL, &textureView) == VK_SUCCESS);
        if (attachmentSample) {
            VkFramebufferCreateInfo tf = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                          .renderPass = pass,
                                          .attachmentCount = 1,
                                          .pAttachments = &textureView,
                                          .width = 2,
                                          .height = 2,
                                          .layers = 1};
            CHECK(vkCreateFramebuffer(device, &tf, NULL, &textureFrame) == VK_SUCCESS);
        }

        VkBuffer upload = VK_NULL_HANDLE;
        VkDeviceMemory uploadMemory = VK_NULL_HANDLE;
        if (!chain) {
            VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                                     .size = wideSamples         ? sizeof(wideTexels)
                                             : compressedTexture ? 8 * blockBytes
                                                                 : sizeof(texels),
                                     .usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT};
            CHECK(vkCreateBuffer(device, &bi, NULL, &upload) == VK_SUCCESS);
            vkGetBufferMemoryRequirements(device, upload, &req);
            for (type = 0; type < mp.memoryTypeCount &&
                           (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu));
                 ++type) {
            }
            CHECK(type < mp.memoryTypeCount);
            ai.allocationSize = req.size;
            ai.memoryTypeIndex = type;
            CHECK(vkAllocateMemory(device, &ai, NULL, &uploadMemory) == VK_SUCCESS);
            CHECK(vkBindBufferMemory(device, upload, uploadMemory, 0) == VK_SUCCESS);
        }
        VkCommandBufferAllocateInfo ucai = {
            .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
        VkCommandBufferBeginInfo ub = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        VkCommandBuffer uc;
        CHECK(vkAllocateCommandBuffers(device, &ucai, &uc) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(uc, &ub) == VK_SUCCESS);
        VkCommandBuffer clearCmd = VK_NULL_HANDLE;
        VkSemaphore timeline = VK_NULL_HANDLE;
        if (mipmapped) {
            clearCmd = uc;
            VkImageMemoryBarrier full = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                         .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                         .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                         .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                         .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                         .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                         .image = texture,
                                         .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, VK_REMAINING_MIP_LEVELS, 0,
                                                              VK_REMAINING_ARRAY_LAYERS}};
            vkCmdPipelineBarrier(clearCmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0,
                                 NULL, 0, NULL, 1, &full);
            VkClearColorValue white = {.float32 = {1, 1, 1, 1}};
            vkCmdClearColorImage(clearCmd, texture, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &white, 1,
                                 &full.subresourceRange);
            CHECK(vkEndCommandBuffer(clearCmd) == VK_SUCCESS);
            VkSemaphoreTypeCreateInfo st = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                            .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE};
            VkSemaphoreCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &st};
            CHECK(vkCreateSemaphore(device, &si, NULL, &timeline) == VK_SUCCESS);
            uint64_t value = 1;
            VkTimelineSemaphoreSubmitInfo tsi = {.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                                                 .waitSemaphoreValueCount = 1,
                                                 .pWaitSemaphoreValues = &value};
            VkPipelineStageFlags waitStage = VK_PIPELINE_STAGE_TRANSFER_BIT;
            VkSubmitInfo submitClear = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                                        .pNext = &tsi,
                                        .waitSemaphoreCount = 1,
                                        .pWaitSemaphores = &timeline,
                                        .pWaitDstStageMask = &waitStage,
                                        .commandBufferCount = 1,
                                        .pCommandBuffers = &clearCmd};
            CHECK(vkQueueSubmit(queue, 1, &submitClear, VK_NULL_HANDLE) == VK_SUCCESS);
            // Record the selected cell while the predecessor is deferred.
            CHECK(vkAllocateCommandBuffers(device, &ucai, &uc) == VK_SUCCESS);
            CHECK(vkBeginCommandBuffer(uc, &ub) == VK_SUCCESS);
        }
        if (!chain) {
            vkCmdUpdateBuffer(uc, upload, 0,
                              wideSamples         ? sizeof(wideTexels)
                              : compressedTexture ? 8 * blockBytes
                                                  : sizeof(texels),
                              wideSamples         ? (const void*)wideTexels
                              : compressedTexture ? (const void*)compressedWords
                                                  : (const void*)texels);
            VkMemoryBarrier uploadBarrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                                             .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                             .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT};
            vkCmdPipelineBarrier(uc, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1,
                                 &uploadBarrier, 0, NULL, 0, NULL);
        }
        VkImageMemoryBarrier ib = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                   .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                   .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                   .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                   .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                   .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                   .image = texture,
                                   .subresourceRange = tv.subresourceRange};
        if (chain)
            ib.subresourceRange =
                (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 0, VK_REMAINING_MIP_LEVELS, 0, 1};
        if (arraySample || cubeSample)
            ib.subresourceRange = tv.subresourceRange;
        if (!mipmapped)
            vkCmdPipelineBarrier(uc, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                                 NULL, 1, &ib);
        VkBufferImageCopy region = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, .imageExtent = {2, 2, 1}};
        if (wideSamples)
            region.imageSubresource.layerCount = 16;
        if (mipmapped) {
            region.imageSubresource.mipLevel = 3;
            region.imageSubresource.baseArrayLayer = 15;
        }
        if (compressedTexture) {
            region = (VkBufferImageCopy){.bufferOffset = blockBytes,
                                         .bufferRowLength = 3 * blockWidth,
                                         .bufferImageHeight = 2 * blockHeight,
                                         .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                         .imageExtent = baseExtent};
            vkCmdCopyBufferToImage(uc, upload, texture, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
            PFN_vkCmdCopyBufferToImage2KHR copy2 =
                (PFN_vkCmdCopyBufferToImage2KHR)vkGetDeviceProcAddr(device, "vkCmdCopyBufferToImage2KHR");
            CHECK(copy2);
            VkBufferImageCopy2 edge = {.sType = VK_STRUCTURE_TYPE_BUFFER_IMAGE_COPY_2,
                                       .bufferOffset = 7 * blockBytes,
                                       .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 1, 0, 1},
                                       .imageExtent = edgeExtent};
            VkCopyBufferToImageInfo2 copy = {.sType = VK_STRUCTURE_TYPE_COPY_BUFFER_TO_IMAGE_INFO_2,
                                             .srcBuffer = upload,
                                             .dstImage = texture,
                                             .dstImageLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                             .regionCount = 1,
                                             .pRegions = &edge};
            copy2(uc, &copy);
        } else if (cubeSample) {
            for (unsigned face = 0; face < 6; ++face)
                for (unsigned mip = 0; mip < 2; ++mip) {
                    VkClearColorValue value = {
                        .float32 = {(32.0f + 32.0f * face) / 255.0f, (64.0f + 128.0f * mip) / 255.0f, 0, 1}};
                    VkImageSubresourceRange cell = {VK_IMAGE_ASPECT_COLOR_BIT, mip + 1, 1, face, 1};
                    vkCmdClearColorImage(uc, texture, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &value, 1, &cell);
                }
        } else if (arraySample) {
            // Deliberately leave unrelated cells undefined: the native view
            // starts at layer 1/mip 1 and exposes exactly four defined cells.
            for (unsigned layer = 0; layer < 2; ++layer)
                for (unsigned mip = 0; mip < 2; ++mip) {
                    uint32_t pixel = texels[layer * 2 + mip];
                    VkClearColorValue value = {.float32 = {(float)(pixel & 255) / 255,
                                                           (float)((pixel >> 8) & 255) / 255,
                                                           (float)((pixel >> 16) & 255) / 255, 1}};
                    VkImageSubresourceRange cell = {VK_IMAGE_ASPECT_COLOR_BIT, mip + 1, 1, layer + 1, 1};
                    vkCmdClearColorImage(uc, texture, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &value, 1, &cell);
                }
        } else if (chain) {
            // Actual native writes to every level; each level has a unique
            // color and all visible levels are defined before sampling.
            for (unsigned mip = 0; mip < 4; ++mip) {
                VkClearColorValue value = {.float32 = {(float)(texels[mip] & 255) / 255.0f,
                                                       (float)((texels[mip] >> 8) & 255) / 255.0f,
                                                       (float)((texels[mip] >> 16) & 255) / 255.0f, 1}};
                VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, mip, 1, 0, 1};
                vkCmdClearColorImage(uc, texture, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &value, 1, &range);
            }
        } else
            vkCmdCopyBufferToImage(uc, upload, texture, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
        if (extraTexture || compressedTexture) {
            ib.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            ib.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            ib.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            ib.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            vkCmdPipelineBarrier(uc, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                                 NULL, 1, &ib);
            if (compressedTexture) {
                region = (VkBufferImageCopy){.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                             .imageExtent = baseExtent};
                vkCmdCopyImageToBuffer(uc, texture, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &region);
                PFN_vkCmdCopyImageToBuffer2KHR read2 =
                    (PFN_vkCmdCopyImageToBuffer2KHR)vkGetDeviceProcAddr(device, "vkCmdCopyImageToBuffer2KHR");
                CHECK(read2);
                VkBufferImageCopy2 edge = {.sType = VK_STRUCTURE_TYPE_BUFFER_IMAGE_COPY_2,
                                           .bufferOffset = 4 * blockBytes,
                                           .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 1, 0, 1},
                                           .imageExtent = edgeExtent};
                VkCopyImageToBufferInfo2 copy = {.sType = VK_STRUCTURE_TYPE_COPY_IMAGE_TO_BUFFER_INFO_2,
                                                 .srcImage = texture,
                                                 .srcImageLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                                 .dstBuffer = readback,
                                                 .regionCount = 1,
                                                 .pRegions = &edge};
                read2(uc, &copy);
            } else
                vkCmdCopyImageToBuffer(uc, texture, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &region);
        }
        ib.oldLayout = (extraTexture || compressedTexture) ? VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL
                                                           : VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        ib.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        ib.srcAccessMask =
            (extraTexture || compressedTexture) ? VK_ACCESS_TRANSFER_READ_BIT : VK_ACCESS_TRANSFER_WRITE_BIT;
        ib.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
        if (vertexSampleSync2) {
            PFN_vkCmdPipelineBarrier2KHR barrier2 =
                (PFN_vkCmdPipelineBarrier2KHR)vkGetDeviceProcAddr(device, "vkCmdPipelineBarrier2KHR");
            CHECK(barrier2);
            VkImageMemoryBarrier2 imageBarrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                                                  .srcStageMask = VK_PIPELINE_STAGE_2_TRANSFER_BIT,
                                                  .srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                                  .dstStageMask = VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT |
                                                                  VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,
                                                  .dstAccessMask = VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,
                                                  .oldLayout = ib.oldLayout,
                                                  .newLayout = ib.newLayout,
                                                  .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                                  .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                                  .image = texture,
                                                  .subresourceRange = ib.subresourceRange};
            VkDependencyInfo dependency = {.sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                                           .imageMemoryBarrierCount = 1,
                                           .pImageMemoryBarriers = &imageBarrier};
            barrier2(uc, &dependency);
        } else
            vkCmdPipelineBarrier(uc, VK_PIPELINE_STAGE_TRANSFER_BIT,
                                 VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT |
                                     ((vertexSample || wideCombined) ? VK_PIPELINE_STAGE_VERTEX_SHADER_BIT : 0),
                                 0, 0, NULL, 0, NULL, 1, &ib);
        CHECK(vkEndCommandBuffer(uc) == VK_SUCCESS);
        VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &uc};
        CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
        if (mipmapped) {
            PFN_vkSignalSemaphoreKHR signal =
                (PFN_vkSignalSemaphoreKHR)vkGetDeviceProcAddr(device, "vkSignalSemaphoreKHR");
            CHECK(signal);
            VkSemaphoreSignalInfo si = {
                .sType = VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO, .semaphore = timeline, .value = 1};
            CHECK(signal(device, &si) == VK_SUCCESS);
        }
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        vkFreeCommandBuffers(device, pool, 1, &uc);
        if (extraTexture || compressedTexture) {
            void* map;
            CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS);
            if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
                VkMappedMemoryRange inv = {
                    .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory, .size = VK_WHOLE_SIZE};
                CHECK(vkInvalidateMappedMemoryRanges(device, 1, &inv) == VK_SUCCESS);
            }
            if (compressedTexture) {
                for (unsigned i = 0; i < 5; i++)
                    for (unsigned b = 0; b < blockBytes; b++)
                        CHECK(((const uint8_t*)map)[i * blockBytes + b] == ((const uint8_t*)compressed->block[i])[b]);
            } else {
                for (unsigned i = 0; i < 4; i++)
                    CHECK(((const uint32_t*)map)[i] == texels[i]);
            }
            vkUnmapMemory(device, memory);
        }
        if (compressedTexture && !linearCompressed)
            CHECK(compressed_copy_probe(loader, physical, device, queue, pool, texture, upload, readback, memory, flags,
                                        compressed, baseExtent, edgeExtent) == 0);
        if (compressedTexture && !linearCompressed)
            CHECK(compressed_blit_probe(loader, physical, device, queue, pool, texture, readback, memory, flags,
                                        compressed, baseExtent, edgeExtent) == 0);
        if (mipmapped) {
            vkFreeCommandBuffers(device, pool, 1, &clearCmd);
            vkDestroySemaphore(device, timeline, NULL);
            VkImage clone;
            VkDeviceMemory cloneMemory;
            CHECK(vkCreateImage(device, &ti, NULL, &clone) == VK_SUCCESS);
            vkGetImageMemoryRequirements(device, clone, &req);
            for (type = 0; type < mp.memoryTypeCount &&
                           (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & ~0xfu));
                 ++type) {
            }
            CHECK(type < mp.memoryTypeCount);
            ai.allocationSize = req.size;
            ai.memoryTypeIndex = type;
            CHECK(vkAllocateMemory(device, &ai, NULL, &cloneMemory) == VK_SUCCESS);
            CHECK(vkBindImageMemory(device, clone, cloneMemory, 0) == VK_SUCCESS);
            // Unrelated selected cells retain their prior transfer layout
            // and definition even after the uploaded cell is shader-readable.
            CHECK(vkAllocateCommandBuffers(device, &ucai, &uc) == VK_SUCCESS);
            CHECK(vkBeginCommandBuffer(uc, &ub) == VK_SUCCESS);
            ib.subresourceRange = (VkImageSubresourceRange){VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            ib.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            ib.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            ib.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            ib.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            vkCmdPipelineBarrier(uc, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                                 NULL, 1, &ib);
            region = (VkBufferImageCopy){.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                         .imageExtent = {16, 16, 1}};
            vkCmdCopyImageToBuffer(uc, texture, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &region);
            VkImageSubresourceRange other = {VK_IMAGE_ASPECT_COLOR_BIT, 2, 1, 14, 1};
            VkClearColorValue magenta = {.float32 = {1, 0, 1, 1}};
            vkCmdClearColorImage(uc, texture, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &magenta, 1, &other);
            PFN_vkCmdPipelineBarrier2KHR barrier2 =
                (PFN_vkCmdPipelineBarrier2KHR)vkGetDeviceProcAddr(device, "vkCmdPipelineBarrier2KHR");
            CHECK(barrier2);
            VkImageMemoryBarrier2 b2 = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                                        .srcStageMask = VK_PIPELINE_STAGE_2_TRANSFER_BIT,
                                        .srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                        .dstStageMask = VK_PIPELINE_STAGE_2_TRANSFER_BIT,
                                        .dstAccessMask = VK_ACCESS_2_TRANSFER_READ_BIT,
                                        .oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                        .newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .image = texture,
                                        .subresourceRange = other};
            VkDependencyInfo dep = {
                .sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO, .imageMemoryBarrierCount = 1, .pImageMemoryBarriers = &b2};
            barrier2(uc, &dep);
            region = (VkBufferImageCopy){.bufferOffset = 1024,
                                         .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 2, 14, 1},
                                         .imageExtent = {4, 4, 1}};
            vkCmdCopyImageToBuffer(uc, texture, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &region);
            // Real nonzero-mip/layer image copy and nearest blit.
            ib.subresourceRange = tv.subresourceRange;
            ib.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            ib.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            ib.srcAccessMask = VK_ACCESS_SHADER_READ_BIT;
            ib.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            vkCmdPipelineBarrier(uc, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL,
                                 0, NULL, 1, &ib);
            VkImageMemoryBarrier cloneBarrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                                 .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                                 .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                                 .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                                 .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                                 .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                                 .image = clone,
                                                 .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 2, 2, 13, 2}};
            vkCmdPipelineBarrier(uc, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                                 NULL, 1, &cloneBarrier);
            VkImageCopy copyRegion = {.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 3, 15, 1},
                                      .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 3, 14, 1},
                                      .extent = {2, 2, 1}};
            vkCmdCopyImage(uc, texture, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, clone,
                           VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copyRegion);
            VkImageBlit blitRegion = {.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 3, 15, 1},
                                      .srcOffsets = {{0, 0, 0}, {2, 2, 1}},
                                      .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 2, 13, 1},
                                      .dstOffsets = {{0, 0, 0}, {4, 4, 1}}};
            vkCmdBlitImage(uc, texture, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, clone,
                           VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blitRegion, VK_FILTER_NEAREST);
            cloneBarrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            cloneBarrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            cloneBarrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            cloneBarrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            vkCmdPipelineBarrier(uc, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                                 NULL, 1, &cloneBarrier);
            region = (VkBufferImageCopy){.bufferOffset = 1088,
                                         .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 3, 14, 1},
                                         .imageExtent = {2, 2, 1}};
            vkCmdCopyImageToBuffer(uc, clone, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &region);
            region = (VkBufferImageCopy){.bufferOffset = 1104,
                                         .imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 2, 13, 1},
                                         .imageExtent = {4, 4, 1}};
            vkCmdCopyImageToBuffer(uc, clone, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &region);
            ib.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            ib.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            ib.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            ib.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
            vkCmdPipelineBarrier(uc, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, NULL,
                                 0, NULL, 1, &ib);
            CHECK(vkEndCommandBuffer(uc) == VK_SUCCESS);
            CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
            CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
            vkFreeCommandBuffers(device, pool, 1, &uc);
            void* map;
            CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS);
            if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
                VkMappedMemoryRange r = {
                    .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory, .size = VK_WHOLE_SIZE};
                CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
            }
            for (unsigned i = 0; i < 256; i++)
                CHECK(((uint32_t*)map)[i] == 0xffffffffu);
            for (unsigned i = 256; i < 272; i++)
                CHECK(((uint32_t*)map)[i] == 0xffff00ffu);
            for (unsigned i = 0; i < 4; i++)
                CHECK(((uint32_t*)map)[272 + i] == texels[i]);
            for (unsigned i = 0; i < 16; i++)
                CHECK(((uint32_t*)map)[276 + i] == texels[(i / 4 >= 2 ? 2 : 0) + (i % 4 >= 2 ? 1 : 0)]);
            vkUnmapMemory(device, memory);
            vkDestroyImage(device, clone, NULL);
            vkFreeMemory(device, cloneMemory, NULL);
        }
        if (upload)
            vkDestroyBuffer(device, upload, NULL);
        if (uploadMemory)
            vkFreeMemory(device, uploadMemory, NULL);
    }
    if (wideSamples) {
        VkPhysicalDeviceProperties pp;
        vkGetPhysicalDeviceProperties(physical, &pp);
        CHECK(pp.limits.maxPerStageDescriptorSamplers >= 16 && pp.limits.maxPerStageDescriptorSampledImages >= 16);
        CHECK(pp.limits.maxDescriptorSetSamplers >= (wideCombined ? 32 : 16) &&
              pp.limits.maxDescriptorSetSampledImages >= (wideCombined ? 32 : 16));
        for (unsigned i = 0; i < 4; ++i) {
            VkSamplerCreateInfo sci = {.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
                                       .magFilter = VK_FILTER_NEAREST,
                                       .minFilter = VK_FILTER_NEAREST,
                                       .mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST,
                                       .addressModeU = (VkSamplerAddressMode)i,
                                       .addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                       .addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                       .borderColor = VK_BORDER_COLOR_FLOAT_OPAQUE_WHITE};
            CHECK(vkCreateSampler(device, &sci, NULL, &wideSamplers[i]) == VK_SUCCESS);
        }
        if (wideArray) {
            CHECK(pp.limits.maxPerStageDescriptorSamplers >= 48 && pp.limits.maxPerStageDescriptorSampledImages >= 48 &&
                  pp.limits.maxDescriptorSetSamplers >= 96 && pp.limits.maxDescriptorSetSampledImages >= 96);
            for (unsigned set = 0; set < 2; ++set) {
                VkDescriptorSetLayoutBinding binding = {3, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 48,
                                                        set ? VK_SHADER_STAGE_FRAGMENT_BIT : VK_SHADER_STAGE_VERTEX_BIT,
                                                        NULL};
                VkDescriptorSetLayoutCreateInfo li = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                                                      .bindingCount = 1,
                                                      .pBindings = &binding};
                CHECK(vkCreateDescriptorSetLayout(device, &li, NULL, &wideLayouts[set]) == VK_SUCCESS);
            }
            VkDescriptorPoolSize size = {VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 96};
            VkDescriptorPoolCreateInfo dpi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                              .maxSets = 2,
                                              .poolSizeCount = 1,
                                              .pPoolSizes = &size};
            CHECK(vkCreateDescriptorPool(device, &dpi, NULL, &descriptorPool) == VK_SUCCESS);
            VkDescriptorSetAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                              .descriptorPool = descriptorPool,
                                              .descriptorSetCount = 2,
                                              .pSetLayouts = wideLayouts};
            CHECK(vkAllocateDescriptorSets(device, &ai, wideSets) == VK_SUCCESS);
            for (unsigned set = 0; set < 2; ++set) {
                VkDescriptorImageInfo images[48];
                for (unsigned j = 0; j < 48; ++j)
                    images[j] = (VkDescriptorImageInfo){wideSamplers[j / 16], wideViews[set ? 15 - j % 16 : j % 16],
                                                        VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
                VkWriteDescriptorSet write = {.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                              .dstSet = wideSets[set],
                                              .dstBinding = 3,
                                              .descriptorCount = 48,
                                              .descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
                                              .pImageInfo = images};
                vkUpdateDescriptorSets(device, 1, &write, 0, NULL);
            }
            lci.setLayoutCount = 2;
            lci.pSetLayouts = wideLayouts;
        } else {
            for (unsigned set = 0; set < 4; ++set) {
                VkDescriptorSetLayoutBinding bindings[8];
                for (unsigned j = 0; j < 8; ++j)
                    bindings[j] = (VkDescriptorSetLayoutBinding){
                        j,
                        wideCombined ? VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER
                        : j < 4      ? VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE
                                     : VK_DESCRIPTOR_TYPE_SAMPLER,
                        1, wideCombined && set < 2 ? VK_SHADER_STAGE_VERTEX_BIT : VK_SHADER_STAGE_FRAGMENT_BIT, NULL};
                VkDescriptorSetLayoutCreateInfo li = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                                                      .bindingCount = 8,
                                                      .pBindings = bindings};
                CHECK(vkCreateDescriptorSetLayout(device, &li, NULL, &wideLayouts[set]) == VK_SUCCESS);
            }
            VkDescriptorPoolSize sizes[2] = {
                {wideCombined ? VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER : VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
                 wideCombined ? 32 : 16},
                {VK_DESCRIPTOR_TYPE_SAMPLER, 16}};
            VkDescriptorPoolCreateInfo dpi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                              .maxSets = 4,
                                              .poolSizeCount = wideCombined ? 1 : 2,
                                              .pPoolSizes = sizes};
            CHECK(vkCreateDescriptorPool(device, &dpi, NULL, &descriptorPool) == VK_SUCCESS);
            VkDescriptorSetAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                              .descriptorPool = descriptorPool,
                                              .descriptorSetCount = 4,
                                              .pSetLayouts = wideLayouts};
            CHECK(vkAllocateDescriptorSets(device, &ai, wideSets) == VK_SUCCESS);
            for (unsigned set = 0; set < 4; ++set) {
                VkDescriptorImageInfo images[8];
                VkWriteDescriptorSet writes[8];
                for (unsigned j = 0; j < 8; ++j) {
                    unsigned i = wideCombined ? (set % 2) * 8 + j : set * 4 + j % 4;
                    unsigned layer = wideCombined && set < 2 ? i : 15 - i;
                    VkDescriptorType dt = wideCombined ? VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER
                                          : j < 4      ? VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE
                                                       : VK_DESCRIPTOR_TYPE_SAMPLER;
                    images[j] = (VkDescriptorImageInfo){
                        dt == VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE ? VK_NULL_HANDLE : wideSamplers[i % 4],
                        dt == VK_DESCRIPTOR_TYPE_SAMPLER ? VK_NULL_HANDLE : wideViews[layer],
                        dt == VK_DESCRIPTOR_TYPE_SAMPLER ? VK_IMAGE_LAYOUT_UNDEFINED
                                                         : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
                    writes[j] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                                       .dstSet = wideSets[set],
                                                       .dstBinding = j,
                                                       .descriptorCount = 1,
                                                       .descriptorType = dt,
                                                       .pImageInfo = &images[j]};
                }
                vkUpdateDescriptorSets(device, 8, writes, 0, NULL);
            }
            lci.setLayoutCount = 4;
            lci.pSetLayouts = wideLayouts;
        }
    } else if (sampled) {
        VkSamplerCreateInfo sci = {.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
                                   .magFilter = (linear || linearCompressed) ? VK_FILTER_LINEAR : VK_FILTER_NEAREST,
                                   .minFilter = (linear || linearCompressed) ? VK_FILTER_LINEAR : VK_FILTER_NEAREST,
                                   .mipmapMode =
                                       mipLinear ? VK_SAMPLER_MIPMAP_MODE_LINEAR : VK_SAMPLER_MIPMAP_MODE_NEAREST,
                                   .addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                   .addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                   .addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                   .minLod = mipLinear ? 0.5f : 0.0f,
                                   .maxLod = compressedTexture ? 1.0f
                                             : mipImplicit     ? 1.0f
                                             : chain           ? 3.0f
                                                               : 0.0f};
        if (addressSample) {
            sci.addressModeU = sci.addressModeV = (VkSamplerAddressMode)(viewportMode - 40);
            sci.borderColor = VK_BORDER_COLOR_FLOAT_OPAQUE_WHITE;
        }
        CHECK(vkCreateSampler(device, &sci, NULL, &sampler) == VK_SUCCESS);
        VkDeviceSize fragmentOffset = 0;
        if (vertexUniform || wideBuffers) {
            VkPhysicalDeviceProperties pp;
            vkGetPhysicalDeviceProperties(physical, &pp);
            VkDeviceSize alignment =
                graphicsStorage ? pp.limits.minStorageBufferOffsetAlignment : pp.limits.minUniformBufferOffsetAlignment;
            CHECK(alignment && alignment <= 65536);
            if (dynamicArray)
                CHECK(pp.limits.maxDescriptorSetUniformBuffersDynamic >= 8);
            if (wideBuffers) {
                if (wideUniforms)
                    CHECK(pp.limits.maxPerStageDescriptorUniformBuffers >= 36 &&
                          pp.limits.maxDescriptorSetUniformBuffers >= 72);
                if (graphicsStorage)
                    CHECK(pp.limits.maxPerStageDescriptorStorageBuffers >= 3 &&
                          pp.limits.maxDescriptorSetStorageBuffers >= 3);
                if (graphicsDynamicStorage)
                    CHECK(pp.limits.maxDescriptorSetStorageBuffersDynamic >= 3);
                dynamicStep = alignment < 32 ? 32 : (uint32_t)alignment;
            }
            fragmentOffset = uniformShared ? 16 : alignment < vertexBytes ? vertexBytes : alignment;
            if (dynamicUniform)
                dynamicStep = alignment < 32 ? 32 : (uint32_t)alignment;
            VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                                     .size = wideBuffers      ? (wideCount + 2) * dynamicStep
                                             : dynamicUniform ? 5 * dynamicStep + 32
                                                              : fragmentOffset + 16,
                                     .usage = graphicsStorage ? VK_BUFFER_USAGE_STORAGE_BUFFER_BIT
                                                              : VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT};
            CHECK(vkCreateBuffer(device, &bi, NULL, &uniformBuffer) == VK_SUCCESS);
            vkGetBufferMemoryRequirements(device, uniformBuffer, &req);
            for (type = 0; type < mp.memoryTypeCount &&
                           (!(req.memoryTypeBits & (1u << type)) ||
                            !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT));
                 type++) {
            }
            CHECK(type < mp.memoryTypeCount);
            ai.allocationSize = req.size;
            ai.memoryTypeIndex = type;
            CHECK(vkAllocateMemory(device, &ai, NULL, &uniformMemory) == VK_SUCCESS);
            CHECK(vkBindBufferMemory(device, uniformBuffer, uniformMemory, 0) == VK_SUCCESS);
            void* mapped;
            CHECK(vkMapMemory(device, uniformMemory, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS);
            const float transform[4] = {.5f, .5f, .25f, -.125f}, tint[4] = {.5f, .75f, 1, .625f};
            if (wideBuffers) {
                float* values = mapped;
                for (unsigned j = 0; j < (wideCount + 2) * dynamicStep / 4; ++j)
                    values[j] = -99;
                for (unsigned j = 0; j < wideCount; ++j)
                    if (graphicsStorage)
                        graphics_storage_value(j, values + (j + 1) * dynamicStep / 4);
                    else
                        wide_uniform_value(j, values + (j + 1) * dynamicStep / 4);
            } else {
                memcpy(mapped, matrixUniform ? matrixTransform : transform, vertexBytes);
                memcpy((uint8_t*)mapped + fragmentOffset, tint, 16);
            }
            if (dynamicUniform) {
                const float left[4] = {.5f, .5f, dynamicArray ? -.5f : -.375f, dynamicArray ? -.25f : -.125f},
                            right[4] = {.5f, .5f, dynamicArray ? .25f : .375f, dynamicArray ? -.25f : -.125f};
                const float bias[4] = {.125f, .125f, 0, 0};
                if (dynamicArray)
                    memcpy((uint8_t*)mapped + 5 * dynamicStep, bias, 16);
                const float rightTint[4] = {.75f, .5f, .625f, .875f};
                memcpy((uint8_t*)mapped + dynamicStep, left, 16);
                memcpy((uint8_t*)mapped + 3 * dynamicStep, right, 16);
                memcpy((uint8_t*)mapped + (dynamicShared ? dynamicStep + 16 : 2 * dynamicStep), tint, 16);
                memcpy((uint8_t*)mapped + (dynamicShared ? 3 * dynamicStep + 16 : 4 * dynamicStep), rightTint, 16);
            }
            if (!(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
                VkMappedMemoryRange r = {
                    .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = uniformMemory, .size = VK_WHOLE_SIZE};
                CHECK(vkFlushMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
            }
            vkUnmapMemory(device, uniformMemory);
        }
        VkDescriptorSetLayoutBinding bindings[4] = {
            {.binding = 3,
             .descriptorType = separate ? VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE : VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
             .descriptorCount = 1,
             .stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT | (vertexSample ? VK_SHADER_STAGE_VERTEX_BIT : 0)},
            {.binding = 7,
             .descriptorType = VK_DESCRIPTOR_TYPE_SAMPLER,
             .descriptorCount = 1,
             .stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT | (vertexArraySeparate ? VK_SHADER_STAGE_VERTEX_BIT : 0)}};
        unsigned bindingCount = separate ? 2 : 1;
        VkDescriptorType uniformType =
            dynamicUniform ? VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC : VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
        if (dynamicArray)
            bindings[bindingCount++] =
                (VkDescriptorSetLayoutBinding){2, uniformType, 5, VK_SHADER_STAGE_VERTEX_BIT, NULL};
        if (vertexUniform) {
            bindings[bindingCount++] = (VkDescriptorSetLayoutBinding){
                0, uniformType, dynamicArray ? 2u : 1u,
                VK_SHADER_STAGE_VERTEX_BIT | (uniformShared ? VK_SHADER_STAGE_FRAGMENT_BIT : 0), NULL};
            if (!uniformShared && !dynamicArray)
                bindings[bindingCount++] = (VkDescriptorSetLayoutBinding){1, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1,
                                                                          VK_SHADER_STAGE_FRAGMENT_BIT, NULL};
        }
        if (wideUniforms) {
            bindings[bindingCount++] = (VkDescriptorSetLayoutBinding){0, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 36,
                                                                      VK_SHADER_STAGE_VERTEX_BIT, NULL};
            bindings[bindingCount++] = (VkDescriptorSetLayoutBinding){1, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 36,
                                                                      VK_SHADER_STAGE_FRAGMENT_BIT, NULL};
        }
        if (graphicsStorage) {
            bindings[bindingCount++] = (VkDescriptorSetLayoutBinding){
                0, graphicsStorageType, 2, VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, NULL};
            bindings[bindingCount++] =
                (VkDescriptorSetLayoutBinding){1, graphicsStorageType, 1, VK_SHADER_STAGE_FRAGMENT_BIT, NULL};
        }
        VkDescriptorSetLayoutCreateInfo di = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                                              .bindingCount = bindingCount,
                                              .pBindings = bindings};
        CHECK(vkCreateDescriptorSetLayout(device, &di, NULL, &setLayout) == VK_SUCCESS);
        if (dynamicArray) {
            VkDescriptorSetLayoutBinding extra = {1, uniformType, 1, VK_SHADER_STAGE_FRAGMENT_BIT, NULL};
            di.bindingCount = 1;
            di.pBindings = &extra;
            CHECK(vkCreateDescriptorSetLayout(device, &di, NULL, &extraSetLayout) == VK_SUCCESS);
        }
        VkDescriptorPoolSize sizes[3] = {{bindings[0].descriptorType, 1}, {bindings[1].descriptorType, 1}};
        unsigned sizeCount = separate ? 2 : 1;
        if (graphicsStorage)
            sizes[sizeCount++] = (VkDescriptorPoolSize){graphicsStorageType, 3};
        if (wideUniforms)
            sizes[sizeCount++] = (VkDescriptorPoolSize){VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 72};
        if (vertexUniform)
            sizes[sizeCount++] = (VkDescriptorPoolSize){uniformType, dynamicArray ? 8u : uniformShared ? 1u : 2u};
        VkDescriptorPoolCreateInfo dpi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                          .maxSets = dynamicArray ? 2u : 1u,
                                          .poolSizeCount = sizeCount,
                                          .pPoolSizes = sizes};
        CHECK(vkCreateDescriptorPool(device, &dpi, NULL, &descriptorPool) == VK_SUCCESS);
        VkDescriptorSetAllocateInfo dai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                           .descriptorPool = descriptorPool,
                                           .descriptorSetCount = 1,
                                           .pSetLayouts = &setLayout};
        CHECK(vkAllocateDescriptorSets(device, &dai, &descriptorSet) == VK_SUCCESS);
        if (dynamicArray) {
            dai.pSetLayouts = &extraSetLayout;
            CHECK(vkAllocateDescriptorSets(device, &dai, &extraSet) == VK_SUCCESS);
        }
        VkDescriptorImageInfo images[2] = {
            {separate ? VK_NULL_HANDLE : sampler, textureView, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL},
            {sampler, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED}};
        VkWriteDescriptorSet writes[5] = {{.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                           .dstSet = descriptorSet,
                                           .dstBinding = 3,
                                           .descriptorCount = 1,
                                           .descriptorType = bindings[0].descriptorType,
                                           .pImageInfo = &images[0]},
                                          {.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                           .dstSet = descriptorSet,
                                           .dstBinding = 7,
                                           .descriptorCount = 1,
                                           .descriptorType = bindings[1].descriptorType,
                                           .pImageInfo = &images[1]}};
        unsigned writeCount = separate ? 2 : 1;
        VkDescriptorBufferInfo uniforms[2] = {{uniformBuffer, 0, uniformShared ? 32u : vertexBytes},
                                              {uniformBuffer, dynamicArray ? dynamicStep : fragmentOffset, 16}};
        VkDescriptorBufferInfo dummy[5], extraUniform = {uniformBuffer, 2 * dynamicStep, 16};
        for (unsigned i = 0; i < 5; ++i)
            dummy[i] = (VkDescriptorBufferInfo){uniformBuffer, 0, 16};
        if (vertexUniform) {
            writes[writeCount++] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                                          .dstSet = descriptorSet,
                                                          .dstBinding = 0,
                                                          .descriptorCount = dynamicArray ? 2u : 1u,
                                                          .descriptorType = uniformType,
                                                          .pBufferInfo = &uniforms[0]};
            if (!uniformShared && !dynamicArray)
                writes[writeCount++] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                                              .dstSet = descriptorSet,
                                                              .dstBinding = 1,
                                                              .descriptorCount = 1,
                                                              .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                                              .pBufferInfo = &uniforms[1]};
        }
        if (dynamicArray) {
            writes[writeCount++] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                                          .dstSet = descriptorSet,
                                                          .dstBinding = 2,
                                                          .descriptorCount = 5,
                                                          .descriptorType = uniformType,
                                                          .pBufferInfo = dummy};
            writes[writeCount++] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                                          .dstSet = extraSet,
                                                          .dstBinding = 1,
                                                          .descriptorCount = 1,
                                                          .descriptorType = uniformType,
                                                          .pBufferInfo = &extraUniform};
        }
        VkDescriptorBufferInfo wideInfos[72];
        if (wideUniforms) {
            for (unsigned i = 0; i < 72; ++i)
                wideInfos[i] = (VkDescriptorBufferInfo){uniformBuffer, (i + 1) * dynamicStep, 16};
            for (unsigned i = 0; i < 2; ++i)
                writes[writeCount++] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                                              .dstSet = descriptorSet,
                                                              .dstBinding = i,
                                                              .descriptorCount = 36,
                                                              .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                                              .pBufferInfo = &wideInfos[i * 36]};
        }
        if (graphicsStorage) {
            for (unsigned i = 0; i < 3; ++i)
                wideInfos[i] =
                    (VkDescriptorBufferInfo){uniformBuffer, graphicsDynamicStorage ? 0 : (i + 1) * dynamicStep, 16};
            writes[writeCount++] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                                          .dstSet = descriptorSet,
                                                          .dstBinding = 0,
                                                          .descriptorCount = 2,
                                                          .descriptorType = graphicsStorageType,
                                                          .pBufferInfo = &wideInfos[0]};
            writes[writeCount++] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                                          .dstSet = descriptorSet,
                                                          .dstBinding = 1,
                                                          .descriptorCount = 1,
                                                          .descriptorType = graphicsStorageType,
                                                          .pBufferInfo = &wideInfos[2]};
        }
        vkUpdateDescriptorSets(device, writeCount, writes, 0, NULL);
        dynamicLayouts[0] = setLayout;
        dynamicLayouts[1] = extraSetLayout;
        lci.setLayoutCount = dynamicArray ? 2 : 1;
        lci.pSetLayouts = dynamicLayouts;
    }

    if (relaxed) {
        VkBufferCreateInfo bi = {
            .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = 16, .usage = VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT};
        CHECK(vkCreateBuffer(device, &bi, NULL, &uniformBuffer) == VK_SUCCESS);
        vkGetBufferMemoryRequirements(device, uniformBuffer, &req);
        type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) ||
                !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
            type++;
        CHECK(type < mp.memoryTypeCount);
        ai.allocationSize = req.size;
        ai.memoryTypeIndex = type;
        CHECK(vkAllocateMemory(device, &ai, NULL, &uniformMemory) == VK_SUCCESS);
        CHECK(vkBindBufferMemory(device, uniformBuffer, uniformMemory, 0) == VK_SUCCESS);
        void* mapped;
        CHECK(vkMapMemory(device, uniformMemory, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS);
        const float color[4] = {99, 1, 0, 0}; // vec3 begins at byte 4
        memcpy(mapped, color, sizeof(color));
        if (!(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = uniformMemory, .size = VK_WHOLE_SIZE};
            CHECK(vkFlushMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
        vkUnmapMemory(device, uniformMemory);
        VkDescriptorSetLayoutBinding binding = {.binding = 0,
                                                .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                                .descriptorCount = 1,
                                                .stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT};
        VkDescriptorSetLayoutCreateInfo di = {
            .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &binding};
        CHECK(vkCreateDescriptorSetLayout(device, &di, NULL, &setLayout) == VK_SUCCESS);
        VkDescriptorPoolSize ps = {VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1};
        VkDescriptorPoolCreateInfo dpi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                          .maxSets = 1,
                                          .poolSizeCount = 1,
                                          .pPoolSizes = &ps};
        CHECK(vkCreateDescriptorPool(device, &dpi, NULL, &descriptorPool) == VK_SUCCESS);
        VkDescriptorSetAllocateInfo dai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                           .descriptorPool = descriptorPool,
                                           .descriptorSetCount = 1,
                                           .pSetLayouts = &setLayout};
        CHECK(vkAllocateDescriptorSets(device, &dai, &descriptorSet) == VK_SUCCESS);
        VkDescriptorBufferInfo dbi = {uniformBuffer, 0, 16};
        VkWriteDescriptorSet write = {.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                      .dstSet = descriptorSet,
                                      .dstBinding = 0,
                                      .descriptorCount = 1,
                                      .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                      .pBufferInfo = &dbi};
        vkUpdateDescriptorSets(device, 1, &write, 0, NULL);
        lci.setLayoutCount = 1;
        lci.pSetLayouts = &setLayout;
        lci.pushConstantRangeCount = 1;
        lci.pPushConstantRanges = &pushRange;
    }
    VkPushConstantRange vertexPushRanges[2] = {
        {VK_SHADER_STAGE_VERTEX_BIT, matrixPush ? 16u : 0u, matrixPush ? 64u : 16u},
        {VK_SHADER_STAGE_FRAGMENT_BIT,
         matrixPush    ? 80u
         : pushOverlap ? 0u
                       : 32u,
         pushOverlap ? 32u : 16u}};
    if (vertexPush) {
        lci.pushConstantRangeCount = 2;
        lci.pPushConstantRanges = vertexPushRanges;
    }
    VkPipelineLayout layout = 0;
#ifdef PODISH_VK_DIRECT_PROMOTED
    if (vertexPush) {
        uint32_t oldStages = vertexPushRanges[1].stageFlags;
        vertexPushRanges[1].stageFlags = VK_SHADER_STAGE_VERTEX_BIT;
        CHECK(vkCreatePipelineLayout(device, &lci, NULL, &layout) != VK_SUCCESS && !layout);
        vertexPushRanges[1].stageFlags = oldStages;
    }
#endif
    CHECK(vkCreatePipelineLayout(device, &lci, NULL, &layout) == VK_SUCCESS);
    VkPipelineVertexInputStateCreateInfo vsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkBuffer meshBuffers[16] = {0}, meshIndex = VK_NULL_HANDLE;
    VkDeviceMemory meshMemory[16] = {0}, meshIndexMemory = VK_NULL_HANDLE;
    VkDeviceSize meshOffsets[16] = {16, 24, 32, 40}, meshIndexOffset = 8;
    void* meshMaps[16] = {0};
    VkVertexInputBindingDescription meshBindings[16] = {{0, 32, VK_VERTEX_INPUT_RATE_VERTEX},
                                                        {1, 32, VK_VERTEX_INPUT_RATE_VERTEX},
                                                        {2, 32, VK_VERTEX_INPUT_RATE_VERTEX},
                                                        {3, 32, VK_VERTEX_INPUT_RATE_VERTEX}};
    VkVertexInputAttributeDescription meshAttrs[16] = {{0, 0, VK_FORMAT_R32G32_SFLOAT, 4},
                                                       {1, 1, VK_FORMAT_R32G32B32_SFLOAT, 8},
                                                       {2, 2, VK_FORMAT_R32G32B32A32_SFLOAT, 4},
                                                       {3, 3, VK_FORMAT_R32G32_SFLOAT, 12}};
    if (mesh) {
        // Unordered/sparse binding descriptions and interleaved attributes
        // for indexed mode, four distinct buffers for non-indexed.
        unsigned bindingCount = meshIndexed || instanced || triangleTopology || interpolation ? 2 : 4;
        if (meshIndexed || triangleTopology || interpolation) {
            meshBindings[0] = (VkVertexInputBindingDescription){2, 40, VK_VERTEX_INPUT_RATE_VERTEX};
            meshBindings[1] = (VkVertexInputBindingDescription){0, 32, VK_VERTEX_INPUT_RATE_VERTEX};
            meshAttrs[1].binding = 0;
            meshAttrs[1].offset = 16;
            meshAttrs[3].binding = 2;
            meshAttrs[3].offset = 24;
        }
        unsigned attrCount = varying && !packed ? 3 : 4;
        if (varying) {
            meshAttrs[1] = (VkVertexInputAttributeDescription){1, 0, VK_FORMAT_R32G32_SFLOAT, 16};
            meshAttrs[2] = (VkVertexInputAttributeDescription){2, 2, VK_FORMAT_R32G32B32_SFLOAT, 4};
        }
        if (packed) {
            // Mixed float/16-bit UV stream, byte-aligned normalized 8-bit
            // color/normal stream. Its stride and binding offset are odd.
            meshBindings[0].stride = 11;
            meshOffsets[2] = 3;
            meshAttrs[1] = (VkVertexInputAttributeDescription){1, 0, VK_FORMAT_R16G16_UNORM, 14};
            meshAttrs[2] = (VkVertexInputAttributeDescription){2, 2, VK_FORMAT_R8G8B8A8_UNORM, 1};
            meshAttrs[3] = (VkVertexInputAttributeDescription){3, 2, VK_FORMAT_R8G8B8A8_SNORM, 6};
        }
        if (instanced) {
            meshBindings[0] = (VkVertexInputBindingDescription){2, 16, VK_VERTEX_INPUT_RATE_INSTANCE};
            meshBindings[1] = (VkVertexInputBindingDescription){0, 32, VK_VERTEX_INPUT_RATE_VERTEX};
            meshAttrs[1] = (VkVertexInputAttributeDescription){1, 2, VK_FORMAT_R32G32_SFLOAT, 0};
            meshAttrs[2] = (VkVertexInputAttributeDescription){2, 2, VK_FORMAT_R8G8B8A8_UNORM, 8};
        }
        if (interpolation) {
            attrCount = 2;
            meshAttrs[0] = (VkVertexInputAttributeDescription){0, 0, VK_FORMAT_R32G32B32A32_SFLOAT, 4};
            meshAttrs[1] = (VkVertexInputAttributeDescription){1, 2, VK_FORMAT_R32G32B32_SFLOAT, 4};
        }
        if (smallPrimitive) {
            bindingCount = 1;
            attrCount = 1;
            meshBindings[0] = (VkVertexInputBindingDescription){0, 32, VK_VERTEX_INPUT_RATE_VERTEX};
            meshAttrs[0] = (VkVertexInputAttributeDescription){0, 0, VK_FORMAT_R32G32_SFLOAT, 4};
        }
        if (wideMesh) {
            bindingCount = attrCount = wideVertex ? 16 : 2;
            VkPhysicalDeviceProperties props;
            vkGetPhysicalDeviceProperties(physical, &props);
            CHECK(props.limits.maxVertexInputAttributes >= 16 && props.limits.maxVertexInputBindings >= 16);
            if (wideVaryings)
                CHECK(props.limits.maxVertexOutputComponents >= 64 && props.limits.maxFragmentInputComponents >= 64);
            if (wideStride)
                CHECK(props.limits.maxVertexInputAttributeOffset >= 2047 &&
                      props.limits.maxVertexInputBindingStride >= 2048);
            for (unsigned i = 0; i < attrCount; i++) {
                unsigned binding = sparseVertex && i == 1 ? 15 : i;
                meshBindings[i] = (VkVertexInputBindingDescription){binding, 32, VK_VERTEX_INPUT_RATE_VERTEX};
                meshAttrs[i] = (VkVertexInputAttributeDescription){binding, binding,
                                                                   i == 0 || ((wideVertex || uvStreams) && i == 1)
                                                                       ? VK_FORMAT_R32G32_SFLOAT
                                                                       : VK_FORMAT_R32G32B32A32_SFLOAT,
                                                                   4};
                meshOffsets[binding] = 16;
                if (wideStride) {
                    meshBindings[i].stride = 2048;
                    meshAttrs[i].offset = i == 0 ? 2040 : 2047;
                    if (i != 0)
                        meshAttrs[i].format = VK_FORMAT_R8_UNORM;
                }
            }
        }
        for (unsigned i = 0; i < attrCount; i++) {
            VkFormatProperties fp;
            vkGetPhysicalDeviceFormatProperties(physical, meshAttrs[i].format, &fp);
            CHECK(fp.bufferFeatures & VK_FORMAT_FEATURE_VERTEX_BUFFER_BIT);
        }
        unsigned streamCount = multiDraw ? bindingCount * 2 : bindingCount;
        for (unsigned i = 0; i < streamCount + (meshIndexed ? 1u : 0u); i++) {
            int index = i == streamCount;
            unsigned binding = index ? 0 : meshBindings[i % bindingCount].binding + i / bindingCount;
            VkBuffer* buffer = index ? &meshIndex : &meshBuffers[binding];
            VkDeviceMemory* allocation = index ? &meshIndexMemory : &meshMemory[binding];
            VkDeviceSize streamBytes = wideStride && !index                             ? 16 + 6 * 2048
                                       : drawCount == 4 || (restart && !smallPrimitive) ? 512
                                                                                        : 256;
            VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                                     .size = streamBytes,
                                     // Each wide-stride allocation includes exactly six elements.
                                     .usage =
                                         index ? VK_BUFFER_USAGE_INDEX_BUFFER_BIT : VK_BUFFER_USAGE_VERTEX_BUFFER_BIT};
            CHECK(vkCreateBuffer(device, &bi, NULL, buffer) == VK_SUCCESS);
            VkMemoryRequirements mr;
            vkGetBufferMemoryRequirements(device, *buffer, &mr);
            uint32_t mt = 0;
            while (mt < mp.memoryTypeCount &&
                   (!(mr.memoryTypeBits & (1u << mt)) || (mp.memoryTypes[mt].propertyFlags & 6) != 6))
                mt++;
            CHECK(mt < mp.memoryTypeCount && mr.size <= 65536);
            VkMemoryAllocateInfo ma = {
                .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = mr.size, .memoryTypeIndex = mt};
            CHECK(vkAllocateMemory(device, &ma, NULL, allocation) == VK_SUCCESS);
            CHECK(vkBindBufferMemory(device, *buffer, *allocation, 0) == VK_SUCCESS);
            void* data;
            CHECK(vkMapMemory(device, *allocation, 0, VK_WHOLE_SIZE, 0, &data) == VK_SUCCESS);
            memset(data, 0, streamBytes);
            if (index) {
                uint16_t* ix = (uint16_t*)((uint8_t*)data + meshIndexOffset);
                ix[1] = 5;
                ix[2] = 3;
                ix[3] = 4;
                if (varying) {
                    // Four vertices occupy slots 2..5, indexed in six-element
                    // triangle list using a negative base vertex.
                    ix[1] = 3;
                    ix[2] = 4;
                    ix[3] = 5;
                    ix[4] = 5;
                    ix[5] = 4;
                    ix[6] = 6;
                    if (fan) {
                        ix[1] = 3;
                        ix[2] = 4;
                        ix[3] = 6;
                        ix[4] = 5;
                    }
                    if (multiDraw && !sharedIndices) {
                        uint16_t* other = (uint16_t*)((uint8_t*)data + 24);
                        other[1] = 2;
                        other[2] = 3;
                        other[3] = 4;
                        other[4] = 4;
                        other[5] = 3;
                        other[6] = 5;
                    }
                }
                if (restart) {
                    uint32_t marker = restartFan ? UINT32_MAX : UINT16_MAX;
                    // Leading/repeated/trailing markers and a single-vertex
                    // incomplete segment are legitimate assembly boundaries.
                    uint32_t raw[14] = {marker, 3, 4, 5, 6, marker, 3, marker, marker, 7, 8, 9, 10, marker};
                    if (restartFan) {
                        raw[3] = 6;
                        raw[4] = 5;
                        raw[11] = 10;
                        raw[12] = 9;
                    }
                    if (restartLine) {
                        raw[0] = marker;
                        raw[1] = 3;
                        raw[2] = 4;
                        raw[3] = marker;
                        raw[4] = 5;
                        raw[5] = 6;
                        raw[6] = marker;
                    }
                    if (restartEmpty)
                        for (unsigned j = 0; j < restartCount; j++)
                            raw[j] = marker;
                    for (unsigned j = 0; j < restartCount; j++) {
                        if (restartFan)
                            ((uint32_t*)((uint8_t*)data + meshIndexOffset))[1 + j] = raw[j];
                        else
                            ix[1 + j] = (uint16_t)raw[j];
                    }
                }
            } else
                meshMaps[binding] = data;
        }
        const float quad[4][2] = {{-.75f, -.75f}, {.75f, -.75f}, {-.75f, .75f}, {.75f, .75f}};
        const float uv[4][2] = {{1, 0}, {0, 0}, {1, 1}, {0, 1}};
        const float colors[4][3] = {{0, 0, .25f}, {1, 0, .25f}, {0, 1, .25f}, {1, 1, .25f}};
        const float coords[3][2] = {{-.75f, -.75f}, {.75f, -.75f}, {0, .75f}};
        const float shift[3] = {.125f, .25f, .25f}, transform[4] = {-.25f, -.125f, -.25f, 1},
                    extra[2] = {.125f, -.125f};
        const uint16_t normalizedUV[2] = {32768, 16384};
        const uint8_t normalizedColor[4] = {64, 128, 192, 224};
        const int8_t normalizedNormal[4] = {-64, 127, 127, 127};
        if (interpolation) {
            // Unequal positive clip W; projected geometry is the usual
            // 288-pixel triangle, but perspective and affine values differ.
            const float clip[3][4] = {{-.75f, -.75f, 0, 1}, {1.5f, -1.5f, 0, 2}, {0, 3, 0, 4}};
            const float attrs[3][3] = {{.25f, 0, 0}, {.75f, 1, 1}, {1, 0, 0}};
            for (unsigned i = 0; i < 3; i++) {
                memcpy((uint8_t*)meshMaps[0] + meshOffsets[0] + (2 + i) * 32 + 4, clip[i], 16);
                memcpy((uint8_t*)meshMaps[2] + meshOffsets[2] + (2 + i) * 40 + 4, attrs[i], 12);
            }
        } else if (smallPrimitive) {
            const float linePixels[4][2] = {{4.5f, 8.5f}, {27.5f, 8.5f}, {4.5f, 23.5f}, {27.5f, 23.5f}};
            const float stripPixels[3][2] = {{8.5f, 8.5f}, {23.5f, 8.5f}, {23.5f, 23.5f}};
            const float pointPixels[4][2] = {{5.5f, 5.5f}, {26.5f, 5.5f}, {5.5f, 26.5f}, {26.5f, 26.5f}};
            for (unsigned i = 0; i < (lineStrip && !restartLine ? 3u : 4u); i++) {
                const float* xy = lineStrip && !restartLine ? stripPixels[i] : point ? pointPixels[i] : linePixels[i];
                float pos[2] = {xy[0] / 16 - 1, xy[1] / 16 - 1};
                memcpy((uint8_t*)meshMaps[0] + meshOffsets[0] + (2 + i) * 32 + 4, pos, 8);
            }
        } else if (restart) {
            // Two disjoint quads from the same vertex buffer. Native restart
            // must prevent any triangle from bridging the central gap.
            for (unsigned q = 0; q < 2; q++)
                for (unsigned i = 0; i < 4; i++) {
                    unsigned slot = 2 + q * 4 + i;
                    float pos[2] = {quad[i][0] / 3 + (q ? .5f : -.5f), quad[i][1]};
                    const float restartUV[2] = {q ? 1 : 0, q ? 1 : 0};
                    const float restartColor[3] = {q ? 0 : .25f, q ? .75f : 0, .25f};
                    memcpy((uint8_t*)meshMaps[0] + meshOffsets[0] + slot * 32 + 4, pos, 8);
                    memcpy((uint8_t*)meshMaps[0] + meshOffsets[0] + slot * 32 + 16, restartUV, 8);
                    memcpy((uint8_t*)meshMaps[2] + meshOffsets[2] + slot * 40 + 4, restartColor, 12);
                }
        } else if (wideMesh) {
            for (unsigned i = 0; i < 4; i++) {
                float u = i & 1, v = i >> 1;
                float uv[2] = {u, v};
                memcpy((uint8_t*)meshMaps[0] + meshOffsets[0] + (2 + i) * meshBindings[0].stride + meshAttrs[0].offset,
                       quad[i], 8);
                if (wideStride) {
                    uint8_t a = 32 + 64 * (i & 1) + 32 * (i >> 1);
                    *((uint8_t*)meshMaps[15] + meshOffsets[15] + (2 + i) * 2048 + 2047) = a;
                    continue;
                }
                for (unsigned j = 1; j < attrCount; j++) {
                    unsigned binding = meshAttrs[j].binding;
                    float a[4] = {(binding + 1) / 256.0f + u / 32, (16 - binding) / 256.0f + v / 16,
                                  (binding % 5 + 1) / 128.0f, (binding % 7 + 1) / 128.0f};
                    memcpy((uint8_t*)meshMaps[binding] + meshOffsets[binding] + (2 + i) * 32 + 4,
                           (wideVertex || uvStreams) && j == 1 ? uv : a, (wideVertex || uvStreams) && j == 1 ? 8 : 16);
                }
            }
        } else if (instanced) {
            // Per-vertex stream uses slots 2..5 (indexed) or 2..7
            // (non-indexed); instance records use slots 2..4.
            const float base[4][2] = {{-.25f, -.5f}, {.25f, -.5f}, {-.25f, .5f}, {.25f, .5f}};
            const unsigned order[6] = {0, 1, 2, 2, 1, 3};
            for (unsigned i = 0; i < (meshIndexed ? 4u : 6u); i++) {
                const float* pos = base[meshIndexed ? i : order[i]];
                memcpy((uint8_t*)meshMaps[0] + meshOffsets[0] + (2 + i) * 32 + 4, pos, 8);
            }
            const float translations[3][2] = {{-.625f, 0}, {0, 0}, {.625f, 0}};
            const uint8_t instanceColors[3][4] = {{255, 0, 0, 255}, {0, 255, 0, 255}, {255, 0, 255, 255}};
            for (unsigned i = 0; i < 3; i++) {
                uint8_t* dst = (uint8_t*)meshMaps[2] + meshOffsets[2] + (2 + i) * 16;
                memcpy(dst, translations[i], 8);
                memcpy(dst + 8, instanceColors[i], 4);
            }
        } else
            for (unsigned draw = 0; draw < drawCount; draw++)
                for (unsigned i = 0; i < (varying ? 4u : 3u); i++) {
                    unsigned slot = 2 + (meshIndexed && !varying ? (i + 2) % 3 : i);
                    float halfPosition[2] = {quad[i][0] * .5f + (draw & 1 ? .375f : -.375f),
                                             drawCount == 4 ? quad[i][1] * .5f + (draw >= 2 ? .375f : -.375f)
                                                            : quad[i][1]};
                    const float drawUV[2] = {draw & 1 ? 1 : 0, draw & 1 ? 1 : 0};
                    const float drawColor[3] = {draw & 1 ? 0 : .25f, draw & 1 ? .75f : 0, draw >= 2 ? .5f : .25f};
                    const void* src[4] = {multiDraw ? halfPosition
                                          : varying ? quad[i]
                                                    : coords[i],
                                          multiDraw ? drawUV
                                          : varying ? uv[i]
                                                    : shift,
                                          multiDraw ? drawColor
                                          : varying ? colors[i]
                                                    : transform,
                                          extra};
                    unsigned bytes[4] = {8, varying ? 8u : 12u, varying ? 12u : 16u, 8};
                    if (packed) {
                        src[1] = normalizedUV;
                        src[2] = normalizedColor;
                        src[3] = normalizedNormal;
                        bytes[1] = bytes[2] = bytes[3] = 4;
                    }
                    for (unsigned j = 0; j < attrCount; j++) {
                        unsigned binding = meshAttrs[j].binding, stride = 0;
                        for (unsigned k = 0; k < bindingCount; k++)
                            if (meshBindings[k].binding == binding)
                                stride = meshBindings[k].stride;
                        CHECK(stride);
                        unsigned stream = binding + (draw & 1);
                        memcpy((uint8_t*)meshMaps[stream] + meshOffsets[stream] + (draw / 2) * 256 + slot * stride +
                                   meshAttrs[j].offset,
                               src[j], bytes[j]);
                    }
                }
        vsi.vertexBindingDescriptionCount = bindingCount;
        vsi.pVertexBindingDescriptions = meshBindings;
        vsi.vertexAttributeDescriptionCount = attrCount;
        vsi.pVertexAttributeDescriptions = meshAttrs;
    }
    VkPipelineInputAssemblyStateCreateInfo asi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                  .topology = strip ? VK_PRIMITIVE_TOPOLOGY_TRIANGLE_STRIP
                                                              : fan ? VK_PRIMITIVE_TOPOLOGY_TRIANGLE_FAN
                                                                    : VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    asi.primitiveRestartEnable = restart ? VK_TRUE : VK_FALSE;
    if (smallPrimitive)
        asi.topology = point       ? VK_PRIMITIVE_TOPOLOGY_POINT_LIST
                       : lineStrip ? VK_PRIMITIVE_TOPOLOGY_LINE_STRIP
                                   : VK_PRIMITIVE_TOPOLOGY_LINE_LIST;
    VkViewport viewport = {.width = side, .height = side, .maxDepth = 1};
    if (negativeViewport) {
        viewport.y = side;
        viewport.height = -(float)side;
    }
    VkRect2D scissor = {.extent = {side, side}};
    VkPipelineViewportStateCreateInfo vpi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                             .viewportCount = 1,
                                             .pViewports = &viewport,
                                             .scissorCount = 1,
                                             .pScissors = &scissor};
    VkDynamicState viewportState = VK_DYNAMIC_STATE_VIEWPORT;
    VkPipelineDynamicStateCreateInfo dynamic = {.sType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO,
                                                .dynamicStateCount = 1,
                                                .pDynamicStates = &viewportState};
    if (viewportMode == 2)
        vpi.pViewports = NULL;
    VkPipelineRasterizationStateCreateInfo rsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                                                  .lineWidth = 1};
    VkPipelineMultisampleStateCreateInfo msi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                                .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
    VkPipelineColorBlendAttachmentState cba = {.colorWriteMask = 15};
    VkPipelineColorBlendStateCreateInfo cbi = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, .attachmentCount = 1, .pAttachments = &cba};
    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .pName = "main"},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .pName = "main"}};
    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = varying ? sizeof(varying_mesh_vert)
                                               : mesh  ? sizeof(multi_vertex_vert)
                                                       : sizeof(triangle_vert),
                                   .pCode = varying ? varying_mesh_vert
                                            : mesh  ? multi_vertex_vert
                                                    : triangle_vert};
    if (wideMesh) {
        sm.pCode = wideVertex ? wide_vertex_vert : wideStride ? wide_stride_vert : sparse_vertex_vert;
        sm.codeSize = wideVertex   ? sizeof(wide_vertex_vert)
                      : wideStride ? sizeof(wide_stride_vert)
                                   : sizeof(sparse_vertex_vert);
    }
    if (packed) {
        sm.codeSize = sizeof(packed_mesh_vert);
        sm.pCode = packed_mesh_vert;
    }
    if (instanced) {
        sm.pCode = instanced_mesh_vert;
        sm.codeSize = sizeof(instanced_mesh_vert);
    }
    if (smallPrimitive) {
        sm.pCode = point ? primitive_point_vert : primitive_line_vert;
        sm.codeSize = point ? sizeof(primitive_point_vert) : sizeof(primitive_line_vert);
    }
    if (interpolation) {
        sm.pCode = decoratedProducer ? interpolation_decorated_vert : interpolation_plain_vert;
        sm.codeSize = decoratedProducer ? sizeof(interpolation_decorated_vert) : sizeof(interpolation_plain_vert);
    }
    if (vertexUniform) {
        sm.codeSize = matrixUniform ? sizeof(vertex_matrix_uniform_vert) : sizeof(vertex_uniform_vert);
        sm.pCode = matrixUniform ? vertex_matrix_uniform_vert : vertex_uniform_vert;
    }
    if (dynamicArray) {
        sm.pCode = vertex_dynamic_array_vert;
        sm.codeSize = sizeof(vertex_dynamic_array_vert);
    }
    if (vertexPush) {
        sm.codeSize = matrixPush ? sizeof(vertex_matrix_push_vert) : sizeof(vertex_push_vert);
        sm.pCode = matrixPush ? vertex_matrix_push_vert : vertex_push_vert;
    }
#ifdef PODISH_VK_DIRECT_PROMOTED
    if (matrixUniform) {
        VkShaderModuleCreateInfo unsupported = sm;
        unsupported.pCode = vertex_matrix_row_major_vert;
        unsupported.codeSize = sizeof(vertex_matrix_row_major_vert);
        VkShaderModule rejected = VK_NULL_HANDLE;
        CHECK(vkCreateShaderModule(device, &unsupported, NULL, &rejected) != VK_SUCCESS && !rejected);
    }
#endif
    if (vertexSample) {
        sm.pCode = vertexArraySeparate ? vertex_array_separate_vert : vertex_texture_lod_vert;
        sm.codeSize = vertexArraySeparate ? sizeof(vertex_array_separate_vert) : sizeof(vertex_texture_lod_vert);
    }
    if (graphicsStorage) {
        sm.pCode = graphics_storage_read_vert;
        sm.codeSize = sizeof(graphics_storage_read_vert);
    }
    if (wideUniforms) {
        sm.pCode = descriptor_uniform_graphics_vert;
        sm.codeSize = sizeof(descriptor_uniform_graphics_vert);
    }
    if (wideVaryings) {
        sm.pCode = wide_varyings_vert;
        sm.codeSize = sizeof(wide_varyings_vert);
    }
    if (wideSamples) {
        sm.pCode = wideArray      ? descriptor_combined_array_vert
                   : wideCombined ? descriptor_combined_minima_vert
                                  : descriptor_separate_minima_vert;
        sm.codeSize = wideArray      ? sizeof(descriptor_combined_array_vert)
                      : wideCombined ? sizeof(descriptor_combined_minima_vert)
                                     : sizeof(descriptor_separate_minima_vert);
    }
    CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[0].module) == VK_SUCCESS);
    sm.codeSize = relaxed ? sizeof(relaxed_frag) : sizeof(triangle_frag);
    sm.pCode = relaxed ? relaxed_frag : triangle_frag;
    if (sampled) {
        sm.codeSize = separate ? sizeof(sample_separate_frag) : sizeof(sample_combined_frag);
        sm.pCode = separate ? sample_separate_frag : sample_combined_frag;
    }
    if (chain) {
        sm.codeSize = mipDynamic    ? sizeof(mip_dynamic_frag)
                      : mipGrad     ? sizeof(mip_grad_frag)
                      : mipLinear   ? sizeof(mip_linear_frag)
                      : mipImplicit ? sizeof(mip_implicit_frag)
                                    : sizeof(mip_nearest_frag);
        sm.pCode = mipDynamic    ? mip_dynamic_frag
                   : mipGrad     ? mip_grad_frag
                   : mipLinear   ? mip_linear_frag
                   : mipImplicit ? mip_implicit_frag
                                 : mip_nearest_frag;
    }
    if (arraySample) {
        sm.codeSize = separate ? sizeof(array_sample_separate_frag) : sizeof(array_sample_frag);
        sm.pCode = separate ? array_sample_separate_frag : array_sample_frag;
    }
    if (cubeSample) {
        sm.codeSize = sizeof(cube_sample_frag);
        sm.pCode = cube_sample_frag;
    }
    if (addressSample) {
        sm.codeSize = sizeof(address_sample_frag);
        sm.pCode = address_sample_frag;
    }
    if (compressedTexture) {
        if (linearCompressed) {
            sm.codeSize = compressed->signedChannels ? sizeof(compressed_signed_linear_edge_frag)
                                                     : sizeof(compressed_linear_edge_frag);
            sm.pCode = compressed->signedChannels ? compressed_signed_linear_edge_frag : compressed_linear_edge_frag;
        } else {
            sm.codeSize = compressed->signedChannels ? sizeof(eac_signed_edge_frag) : sizeof(etc2_edge_frag);
            sm.pCode = compressed->signedChannels ? eac_signed_edge_frag : etc2_edge_frag;
        }
    }
    if (varying) {
        sm.codeSize = uvTexture ? sizeof(varying_texture_frag) : sizeof(varying_color_frag);
        sm.pCode = uvTexture ? varying_texture_frag : varying_color_frag;
    }
    if (packed || instanced) {
        sm.codeSize = sizeof(packed_mesh_frag);
        sm.pCode = packed_mesh_frag;
    }
    if (smallPrimitive) {
        sm.pCode = triangle_frag;
        sm.codeSize = sizeof(triangle_frag);
    }
    if (interpolation) {
        sm.pCode = interpolation_frag;
        sm.codeSize = sizeof(interpolation_frag);
    }
    if (vertexUniform) {
        sm.codeSize = uniformShared ? sizeof(vertex_uniform_shared_frag) : sizeof(vertex_uniform_separate_frag);
        sm.pCode = uniformShared ? vertex_uniform_shared_frag : vertex_uniform_separate_frag;
    }
    if (dynamicArray) {
        sm.pCode = vertex_dynamic_set_frag;
        sm.codeSize = sizeof(vertex_dynamic_set_frag);
    }
    if (vertexPush) {
        sm.codeSize = matrixPush    ? sizeof(vertex_matrix_push_frag)
                      : pushOverlap ? sizeof(vertex_push_overlap_frag)
                                    : sizeof(vertex_push_distinct_frag);
        sm.pCode = matrixPush    ? vertex_matrix_push_frag
                   : pushOverlap ? vertex_push_overlap_frag
                                 : vertex_push_distinct_frag;
    }
    if (vertexSample) {
        sm.pCode = vertexArraySeparate ? vertex_array_separate_frag : vertex_texture_lod_frag;
        sm.codeSize = vertexArraySeparate ? sizeof(vertex_array_separate_frag) : sizeof(vertex_texture_lod_frag);
    }
    if (wideMesh) {
        sm.pCode = wideVaryings ? wide_varyings_frag : wide_vertex_frag;
        sm.codeSize = wideVaryings ? sizeof(wide_varyings_frag) : sizeof(wide_vertex_frag);
    }
    if (graphicsStorage) {
        sm.pCode = graphics_storage_read_frag;
        sm.codeSize = sizeof(graphics_storage_read_frag);
#ifdef PODISH_VK_DIRECT_PROMOTED
        VkShaderModuleCreateInfo unsupported = sm;
        unsupported.pCode = graphics_storage_write_unsupported_frag;
        unsupported.codeSize = sizeof(graphics_storage_write_unsupported_frag);
        VkShaderModule bad = VK_NULL_HANDLE;
        CHECK(vkCreateShaderModule(device, &unsupported, NULL, &bad) != VK_SUCCESS && !bad);
#endif
    }
    if (wideUniforms) {
        sm.pCode = descriptor_uniform_graphics_frag;
        sm.codeSize = sizeof(descriptor_uniform_graphics_frag);
    }
    if (wideSamples) {
        sm.pCode = wideArray      ? descriptor_combined_array_frag
                   : wideCombined ? descriptor_combined_minima_frag
                                  : descriptor_separate_minima_frag;
        sm.codeSize = wideArray      ? sizeof(descriptor_combined_array_frag)
                      : wideCombined ? sizeof(descriptor_combined_minima_frag)
                                     : sizeof(descriptor_separate_minima_frag);
    }
#ifdef PODISH_VK_DIRECT_PROMOTED
    if (wideArray) {
        VkShaderModuleCreateInfo unsafe = sm;
        unsafe.pCode = descriptor_combined_array_unsafe_frag;
        unsafe.codeSize = sizeof(descriptor_combined_array_unsafe_frag);
        VkShaderModule rejected = VK_NULL_HANDLE;
        CHECK(vkCreateShaderModule(device, &unsafe, NULL, &rejected) != VK_SUCCESS && !rejected);
    }
#endif
    CHECK(vkCreateShaderModule(device, &sm, NULL, &stages[1].module) == VK_SUCCESS);
    VkStencilOpState stencil = {.failOp = VK_STENCIL_OP_KEEP,
                                .depthFailOp = VK_STENCIL_OP_KEEP,
                                .passOp = viewportMode == 3 ? VK_STENCIL_OP_REPLACE : VK_STENCIL_OP_KEEP,
                                .compareOp = viewportMode == 3 ? VK_COMPARE_OP_ALWAYS : VK_COMPARE_OP_EQUAL,
                                .compareMask = 255,
                                .writeMask = 255,
                                .reference = viewportMode == 3 ? 5 : 3};
    VkPipelineDepthStencilStateCreateInfo depthState = {.sType =
                                                            VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,
                                                        .depthTestEnable = VK_TRUE,
                                                        .depthWriteEnable = viewportMode == 4,
                                                        .depthCompareOp = VK_COMPARE_OP_LESS,
                                                        .stencilTestEnable = VK_TRUE,
                                                        .front = stencil,
                                                        .back = stencil};
    VkGraphicsPipelineCreateInfo gpi = {.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                                        .stageCount = 2,
                                        .pStages = stages,
                                        .pVertexInputState = &vsi,
                                        .pInputAssemblyState = &asi,
                                        .pViewportState = &vpi,
                                        .pRasterizationState = &rsi,
                                        .pMultisampleState = &msi,
                                        .pColorBlendState = &cbi,
                                        .pDepthStencilState = mixed ? &depthState : NULL,
                                        .pDynamicState = viewportMode == 2 ? &dynamic : NULL,
                                        .layout = layout,
                                        .renderPass = pass,
                                        .basePipelineIndex = -1};
    VkPipeline pipeline = 0;
    CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipeline) == VK_SUCCESS);
    VkPipeline checkPipeline = pipeline;
#ifdef PODISH_VK_DIRECT_PROMOTED
    if (dynamicShared) {
        VkCommandBuffer invalid;
        VkCommandBufferAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
        VkCommandBufferBeginInfo bi = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        VkPhysicalDeviceProperties pp;
        vkGetPhysicalDeviceProperties(physical, &pp);
        uint32_t offsets[] = {0, 1, 6 * dynamicStep};
        for (unsigned i = 0; i < 3; i++) {
            if (i == 1 && pp.limits.minUniformBufferOffsetAlignment == 1)
                continue;
            CHECK(vkAllocateCommandBuffers(device, &ai, &invalid) == VK_SUCCESS);
            CHECK(vkBeginCommandBuffer(invalid, &bi) == VK_SUCCESS);
            vkCmdBindDescriptorSets(invalid, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, i ? 1 : 0,
                                    &offsets[i]);
            CHECK(vkEndCommandBuffer(invalid) != VK_SUCCESS);
            vkFreeCommandBuffers(device, pool, 1, &invalid);
        }
    }
    if (vertexPush && pushOverlap) {
        // The overlapping range requires both stages in each update.
        VkCommandBuffer invalid;
        VkCommandBufferAllocateInfo invalidInfo = {
            .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
        VkCommandBufferBeginInfo invalidBegin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        const float transform[4] = {.5f, .5f, .25f, -.125f};
        CHECK(vkAllocateCommandBuffers(device, &invalidInfo, &invalid) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(invalid, &invalidBegin) == VK_SUCCESS);
        vkCmdPushConstants(invalid, layout, VK_SHADER_STAGE_VERTEX_BIT, 0, 16, transform);
        CHECK(vkEndCommandBuffer(invalid) != VK_SUCCESS);
        vkFreeCommandBuffers(device, pool, 1, &invalid);
    }
    if (vertexSample) {
        VkDescriptorSetLayoutBinding fragmentOnly = {3, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1,
                                                     VK_SHADER_STAGE_FRAGMENT_BIT, NULL};
        VkDescriptorSetLayoutCreateInfo si = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                                              .bindingCount = 1,
                                              .pBindings = &fragmentOnly};
        VkDescriptorSetLayout wrongSet;
        CHECK(vkCreateDescriptorSetLayout(device, &si, NULL, &wrongSet) == VK_SUCCESS);
        VkPipelineLayoutCreateInfo li = {
            .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &wrongSet};
        VkPipelineLayout wrongLayout;
        CHECK(vkCreatePipelineLayout(device, &li, NULL, &wrongLayout) == VK_SUCCESS);
        gpi.layout = wrongLayout;
        VkPipeline rejected = VK_NULL_HANDLE;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
        gpi.layout = layout;
        vkDestroyPipelineLayout(device, wrongLayout, NULL);
        vkDestroyDescriptorSetLayout(device, wrongSet, NULL);
    }
    if (vertexUniform && uniformShared && !dynamicUniform) {
        VkDescriptorSetLayoutBinding wrongBindings[2] = {
            {0, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, NULL},
            {3, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, NULL}};
        VkDescriptorSetLayoutCreateInfo wrongSetInfo = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                                                        .bindingCount = 2,
                                                        .pBindings = wrongBindings};
        VkDescriptorSetLayout wrongSet;
        CHECK(vkCreateDescriptorSetLayout(device, &wrongSetInfo, NULL, &wrongSet) == VK_SUCCESS);
        VkPipelineLayoutCreateInfo wrongLayoutInfo = {
            .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &wrongSet};
        VkPipelineLayout wrongLayout;
        CHECK(vkCreatePipelineLayout(device, &wrongLayoutInfo, NULL, &wrongLayout) == VK_SUCCESS);
        gpi.layout = wrongLayout;
        VkPipeline rejected = VK_NULL_HANDLE;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
        gpi.layout = layout;
        vkDestroyPipelineLayout(device, wrongLayout, NULL);
        vkDestroyDescriptorSetLayout(device, wrongSet, NULL);
    }
    if (varying && !wideMesh && !uvTexture && !packed && !instanced && !smallPrimitive && !interpolation) {
        VkShaderModule valid = stages[1].module, other = VK_NULL_HANDLE;
        sm.pCode = varying_mismatch_frag;
        sm.codeSize = sizeof(varying_mismatch_frag);
        CHECK(vkCreateShaderModule(device, &sm, NULL, &other) == VK_SUCCESS);
        stages[1].module = other;
        VkPipeline mismatch = VK_NULL_HANDLE;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &mismatch) != VK_SUCCESS && !mismatch);
        stages[1].module = valid;
        vkDestroyShaderModule(device, other, NULL);
    }
    if (graphicsStorage) {
        VkDescriptorSetLayoutBinding wrongBindings[] = {
            {0, graphicsStorageType, 2, VK_SHADER_STAGE_FRAGMENT_BIT, NULL},
            {1, graphicsStorageType, 1, VK_SHADER_STAGE_FRAGMENT_BIT, NULL},
            {3, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, NULL}};
        VkDescriptorSetLayoutCreateInfo di = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                                              .bindingCount = 3,
                                              .pBindings = wrongBindings};
        VkDescriptorSetLayout wrongSet;
        CHECK(vkCreateDescriptorSetLayout(device, &di, NULL, &wrongSet) == VK_SUCCESS);
        VkPipelineLayoutCreateInfo li = {
            .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &wrongSet};
        VkPipelineLayout wrongLayout;
        CHECK(vkCreatePipelineLayout(device, &li, NULL, &wrongLayout) == VK_SUCCESS);
        gpi.layout = wrongLayout;
        VkPipeline rejected = VK_NULL_HANDLE;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
        gpi.layout = layout;
        vkDestroyPipelineLayout(device, wrongLayout, NULL);
        vkDestroyDescriptorSetLayout(device, wrongSet, NULL);
    }
    if (wideArray) {
        // Array declaration is matched as well as the statically indexed element.
        VkDescriptorSetLayoutBinding binding = {3, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 47,
                                                VK_SHADER_STAGE_VERTEX_BIT, NULL};
        VkDescriptorSetLayoutCreateInfo li = {
            .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &binding};
        VkDescriptorSetLayout bad;
        CHECK(vkCreateDescriptorSetLayout(device, &li, NULL, &bad) == VK_SUCCESS);
        VkDescriptorSetLayout ls[] = {bad, wideLayouts[1]};
        VkPipelineLayoutCreateInfo pi = {
            .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 2, .pSetLayouts = ls};
        VkPipelineLayout wrong;
        CHECK(vkCreatePipelineLayout(device, &pi, NULL, &wrong) == VK_SUCCESS);
        VkPipeline rejected = VK_NULL_HANDLE;
        gpi.layout = wrong;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
        gpi.layout = layout;
        vkDestroyPipelineLayout(device, wrong, NULL);
        vkDestroyDescriptorSetLayout(device, bad, NULL);
    }
    if (wideMesh) {
        VkPipeline rejected = VK_NULL_HANDLE;
        uint32_t count = vsi.vertexAttributeDescriptionCount;
        vsi.vertexAttributeDescriptionCount = 17;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
        vsi.vertexAttributeDescriptionCount = count;
        VkVertexInputAttributeDescription saved = meshAttrs[count - 1];
        meshAttrs[count - 1].location = 16;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
        meshAttrs[count - 1] = saved;
        meshBindings[count - 1].binding = 16;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
        meshBindings[count - 1].binding = saved.binding;
        if (wideStride) {
            meshAttrs[1].offset = 2048;
            CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
            meshAttrs[1].offset = 2047;
            meshAttrs[0].offset = 2039;
            CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
            meshAttrs[0].offset = 2040;
            meshBindings[1].stride = 2049;
            CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
            meshBindings[1].stride = 2047;
            CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &rejected) != VK_SUCCESS && !rejected);
            meshBindings[1].stride = 2048;
        }
    }
    if (packed) {
        VkVertexInputAttributeDescription original = meshAttrs[2];
        // Legal native format, wrong float vector width for this profile.
        meshAttrs[2].format = VK_FORMAT_R16G16_UNORM;
        meshAttrs[2].offset = 2;
        meshBindings[0].stride = 12; // valid byte alignment, but wrong shader vector width
        VkPipeline invalid = VK_NULL_HANDLE;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &invalid) != VK_SUCCESS && !invalid);
        meshAttrs[2] = original;
        meshBindings[0].stride = 11;
    }
    if (mixed) {
        VkPipeline invalid = VK_NULL_HANDLE;
        if (viewportMode == 3) {
            depthState.depthWriteEnable = VK_TRUE;
            CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &invalid) != VK_SUCCESS);
            depthState.depthWriteEnable = VK_FALSE;
        } else {
            depthState.front.passOp = depthState.back.passOp = VK_STENCIL_OP_REPLACE;
            CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &invalid) != VK_SUCCESS);
            depthState.front.passOp = depthState.back.passOp = VK_STENCIL_OP_KEEP;
        }
    }
#endif
    if (viewportMode == 3) {
        depthState.front.compareOp = depthState.back.compareOp = VK_COMPARE_OP_EQUAL;
        depthState.front.passOp = depthState.back.passOp = VK_STENCIL_OP_KEEP;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &checkPipeline) == VK_SUCCESS);
    }
    vkDestroyShaderModule(device, stages[0].module, NULL);
    vkDestroyShaderModule(device, stages[1].module, NULL);
    VkCommandBufferAllocateInfo cai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                       .commandPool = pool,
                                       .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                       .commandBufferCount = 1};
    VkCommandBuffer cmd = NULL;
#ifdef PODISH_VK_DIRECT_PROMOTED
    if (graphicsStorage) {
        // Eight bytes is a legal descriptor range but is not enough for
        // the reflected vec4 load. Poison before native recording of draw.
        VkDescriptorBufferInfo shortInfo = {uniformBuffer, graphicsDynamicStorage ? 0 : dynamicStep, 8};
        VkWriteDescriptorSet write = {.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                      .dstSet = descriptorSet,
                                      .dstBinding = 0,
                                      .descriptorCount = 1,
                                      .descriptorType = graphicsStorageType,
                                      .pBufferInfo = &shortInfo};
        vkUpdateDescriptorSets(device, 1, &write, 0, NULL);
        CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
        VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                        .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                        .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                        .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .image = image,
                                        .subresourceRange = range};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        VkClearValue clear = {.color.float32 = {0, 0, 1, 1}};
        VkRenderPassBeginInfo rbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                     .renderPass = pass,
                                     .framebuffer = frame,
                                     .renderArea = {.extent = {side, side}},
                                     .clearValueCount = 1,
                                     .pClearValues = &clear};
        vkCmdBeginRenderPass(cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        uint32_t offsets[] = {dynamicStep, 2 * dynamicStep, 3 * dynamicStep};
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet,
                                graphicsDynamicStorage ? 3 : 0, graphicsDynamicStorage ? offsets : NULL);
        vkCmdBindVertexBuffers(cmd, 0, 2, meshBuffers, meshOffsets);
        vkCmdBindIndexBuffer(cmd, meshIndex, meshIndexOffset, VK_INDEX_TYPE_UINT16);
        vkCmdDrawIndexed(cmd, 6, 1, 1, -1, 0);
        vkCmdEndRenderPass(cmd);
        CHECK(vkEndCommandBuffer(cmd) != VK_SUCCESS);
        vkFreeCommandBuffers(device, pool, 1, &cmd);
        shortInfo.range = 16;
        vkUpdateDescriptorSets(device, 1, &write, 0, NULL);
    }
#endif
    for (unsigned passNumber = 0; passNumber < (mixed ? 2u : 1u); passNumber++) {
        CHECK(vkAllocateCommandBuffers(device, &cai, &cmd) == VK_SUCCESS);
        VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
                                          .flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT};
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        if (attachmentSample) {
            // A real earlier attachment scope writes the texture. It must
            // become shader-readable before a later, distinct scope samples.
            VkImageMemoryBarrier tb = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                       .oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                                       .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                       .srcAccessMask = VK_ACCESS_SHADER_READ_BIT,
                                       .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                       .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                       .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                       .image = texture,
                                       .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                                 VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0, NULL, 0, NULL, 1, &tb);
            VkClearValue tc = {.color = {.float32 = {1, 0, 1, 1}}};
            VkRenderPassBeginInfo tr = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                        .renderPass = pass,
                                        .framebuffer = textureFrame,
                                        .renderArea = {.extent = {2, 2}},
                                        .clearValueCount = 1,
                                        .pClearValues = &tc};
            vkCmdBeginRenderPass(cmd, &tr, VK_SUBPASS_CONTENTS_INLINE);
            vkCmdEndRenderPass(cmd);
            tb.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
            tb.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            tb.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            tb.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                                 VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, NULL, 0, NULL, 1, &tb);
        }
        if (mixed) {
            const VkPipelineStageFlags depthStage =
                VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
            const VkAccessFlags depthAccess =
                VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
            VkImageMemoryBarrier ds = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                       .srcAccessMask = passNumber ? depthAccess : 0,
                                       .dstAccessMask = passNumber ? depthAccess : VK_ACCESS_TRANSFER_WRITE_BIT,
                                       .oldLayout = passNumber ? depthLayout : VK_IMAGE_LAYOUT_UNDEFINED,
                                       .newLayout = passNumber ? depthLayout : VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                       .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                       .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                       .image = depth,
                                       .subresourceRange = depthRange};
            if (passNumber) {
                PFN_vkCmdPipelineBarrier2KHR barrier2 =
                    (PFN_vkCmdPipelineBarrier2KHR)vkGetDeviceProcAddr(device, "vkCmdPipelineBarrier2KHR");
                CHECK(barrier2);
                VkImageMemoryBarrier2 b2 = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                                            .srcStageMask = depthStage,
                                            .srcAccessMask = depthAccess,
                                            .dstStageMask = depthStage,
                                            .dstAccessMask = depthAccess,
                                            .oldLayout = depthLayout,
                                            .newLayout = depthLayout,
                                            .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                            .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                            .image = depth,
                                            .subresourceRange = depthRange};
                VkDependencyInfo dependency = {.sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                                               .imageMemoryBarrierCount = 1,
                                               .pImageMemoryBarriers = &b2};
                barrier2(cmd, &dependency);
            } else
                vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL,
                                     0, NULL, 1, &ds);
            if (!passNumber) {
                VkClearDepthStencilValue clearDs = {.depth = 0.5f, .stencil = 3};
                vkCmdClearDepthStencilImage(cmd, depth, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clearDs, 1, &depthRange);
                ds.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                ds.newLayout = depthLayout;
                ds.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
                ds.dstAccessMask = depthAccess;
                vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, depthStage, 0, 0, NULL, 0, NULL, 1, &ds);
            }
        }
        VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                        .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                        .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                        .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                        .image = image,
                                        .subresourceRange = range};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        VkClearValue clear = {.color = {.float32 = {0, 0, 1, 1}}};
        VkRenderPassBeginInfo rpbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                      .renderPass = pass,
                                      .framebuffer = frame,
                                      .renderArea = {.extent = {side, side}},
                                      .clearValueCount = 1,
                                      .pClearValues = &clear};
        vkCmdBeginRenderPass(cmd, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, passNumber ? checkPipeline : pipeline);
        if (viewportMode == 2)
            vkCmdSetViewport(cmd, 0, 1, &viewport);
        if (wideSamples)
            vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, wideArray ? 2 : 4, wideSets, 0,
                                    NULL);
        else if (graphicsDynamicStorage) {
            uint32_t offsets[] = {dynamicStep, 2 * dynamicStep, 3 * dynamicStep};
            vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, 3, offsets);
        } else if (sampled && !dynamicUniform)
            vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, 0, NULL);
        if (dynamicShared) {
            uint32_t offset = dynamicStep;
            vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, 1, &offset);
        } else if (dynamicArray) {
            VkDescriptorSet sets[] = {descriptorSet, extraSet};
            uint32_t offsets[] = {dynamicStep,     0,           2 * dynamicStep, 0,
                                  3 * dynamicStep, dynamicStep, 5 * dynamicStep, 0}; // array then binding2 then set1
            vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 2, sets, 8, offsets);
        }
        if (relaxed) {
            const float tint[4] = {1, 1, 1, 1}; // alpha at 0, vec3 at 4
            vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, 0, NULL);
            vkCmdPushConstants(cmd, layout, VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(tint), tint);
        }
        if (vertexPush) {
            const float transform[4] = {.5f, .5f, .25f, -.125f}, tint[4] = {.5f, .75f, 1, .625f};
            uint32_t stages = VK_SHADER_STAGE_VERTEX_BIT | (pushOverlap ? VK_SHADER_STAGE_FRAGMENT_BIT : 0);
            // Independent partial writes, then separately initialized nonoverlapping fragment words.
            if (matrixPush) {
                vkCmdPushConstants(cmd, layout, VK_SHADER_STAGE_VERTEX_BIT, 16, 32, matrixTransform);
                vkCmdPushConstants(cmd, layout, VK_SHADER_STAGE_FRAGMENT_BIT, 80, 16, tint);
                vkCmdPushConstants(cmd, layout, VK_SHADER_STAGE_VERTEX_BIT, 48, 32, matrixTransform + 8);
            } else {
                vkCmdPushConstants(cmd, layout, stages, 0, 8, transform);
                vkCmdPushConstants(cmd, layout, VK_SHADER_STAGE_FRAGMENT_BIT, pushOverlap ? 16 : 32, 16, tint);
                vkCmdPushConstants(cmd, layout, stages, 8, 8, transform + 2);
            }
        }
        if (meshIndexed) {
            // Partial binding calls at nonzero firstBinding; both required
            // streams must survive the firstBinding update.
            if (wideVertex)
                vkCmdBindVertexBuffers(cmd, 0, 16, meshBuffers, meshOffsets);
            else if (uvStreams)
                vkCmdBindVertexBuffers(cmd, 0, 2, meshBuffers, meshOffsets);
            else if (sparseVertex) {
                vkCmdBindVertexBuffers(cmd, 15, 1, &meshBuffers[15], &meshOffsets[15]);
                vkCmdBindVertexBuffers(cmd, 0, 1, &meshBuffers[0], &meshOffsets[0]);
            } else if (smallPrimitive)
                vkCmdBindVertexBuffers(cmd, 0, 1, &meshBuffers[0], &meshOffsets[0]);
            else if (drawCount == 4) {
                VkBuffer streams[3] = {meshBuffers[0], meshBuffers[0], meshBuffers[2]};
                VkDeviceSize offsets[3] = {meshOffsets[0], meshOffsets[0], meshOffsets[2]};
                vkCmdBindVertexBuffers(cmd, 0, 3, streams, offsets);
            } else {
                vkCmdBindVertexBuffers(cmd, 2, 1, &meshBuffers[2], &meshOffsets[2]);
                vkCmdBindVertexBuffers(cmd, 0, 1, &meshBuffers[0], &meshOffsets[0]);
            }
            vkCmdBindIndexBuffer(cmd, meshIndex, meshIndexOffset,
                                 restartFan ? VK_INDEX_TYPE_UINT32 : VK_INDEX_TYPE_UINT16);
            vkCmdDrawIndexed(cmd,
                             restart         ? restartCount
                             : interpolation ? 3
                             : lineStrip     ? 3
                             : fan           ? 4
                             : varying       ? 6
                                             : 3,
                             instanced ? 3 : 1, 1, -1, instanced ? 2 : 0);
            if (dynamicUniform) {
                if (dynamicShared) {
                    uint32_t offset = 3 * dynamicStep;
                    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, 1,
                                            &offset);
                } else {
                    uint32_t offsets[] = {0, 2 * dynamicStep, dynamicStep,    3 * dynamicStep,
                                          0, 4 * dynamicStep, 5 * dynamicStep};
                    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, 7,
                                            offsets);
                    uint32_t offset = 2 * dynamicStep;
                    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 1, 1, &extraSet, 1, &offset);
                }
                vkCmdDrawIndexed(cmd, 6, 1, 1, -1, 0);
            }
            for (unsigned draw = 1; draw < drawCount; draw++) {
                // Rebind both streams and their offsets. One variant reuses
                // the same index payload; the other uses a distinct range.
                unsigned second = draw & 1;
                VkDeviceSize offsets[2] = {meshOffsets[second] + (draw / 2) * 256,
                                           meshOffsets[2 + second] + (draw / 2) * 256};
                if (drawCount == 4) {
                    VkBuffer streams[3] = {meshBuffers[second], meshBuffers[second], meshBuffers[2 + second]};
                    VkDeviceSize batch[3] = {offsets[0], offsets[0], offsets[1]};
                    vkCmdBindVertexBuffers(cmd, 0, 3, streams, batch);
                } else {
                    vkCmdBindVertexBuffers(cmd, 2, 1, &meshBuffers[2 + second], &offsets[1]);
                    vkCmdBindVertexBuffers(cmd, 0, 1, &meshBuffers[second], &offsets[0]);
                }
                if (!sharedIndices)
                    vkCmdBindIndexBuffer(cmd, meshIndex, 24, VK_INDEX_TYPE_UINT16);
                vkCmdDrawIndexed(cmd, 6, 1, 1, sharedIndices ? -1 : 0, 0);
            }
        } else {
            if (interpolation) {
                vkCmdBindVertexBuffers(cmd, 2, 1, &meshBuffers[2], &meshOffsets[2]);
                vkCmdBindVertexBuffers(cmd, 0, 1, &meshBuffers[0], &meshOffsets[0]);
                vkCmdDraw(cmd, 3, 1, 2, 0);
            } else if (smallPrimitive) {
                vkCmdBindVertexBuffers(cmd, 0, 1, &meshBuffers[0], &meshOffsets[0]);
                vkCmdDraw(cmd, 4, 1, 2, 0);
            } else if (instanced || strip) {
                vkCmdBindVertexBuffers(cmd, 2, 1, &meshBuffers[2], &meshOffsets[2]);
                vkCmdBindVertexBuffers(cmd, 0, 1, &meshBuffers[0], &meshOffsets[0]);
                if (strip)
                    vkCmdDraw(cmd, 4, 1, 2, 0);
                else
                    vkCmdDraw(cmd, 6, 3, 2, 2);
            } else {
                if (mesh)
                    vkCmdBindVertexBuffers(cmd, 0, 4, meshBuffers, meshOffsets);
                vkCmdDraw(cmd, 3, 1, mesh ? 2 : 0, 0);
            }
        }
        vkCmdEndRenderPass(cmd);
        barrier.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        barrier.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0,
                             NULL, 0, NULL, 1, &barrier);
        VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                  .imageExtent = {side, side, 1}};
        vkCmdCopyImageToBuffer(cmd, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &copy);
        VkMemoryBarrier hostBarrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                                       .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                       .dstAccessMask = VK_ACCESS_HOST_READ_BIT};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &hostBarrier, 0,
                             NULL, 0, NULL);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        void* map = NULL;
        CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS && map);
        if (!(flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory, .size = VK_WHOLE_SIZE};
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
        unsigned red = 0, topRed = 0;
        const uint32_t* pixels = map;
        if (interpolation) {
            unsigned inside = 0, outside = 0;
            for (unsigned y = 0; y < side; y++)
                for (unsigned x = 0; x < side; x++) {
                    float c = ((float)y + .5f - 4) / 24, b = ((float)x + .5f - 4 - 12 * c) / 24, a = 1 - b - c;
                    uint32_t pixel = pixels[y * side + x];
                    if (a < 0 || b < 0 || c < 0) {
                        CHECK(pixel == 0xffff0000u);
                        outside++;
                        continue;
                    }
                    float denom = a + b * .5f + c * .25f;
                    float expected[4] = {.25f * 255, b * 255, (b * .5f / denom) * 255, 255};
                    for (unsigned ch = 0; ch < 4; ch++) {
                        float err = (float)((pixel >> (ch * 8)) & 255) - expected[ch];
                        CHECK(err >= -1.1f && err <= 1.1f);
                    }
                    inside++;
                }
            CHECK(inside == 288 && outside == 736);
        } else if (smallPrimitive) {
            unsigned actual = 0;
            for (unsigned y = 0; y < side; y++)
                for (unsigned x = 0; x < side; x++) {
                    uint32_t pixel = pixels[y * side + x];
                    CHECK(pixel == 0xff0000ffu || pixel == 0xffff0000u);
                    int allowed = 0, required = 0;
                    if (point)
                        allowed = required = (x == 5 || x == 26) && (y == 5 || y == 26);
                    else if (lineList || restartLine) {
                        allowed = (y == 8 || y == 23) && x >= 4 && x <= 27;
                        required = (y == 8 || y == 23) && x >= 5 && x <= 26;
                    } else {
                        allowed = (y == 8 && x >= 8 && x <= 23) || (x == 23 && y >= 8 && y <= 23);
                        required = (y == 8 && x >= 9 && x <= 22) || (x == 23 && y >= 9 && y <= 22);
                    }
                    if (pixel == 0xff0000ffu) {
                        CHECK(allowed);
                        actual++;
                    } else
                        CHECK(!required);
                }
            CHECK(point                     ? actual == 4
                  : lineList || restartLine ? actual >= 44 && actual <= 48
                                            : actual >= 28 && actual <= 31);
        } else if (restart) {
            unsigned inside = 0, outside = 0;
            for (unsigned y = 0; y < side; y++)
                for (unsigned x = 0; x < side; x++) {
                    uint32_t pixel = pixels[y * side + x];
                    int q = y >= 4 && y < 28 && x >= 4 && x < 12 ? 0 : y >= 4 && y < 28 && x >= 20 && x < 28 ? 1 : -1;
                    if (restartEmpty || q < 0) {
                        CHECK(pixel == 0xffff0000u);
                        outside++;
                        continue;
                    }
                    float expected[4] = {(q ? 0 : .25f) * 255, (q ? .875f : 0) * 255, (q ? .5f : .25f) * 255, 255};
                    for (unsigned ch = 0; ch < 4; ch++) {
                        float err = (float)((pixel >> (ch * 8)) & 255) - expected[ch];
                        CHECK(err >= -1.1f && err <= 1.1f);
                    }
                    inside++;
                }
            CHECK(restartEmpty ? inside == 0 && outside == 1024 : inside == 384 && outside == 640);
        } else if (instanced) {
            unsigned counts[3] = {0}, outside = 0;
            for (unsigned y = 0; y < side; y++)
                for (unsigned x = 0; x < side; x++) {
                    uint32_t pixel = pixels[y * side + x];
                    int instance = -1;
                    if (y >= 8 && y < 24) {
                        if (x >= 2 && x < 10)
                            instance = 0;
                        else if (x >= 12 && x < 20)
                            instance = 1;
                        else if (x >= 22 && x < 30)
                            instance = 2;
                    }
                    if (instance < 0) {
                        CHECK(pixel == 0xffff0000u);
                        outside++;
                        continue;
                    }
                    const uint32_t rgb[3] = {0x0000ff, 0x00ff00, 0xff00ff};
                    CHECK((pixel & 0xffffffu) == rgb[instance]);
                    // InstanceIndex includes actual firstInstance==2.
                    float expected = 255.0f * (instance + 3) / 8;
                    float error = (float)(pixel >> 24) - expected;
                    CHECK(error >= -1.1f && error <= 1.1f);
                    counts[instance]++;
                }
            CHECK(outside == 640 && counts[0] == 128 && counts[1] == 128 && counts[2] == 128);
        } else if (vertexResources) {
            unsigned inside = 0, outside = 0, counts[4] = {0};
            for (unsigned y = 0; y < side; y++)
                for (unsigned x = 0; x < side; x++) {
                    uint32_t pixel = pixels[y * side + x];
                    unsigned start = dynamicUniform ? (x < 16 ? 4 : 16) : 14;
                    if (x < start || x >= start + 12 || y < 8 || y >= 20) {
                        CHECK(pixel == 0xffff0000u);
                        outside++;
                        continue;
                    }
                    inside++;
                    float sx = ((float)x + .5f - start) / 12, sy = ((float)y + .5f - 8) / 12;
                    float fx = matrixTransformMode ? 1 - sy : sx, fy = matrixTransformMode ? sx : sy;
                    unsigned quadrant = (fy >= .5f ? 2 : 0) + (fx < .5f ? 1 : 0);
                    counts[quadrant]++;
                    int right = dynamicUniform && x >= 16;
                    uint32_t texel = vertexSample ? texels[3] : texels[quadrant];
                    float expected[4] = {(texel & 255) * (.25f + .5f * fx) * (right ? .75f : .5f),
                                         ((texel >> 8) & 255) * (.25f + .5f * fy) * (right ? .5f : .75f),
                                         ((texel >> 16) & 255) * .375f * (right ? .625f : 1),
                                         255 * (right ? .875f : .625f)};
                    for (unsigned ch = 0; ch < 4; ch++) {
                        float diff = (float)((pixel >> (ch * 8)) & 255) - expected[ch];
                        CHECK(diff >= -1.1f && diff <= 1.1f);
                    }
                }
            CHECK(inside == (dynamicUniform ? 288u : 144u) && outside == (dynamicUniform ? 736u : 880u));
            for (unsigned q = 0; q < 4; q++)
                CHECK(counts[q] == (dynamicUniform ? 72u : 36u));
        } else if (varying) {
            unsigned inside = 0, outside = 0, counts[4] = {0};
            for (unsigned y = 0; y < side; y++)
                for (unsigned x = 0; x < side; x++) {
                    uint32_t pixel = pixels[y * side + x];
                    if (x < 4 || x >= 28 || y < 4 || y >= 28) {
                        CHECK(pixel == 0xffff0000u);
                        outside++;
                        continue;
                    }
                    ++inside;
                    if (wideMesh) {
                        float u = ((float)x + .5f - 4) / 24, v = ((float)y + .5f - 4) / 24;
                        unsigned quadrant = (y >= 16 ? 2 : 0) + (x >= 16 ? 1 : 0);
                        float color[4] = {0};
                        for (unsigned j = wideVaryings ? 1 : wideVertex ? 2 : 15; j < 16; ++j) {
                            float weight = wideVertex || wideVaryings ? j / 16.0f : 1;
                            color[0] += weight * ((j + 1) / 256.0f + u / 32);
                            color[1] += weight * ((16 - j) / 256.0f + v / 16);
                            color[2] += weight * ((j % 5 + 1) / 128.0f);
                            color[3] += weight * ((j % 7 + 1) / 128.0f);
                        }
                        if (wideVaryings) {
                            color[0] += .125f * .125f;
                            color[1] += .25f * .125f;
                            color[2] += .125f * .125f;
                            color[3] += .25f * .125f;
                        }
                        if (graphicsStorage) {
                            float a[4], b[4], c[4];
                            graphics_storage_value(0, a);
                            graphics_storage_value(1, b);
                            graphics_storage_value(2, c);
                            for (unsigned ch = 0; ch < 4; ++ch)
                                color[ch] = a[ch] + .75f * b[ch] + .5f * c[ch];
                        }
                        if (wideUniforms) {
                            memset(color, 0, sizeof(color));
                            for (unsigned j = 0; j < 72; ++j) {
                                float a[4];
                                wide_uniform_value(j, a);
                                for (unsigned k = 0; k < 4; ++k)
                                    color[k] += a[k] * ((j % 36 + 1) / 36.0f);
                            }
                        }
                        if (wideStride) {
                            float a = (32 + 64 * u + 32 * v) / 255;
                            color[0] = a;
                            color[1] = .25f + .5f * a;
                            color[2] = .5f;
                            color[3] = 1;
                        }
                        if (wideSamples) {
                            memset(color, 0, sizeof(color));
                            if (wideArray) {
                                for (unsigned j = 0; j < 48; ++j) {
                                    unsigned sx = j / 16 == 1;
                                    uint32_t frag = wide_sample_pixel(15 - j % 16, sx, j >= 32 ? y < 16 : y >= 16);
                                    uint32_t vert = wide_sample_pixel(j % 16, sx, j >= 32);
                                    for (unsigned k = 0; k < 4; ++k)
                                        color[k] += (((frag >> (k * 8)) & 255) + ((vert >> (k * 8)) & 255)) *
                                                    ((j + 1) / 4096.0f);
                                }
                            } else
                                for (unsigned j = 0; j < 16; ++j) {
                                    unsigned sx = j % 4 == 1 || j % 4 == 2;
                                    uint32_t sample = wide_sample_pixel(15 - j, sx, y >= 16);
                                    uint32_t vertex = wideCombined ? wide_sample_pixel(j, sx, 0) : 0;
                                    for (unsigned k = 0; k < 4; ++k)
                                        color[k] += (((sample >> (k * 8)) & 255) + ((vertex >> (k * 8)) & 255)) *
                                                    ((j + 1) / 512.0f);
                                }
                        }
                        for (unsigned ch = 0; ch < 4; ch++) {
                            float error =
                                (float)((pixel >> (ch * 8)) & 255) -
                                (wideSamples ? color[ch] : color[ch] * ((texels[quadrant] >> (ch * 8)) & 255));
                            CHECK(error >= -1.1f && error <= 1.1f);
                        }
                        counts[quadrant]++;
                    } else if (uvTexture) {
                        unsigned quadrant = (y >= 16 ? 2 : 0) + (x < 16 ? 1 : 0); // actual explicit mirrored UV
                        CHECK(pixel == texels[quadrant]);
                        counts[quadrant]++;
                    } else {
                        float fx = ((float)x + .5f - 4) / 24, fy = ((float)y + .5f - 4) / 24;
                        float expected[4] = {fx * 255, fy * 255, (.25f + .25f * (1 - fx)) * 255, 255};
                        if (packed) {
                            expected[0] = 64 * 32768.0f / 65535;
                            expected[1] = 128 * 16384.0f / 65535;
                            expected[2] = 192 * (1 - 64.0f / 127) * .5f;
                            expected[3] = 224;
                        }
                        if (multiDraw) {
                            expected[0] = (x < 16 ? .25f : 0) * 255;
                            expected[1] = (x < 16 ? 0 : .875f) * 255;
                            expected[2] = ((x < 16 ? .25f : .5f) + (drawCount == 4 && y >= 16 ? .25f : 0)) * 255;
                        }
                        for (unsigned ch = 0; ch < 4; ch++) {
                            float error = (float)((pixel >> (ch * 8)) & 255) - expected[ch];
                            CHECK(error >= -1.1f && error <= 1.1f);
                        }
                    }
                }
            CHECK(inside == 576 && outside == 448);
            if (uvTexture || wideMesh)
                for (unsigned i = 0; i < 4; i++)
                    CHECK(counts[i] == 144);
        } else if (cubeSample) {
            unsigned faceMip[6][2] = {{0}};
            for (unsigned i = 0; i < side * side; ++i) {
                if (pixels[i] == 0xffff0000u)
                    continue;
                unsigned x = i % side, y = i / side;
                unsigned face = (y < 12 ? 0 : y < 20 ? 2 : 4) + (x >= 16);
                unsigned mip = x & 1;
                uint32_t expected = 0xff000000u | ((64 + 128 * mip) << 8) | (32 + 32 * face);
                CHECK(pixels[i] == expected);
                faceMip[face][mip]++;
                red++;
            }
            CHECK(red == 288 && pixels[0] == 0xffff0000u);
            for (unsigned face = 0; face < 6; ++face)
                for (unsigned mip = 0; mip < 2; ++mip)
                    CHECK(faceMip[face][mip] > 0);
        } else if (sampled) {
            unsigned counts[4] = {0}, interpolated = 0, blockCounts[5] = {0};
            for (unsigned i = 0; i < side * side; ++i) {
                if (pixels[i] == 0xffff0000u)
                    continue;
                unsigned quadrant = (i / side >= side / 2 ? 2 : 0) + (i % side >= side / 2 ? 1 : 0);
                if (compressedTexture) {
                    unsigned cell = (i % side) & 1 ? 4 : quadrant;
                    uint32_t expected = compressed->pixel[cell];
                    blockCounts[cell]++;
                    for (unsigned ch = 0; ch < 4; ch++) {
                        float value = (float)((expected >> (ch * 8)) & 255);
                        if (linearCompressed && (cell == 1 || cell == 3)) {
                            // At u=.52 on a (2*blockWidth-1)-texel mip:
                            // base coordinate is the last texel of left
                            // block plus .02*width across the boundary.
                            float w = .02f * baseExtent.width;
                            float previous = (float)((compressed->pixel[cell - 1] >> (ch * 8)) & 255);
                            value = previous * (1 - w) + value * w;
                        }
                        float error = (float)((pixels[i] >> (ch * 8)) & 255) - value;
                        float tolerance = linearCompressed ? 2.5f : 1.0f;
                        CHECK(error >= -tolerance && error <= tolerance);
                    }
                } else if (extraTexture) {
                    for (unsigned ch = 0; ch < 4; ch++) {
                        unsigned sourceChannel = bgraTexture && (ch == 0 || ch == 2) ? 2 - ch : ch;
                        uint32_t expected = srgbTexture ? srgbDecoded[quadrant] : srgbEncoded[quadrant];
                        int error =
                            (int)((pixels[i] >> (ch * 8)) & 255) - (int)((expected >> (sourceChannel * 8)) & 255);
                        CHECK(error >= -1 && error <= 1);
                    }
                } else if (addressSample) {
                    // Native U/V normalized addressing of the two negative/
                    // out-of-range coordinates and the in-range control.
                    const unsigned select[4][4] = {
                        {1, 1, 3, 3}, // REPEAT
                        {0, 1, 0, 1}, // MIRRORED_REPEAT
                        {0, 1, 2, 3}, // CLAMP_TO_EDGE
                        {4, 1, 4, 4}  // CLAMP_TO_BORDER (float opaque white)
                    };
                    unsigned texel = select[viewportMode - 40][quadrant];
                    CHECK(pixels[i] == (texel == 4 ? 0xffffffffu : texels[texel]));
                } else if (chain) {
                    if (mipLinear && quadrant < 3) {
                        // -1 clamps to minLod=.5; 1.5 and 2.5 interpolate,
                        // and 8 clamps to the last view-relative level.
                        for (unsigned channel = 0; channel < 4; ++channel) {
                            float expected = (((texels[quadrant] >> (8 * channel)) & 255) +
                                              ((texels[quadrant + 1] >> (8 * channel)) & 255)) /
                                             2.0f;
                            float error = (float)((pixels[i] >> (8 * channel)) & 255) - expected;
                            CHECK(error >= -1.1f && error <= 1.1f);
                        }
                    } else
                        CHECK(pixels[i] == texels[mipImplicit ? 2 : quadrant]);
                } else if (linear) {
                    float x = ((float)(i % side) + 0.5f) * 2.0f / side - 0.5f;
                    float y = ((float)(i / side) + 0.5f) * 2.0f / side - 0.5f;
                    x = x < 0 ? 0 : x > 1 ? 1 : x;
                    y = y < 0 ? 0 : y > 1 ? 1 : y;
                    float weight[4] = {(1 - x) * (1 - y), x * (1 - y), (1 - x) * y, x * y};
                    int exact = 0;
                    for (unsigned k = 0; k < 4; ++k)
                        exact |= pixels[i] == texels[k];
                    interpolated += !exact;
                    for (unsigned channel = 0; channel < 4; ++channel) {
                        float value = 0;
                        for (unsigned k = 0; k < 4; ++k)
                            value += weight[k] * ((texels[k] >> (8 * channel)) & 255);
                        float error = (float)((pixels[i] >> (8 * channel)) & 255) - value;
                        CHECK(error >= -1.1f && error <= 1.1f);
                    }
                } else
                    CHECK(pixels[i] == (attachmentSample ? 0xffff00ffu : texels[quadrant]));
                counts[quadrant]++;
                red++;
            }
            CHECK(red == 288 && counts[0] && counts[1] && counts[2] && counts[3] && pixels[0] == 0xffff0000u);
            if (compressedTexture)
                for (unsigned cell = 0; cell < 5; cell++)
                    CHECK(blockCounts[cell] > 0);
            if (linear)
                CHECK(interpolated > 100);
        } else {
            for (unsigned i = 0; i < side * side; ++i) {
                CHECK(pixels[i] == 0xff0000ffu || pixels[i] == 0xffff0000u);
                red += pixels[i] == 0xff0000ffu;
                if (i < side * side / 2)
                    topRed += pixels[i] == 0xff0000ffu;
            }
            unsigned expected = viewportMode == 4 && passNumber == 1 ? 0 : 288u * (side / 32u) * (side / 32u);
            CHECK(red == expected && pixels[0] == 0xffff0000u);
            if (expected) {
                CHECK(pixels[(side / 2) * side + side / 2] == 0xff0000ffu);
                CHECK(negativeViewport ? topRed < red / 2 : topRed > red / 2);
            }
        }
        vkUnmapMemory(device, memory);
        vkFreeCommandBuffers(device, pool, 1, &cmd);
    }
    if (mesh) {
        for (unsigned i = 0; i < 16; i++)
            if (meshBuffers[i]) {
                vkDestroyBuffer(device, meshBuffers[i], NULL);
                vkUnmapMemory(device, meshMemory[i]);
                vkFreeMemory(device, meshMemory[i], NULL);
            }
        if (meshIndex) {
            vkDestroyBuffer(device, meshIndex, NULL);
            vkUnmapMemory(device, meshIndexMemory);
            vkFreeMemory(device, meshIndexMemory, NULL);
        }
    }
    if (checkPipeline != pipeline)
        vkDestroyPipeline(device, checkPipeline, NULL);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    if (wideSamples) {
        vkDestroyDescriptorPool(device, descriptorPool, NULL);
        for (unsigned i = 0; i < 4; ++i) {
            if (i < (wideArray ? 2u : 4u))
                vkDestroyDescriptorSetLayout(device, wideLayouts[i], NULL);
            vkDestroySampler(device, wideSamplers[i], NULL);
        }
        for (unsigned i = 0; i < 16; ++i)
            vkDestroyImageView(device, wideViews[i], NULL);
        vkDestroyImage(device, texture, NULL);
        vkFreeMemory(device, textureMemory, NULL);
    } else if (sampled) {
        vkDestroyDescriptorPool(device, descriptorPool, NULL);
        vkDestroyDescriptorSetLayout(device, setLayout, NULL);
        if (extraSetLayout)
            vkDestroyDescriptorSetLayout(device, extraSetLayout, NULL);
        vkDestroySampler(device, sampler, NULL);
        if (textureFrame)
            vkDestroyFramebuffer(device, textureFrame, NULL);
        vkDestroyImageView(device, textureView, NULL);
        vkDestroyImage(device, texture, NULL);
        vkFreeMemory(device, textureMemory, NULL);
    }
    if (wideBuffers) {
        float* data;
        CHECK(vkMapMemory(device, uniformMemory, 0, VK_WHOLE_SIZE, 0, (void**)&data) == VK_SUCCESS);
        for (unsigned j = 0; j < (wideCount + 2) * dynamicStep / 4; ++j) {
            unsigned slot = j / (dynamicStep / 4), channel = j % (dynamicStep / 4);
            float expected = -99;
            if (slot >= 1 && slot <= wideCount && channel < 4) {
                float a[4];
                if (graphicsStorage)
                    graphics_storage_value(slot - 1, a);
                else
                    wide_uniform_value(slot - 1, a);
                expected = a[channel];
            }
            CHECK(data[j] == expected);
        }
        vkUnmapMemory(device, uniformMemory);
    }
    if (vertexUniform || wideBuffers) {
        vkDestroyBuffer(device, uniformBuffer, NULL);
        vkFreeMemory(device, uniformMemory, NULL);
    }
    if (relaxed) {
        vkDestroyDescriptorPool(device, descriptorPool, NULL);
        vkDestroyDescriptorSetLayout(device, setLayout, NULL);
        vkDestroyBuffer(device, uniformBuffer, NULL);
        vkFreeMemory(device, uniformMemory, NULL);
    }
    vkDestroyFramebuffer(device, frame, NULL);
    vkDestroyRenderPass(device, pass, NULL);
    if (mixed) {
        vkDestroyImageView(device, depthView, NULL);
        vkDestroyImage(device, depth, NULL);
        vkFreeMemory(device, depthMemory, NULL);
    }
    vkDestroyImageView(device, view, NULL);
    vkDestroyImage(device, image, NULL);
    vkFreeMemory(device, imageMemory, NULL);
    if (interpolation)
        line(decoratedProducer
                 ? "PASS: native indexed flat/noperspective/smooth from decorated producer, unequal clip W pixel oracle"
                 : "PASS: native flat/noperspective/smooth from undecorated producer, unequal clip W pixel oracle");
    else if (restart)
        line(restartEmpty  ? "PASS: native all-restart indexed strip, no vertex fetch and exact empty output"
             : restartLine ? "PASS: native uint16 restart line strip, two disjoint scanlines"
             : restartFan  ? "PASS: native uint32 restart triangle fan, disjoint quads and incomplete segment"
                           : "PASS: native uint16 restart triangle strip, disjoint quads and incomplete segment");
    else if (smallPrimitive)
        line(point      ? "PASS: native size-one point list, four exact point pixels"
             : lineList ? "PASS: native width-one line list, two exact interior scanlines"
                        : "PASS: native indexed width-one line strip, connected horizontal/vertical pixel oracle");
    else if (triangleTopology)
        line(strip ? "PASS: native nonindexed triangle strip, four vertices and 576 interpolated pixels"
                   : "PASS: native indexed triangle fan, four vertices and 576 interpolated pixels");
    else if (instanced)
        line(meshIndexed
                 ? "PASS: native indexed mesh, instance-rate streams and InstanceIndex with firstInstance=2, 3x128 "
                   "pixels"
                 : "PASS: native nonindexed mesh, instance-rate streams and firstVertex/firstInstance=2, 3x128 pixels");
    else if (packed)
        line(
            "PASS: native RGBA8 UNORM/SNORM and R16G16 UNORM vertex fetch, odd stride/offset, exact normalized pixels");
    else if (multiDraw)
        line(drawCount == 4 ? "PASS: four native indexed draws, reused indices, distinct rebound streams and offsets"
             : sharedIndices
                 ? "PASS: two native indexed draws, shared coherent indices and independent rebound streams"
                 : "PASS: two native indexed draws, distinct index ranges/base and independent rebound streams");
    else if (computeArraySeparate)
        line(storageSync2
                 ? "PASS: compute separate sampler2DArray, distinct layer/mip -> native storage -> fragment, sync2"
                 : "PASS: compute separate sampler2DArray, distinct layer/mip -> native storage -> fragment, legacy");
    else if (computeSample)
        line(storageSync2 ? "PASS: compute textureLod -> native storage image -> fragment sampling, sync2"
                          : "PASS: compute textureLod -> native storage image -> fragment sampling, legacy barrier");
    else if (fourStorage)
        line(storageSync2
                 ? "PASS: four independent storage images, two native reads/two writes, 128 texels + fragment, sync2"
                 : "PASS: four independent storage images, two native reads/two writes, 128 texels + fragment, legacy");
    else if (storageSample)
        line("PASS: compute-produced RGBA8 image sampled by native fragment shader, 288 foreground pixels");
    else if (vertexArraySeparate)
        line(vertexSampleSync2
                 ? "PASS: native vertex and fragment separate sampler2DArray, distinct layer/mip, sync2, 144 pixels"
                 : "PASS: native vertex and fragment separate sampler2DArray, distinct layer/mip, legacy, 144 pixels");
    else if (vertexSample)
        line(vertexSampleSync2
                 ? "PASS: native vertex explicit LOD1 + fragment LOD3, shared sampler and sync2, transformed 144 pixels"
                 : "PASS: native vertex explicit LOD1 + fragment LOD3, shared sampler and legacy barrier, transformed "
                   "144 pixels");
    else if (dynamicUniform)
        line(dynamicShared ? "PASS: dynamic shared vertex/fragment UBO two offset draws, 288 transformed pixels"
                           : "PASS: eight native dynamic UBO slots, arrays, unsorted bindings, two sets and partial "
                             "rebind, 288 pixels");
    else if (matrixTransformMode)
        line(matrixPush ? "PASS: native column-major mat4 vertex push at offset16, rotated UV/color mesh and 144 pixels"
                        : "PASS: native column-major mat4 vertex UBO, rotated UV/color mesh and 144 pixels");
    else if (vertexPush)
        line(pushOverlap
                 ? "PASS: overlapping vertex/fragment push ranges, staged writes, texture and transformed 144 pixels"
                 : "PASS: disjoint vertex/fragment push ranges with hole, staged writes, texture and transformed 144 "
                   "pixels");
    else if (vertexUniform)
        line(uniformShared
                 ? "PASS: vertex+fragment shared uniform binding, texture/UV/color and transformed 144 pixels"
                 : "PASS: vertex+fragment distinct uniform bindings, texture/UV/color and transformed 144 pixels");
    else if (wideArray)
        line("PASS: static 48 combined sampler array elements per vertex/fragment stage, 96 descriptor aggregate, 576 "
             "pixels");
    else if (wideSamples)
        line(wideCombined ? "PASS: native sixteen vertex and sixteen fragment combined sampler/image descriptors, 32 "
                            "total, 576 pixels"
                          : "PASS: native sixteen separate sampled images and sixteen sampler descriptors, 576 pixels");
    else if (graphicsStorage)
        line(graphicsDynamicStorage ? "PASS: native read-only graphics dynamic SSBO, shared stage array and distinct "
                                      "fragment binding, 576 pixels + guards"
                                    : "PASS: native read-only graphics SSBO, shared stage array and distinct fragment "
                                      "binding, 576 pixels + guards");
    else if (wideUniforms)
        line("PASS: native 36 vertex + 36 fragment uniform descriptor ranges simultaneously, textured 576 pixels");
    else if (wideVaryings)
        line("PASS: native 16 distinct vec4 varyings / 64 components, texture and 576 interpolated pixels");
    else if (wideMesh)
        line(wideVertex
                 ? "PASS: native 16 attributes/16 distinct bound streams + index, texture and 576 interpolated pixels"
             : wideStride
                 ? "PASS: native R8_UNORM at offset2047 / stride2048 and SFLOAT offset2040, 576 textured pixels"
                 : "PASS: native sparse attribute location15/binding15, texture and 576 interpolated pixels");
    else if (varying)
        line(uvTexture ? "PASS: actual indexed quad mesh, interpolated mirrored UV samples 4x144 texture pixels"
                       : "PASS: actual indexed quad mesh, four typed varying inputs and 576 interpolated RGB pixels");
    else if (mesh)
        line(meshIndexed
                 ? "PASS: native four attributes, interleaved sparse bindings, uint16 indexed draw, exact pixels"
                 : "PASS: native vec2/vec3/vec4 attributes across four bound buffers, exact pixels");
    else if (viewportMode == 1)
        line("PASS: maintenance1 native negative static viewport, inverted triangle 288 red pixels");
    else if (viewportMode == 2)
        line("PASS: maintenance1 native negative dynamic viewport, inverted triangle 288 red pixels");
    else if (viewportMode == 3)
        line("PASS: maintenance2 native read-only depth / writable stencil, preserved depth and stencil write verified "
             "by 288+288 red pixels");
    else if (viewportMode == 4)
        line("PASS: maintenance2 native writable depth / read-only stencil, second depth test rejected all pixels "
             "(288+0 red)");
    else if (compressedTexture) {
        line(compressed->name);
        line(linearCompressed ? "PASS: native compressed LINEAR sampler across block boundary and edge mip GPU pixels"
                              : "PASS: native compressed format legacy + KHR Copy2 padded upload, raw readback, five "
                                "edge-mip GPU colors");
    } else if (extraTexture)
        line(bgraTexture
                 ? (srgbTexture
                        ? "PASS: real native BGRA8 sRGB raw roundtrip and channel order + linear decode, 288 pixels"
                        : "PASS: real native BGRA8 UNORM raw roundtrip and channel order, 288 pixels")
                 : "PASS: real native RGBA8 sRGB upload/raw roundtrip and sampled linear RGB decode, alpha unchanged, "
                   "288 pixels");
    else if (addressSample) {
        const char* messages[] = {
            "PASS: native REPEAT normalized U/V addressing, exact 288 sampled pixels",
            "PASS: native MIRRORED_REPEAT normalized U/V addressing, exact 288 sampled pixels",
            "PASS: native CLAMP_TO_EDGE normalized U/V addressing, exact 288 sampled pixels",
            "PASS: native CLAMP_TO_BORDER float opaque white and interior control, exact 288 sampled pixels"};
        line(messages[viewportMode - 40]);
    } else if (cubeSample)
        line("PASS: native 512x512 samplerCube, six signed major-axis directions x two view-relative mips, exact 288 "
             "pixels");
    else if (arraySample)
        line(separate ? "PASS: separate native array image/sampler, four distinct view-relative layer+mip pixels"
                      : "PASS: combined native sampler2DArray, four distinct view-relative layer+mip pixels");
    else if (chain)
        line(mipDynamic ? "PASS: native dynamically computed explicit mip LOD, four distinct levels and exact pixels"
             : mipGrad
                 ? "PASS: native dynamically computed explicit texture gradients, four distinct levels and exact pixels"
             : mipLinear   ? "PASS: real explicit mip LOD linear interpolation and min/max clamp, 4-level view"
             : mipImplicit ? "PASS: native implicit derivative LOD, nonzero base mip view and sampler max clamp"
                           : "PASS: native explicit nearest mip LOD, four distinct levels and exact sampled pixels");
    else if (attachmentSample)
        line("PASS: native color attachment clear -> shader-read barrier -> separate render scope samples 288 magenta "
             "pixels");
    else if (mipmapped)
        line("PASS: native 4 mips x 16 layers, deferred whole-range clear, distinct subresource "
             "transfer/copy/blit/sync2/readback and level3 layer15 sample");
    else if (linear)
        line("PASS: native RGBA8 linear filtering, 288 bilinear sampled pixels including >100 interpolated colors");
    else if (sampled)
        line(separate ? "PASS: native separate 2D sampled image/sampler, uploaded four texels, 288 sampled pixels all "
                        "quadrants"
                      : "PASS: native combined sampler2D, uploaded four texels, 288 sampled pixels all quadrants");
    else if (relaxed)
        line("PASS: relaxed native uniform and push constant vec3 at byte 4, 288 red pixels");
    else if (side == 2048)
        line("PASS: real ordinary 2048x2048 framebuffer/viewport SPIR-V GPU draw, 1179648 red and 3014656 blue pixels");
    else
        line("PASS: standard stock-loader real SPIR-V triangle GPU draw, 288 red + 736 blue pixels");
    return 0;
}
