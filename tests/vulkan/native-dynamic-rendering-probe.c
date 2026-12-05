// Native-only capability/lowering diagnostic. Does NOT advertise any guest
// dynamic-rendering API or bypass guest registry dependencies.
#include "shaders/triangle-spirv.h"
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <vulkan/vulkan.h>
#define CHECK(c)                                                                                                       \
    do {                                                                                                               \
        if (!(c)) {                                                                                                    \
            fprintf(stderr, "FAIL: %s\n", #c);                                                                         \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)

static uint32_t memory_type(VkPhysicalDeviceMemoryProperties* properties, uint32_t bits, VkMemoryPropertyFlags flags) {
    for (uint32_t i = 0; i < properties->memoryTypeCount; i++)
        if ((bits & (1u << i)) && (properties->memoryTypes[i].propertyFlags & flags) == flags)
            return i;
    return UINT32_MAX;
}

int main(int argc, char** argv) {
    CHECK(argc == 2 || (argc == 3 && !strcmp(argv[2], "--khr")));
    int khr = argc == 3;
    void* icd = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    CHECK(icd);
    PFN_vkGetInstanceProcAddr get = (PFN_vkGetInstanceProcAddr)dlsym(icd, "vk_icdGetInstanceProcAddr");
    CHECK(get);
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)get(NULL, "vkCreateInstance");
    CHECK(create);
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO,
                             .apiVersion = khr ? VK_API_VERSION_1_1 : VK_API_VERSION_1_3};
    VkInstanceCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app};
    VkInstance instance;
    CHECK(create(&ci, NULL, &instance) == VK_SUCCESS);
#define I(name)                                                                                                        \
    PFN_##name name = (PFN_##name)get(instance, #name);                                                                \
    CHECK(name)
    I(vkEnumeratePhysicalDevices);
    I(vkEnumerateDeviceExtensionProperties);
    I(vkGetPhysicalDeviceFeatures2);
    I(vkGetPhysicalDeviceMemoryProperties);
    I(vkGetPhysicalDeviceQueueFamilyProperties);
    I(vkGetPhysicalDeviceProperties);
    I(vkCreateDevice);
    I(vkGetDeviceProcAddr);
    I(vkDestroyInstance);
    VkPhysicalDevice physical;
    uint32_t count = 1;
    CHECK(vkEnumeratePhysicalDevices(instance, &count, &physical) == VK_SUCCESS && count == 1);
    VkPhysicalDeviceProperties props;
    vkGetPhysicalDeviceProperties(physical, &props);
    CHECK(props.apiVersion >= app.apiVersion);
    const char* extensions[] = {VK_KHR_CREATE_RENDERPASS_2_EXTENSION_NAME, VK_KHR_DEPTH_STENCIL_RESOLVE_EXTENSION_NAME,
                                VK_KHR_DYNAMIC_RENDERING_EXTENSION_NAME};
    if (khr) {
        CHECK(vkEnumerateDeviceExtensionProperties(physical, NULL, &count, NULL) == VK_SUCCESS && count <= 512);
        VkExtensionProperties list[512];
        CHECK(vkEnumerateDeviceExtensionProperties(physical, NULL, &count, list) == VK_SUCCESS);
        for (unsigned i = 0; i < 3; i++) {
            int found = 0;
            for (uint32_t j = 0; j < count; j++)
                found |= !strcmp(extensions[i], list[j].extensionName);
            CHECK(found);
        }
    }
    VkPhysicalDeviceDynamicRenderingFeatures dynamic = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES};
    VkPhysicalDeviceFeatures2 features = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, .pNext = &dynamic};
    vkGetPhysicalDeviceFeatures2(physical, &features);
    CHECK(dynamic.dynamicRendering == VK_TRUE);
    VkQueueFamilyProperties queues[32];
    count = 32;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &count, queues);
    uint32_t family = 0;
    while (family < count && !(queues[family].queueFlags & VK_QUEUE_GRAPHICS_BIT))
        family++;
    CHECK(family < count);
    float priority = 1;
    VkDeviceQueueCreateInfo qi = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                  .queueFamilyIndex = family,
                                  .queueCount = 1,
                                  .pQueuePriorities = &priority};
    VkDeviceCreateInfo di = {.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                             .pNext = &dynamic,
                             .queueCreateInfoCount = 1,
                             .pQueueCreateInfos = &qi,
                             .enabledExtensionCount = khr ? 3 : 0,
                             .ppEnabledExtensionNames = khr ? extensions : NULL};
    VkDevice device;
    CHECK(vkCreateDevice(physical, &di, NULL, &device) == VK_SUCCESS);
#define D(name)                                                                                                        \
    PFN_##name name = (PFN_##name)vkGetDeviceProcAddr(device, #name);                                                  \
    CHECK(name)
    D(vkGetDeviceQueue);
    D(vkCreateImage);
    D(vkGetImageMemoryRequirements);
    D(vkAllocateMemory);
    D(vkBindImageMemory);
    D(vkCreateImageView);
    D(vkCreateBuffer);
    D(vkGetBufferMemoryRequirements);
    D(vkBindBufferMemory);
    D(vkCreateShaderModule);
    D(vkCreatePipelineLayout);
    D(vkCreateGraphicsPipelines);
    D(vkCreateCommandPool);
    D(vkAllocateCommandBuffers);
    D(vkBeginCommandBuffer);
    D(vkEndCommandBuffer);
    D(vkCmdPipelineBarrier);
    D(vkCmdBindPipeline);
    D(vkCmdDraw);
    D(vkCmdCopyImageToBuffer);
    D(vkQueueSubmit);
    D(vkQueueWaitIdle);
    D(vkMapMemory);
    D(vkInvalidateMappedMemoryRanges);
    D(vkUnmapMemory);
    D(vkDestroyPipeline);
    D(vkDestroyPipelineLayout);
    D(vkDestroyShaderModule);
    D(vkDestroyCommandPool);
    D(vkDestroyImageView);
    D(vkDestroyImage);
    D(vkDestroyBuffer);
    D(vkFreeMemory);
    D(vkDestroyDevice);
    PFN_vkCmdBeginRendering beginRendering =
        (PFN_vkCmdBeginRendering)vkGetDeviceProcAddr(device, khr ? "vkCmdBeginRenderingKHR" : "vkCmdBeginRendering");
    PFN_vkCmdEndRendering endRendering =
        (PFN_vkCmdEndRendering)vkGetDeviceProcAddr(device, khr ? "vkCmdEndRenderingKHR" : "vkCmdEndRendering");
    CHECK(beginRendering && endRendering);
    VkPhysicalDeviceMemoryProperties memory;
    vkGetPhysicalDeviceMemoryProperties(physical, &memory);
    VkFormat format = VK_FORMAT_R8G8B8A8_UNORM;
    VkImageCreateInfo imageInfo = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                                   .imageType = VK_IMAGE_TYPE_2D,
                                   .format = format,
                                   .extent = {32, 32, 1},
                                   .mipLevels = 1,
                                   .arrayLayers = 1,
                                   .samples = VK_SAMPLE_COUNT_1_BIT,
                                   .usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT};
    VkImage image;
    CHECK(vkCreateImage(device, &imageInfo, NULL, &image) == VK_SUCCESS);
    VkMemoryRequirements req;
    vkGetImageMemoryRequirements(device, image, &req);
    VkMemoryAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                               .allocationSize = req.size,
                               .memoryTypeIndex =
                                   memory_type(&memory, req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)};
    CHECK(ai.memoryTypeIndex != UINT32_MAX);
    VkDeviceMemory imageMemory;
    CHECK(vkAllocateMemory(device, &ai, NULL, &imageMemory) == VK_SUCCESS);
    CHECK(vkBindImageMemory(device, image, imageMemory, 0) == VK_SUCCESS);
    VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    VkImageViewCreateInfo viewInfo = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                      .image = image,
                                      .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                      .format = format,
                                      .subresourceRange = range};
    VkImageView view;
    CHECK(vkCreateImageView(device, &viewInfo, NULL, &view) == VK_SUCCESS);
    VkBufferCreateInfo bi = {
        .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = 4096, .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    VkBuffer buffer;
    CHECK(vkCreateBuffer(device, &bi, NULL, &buffer) == VK_SUCCESS);
    vkGetBufferMemoryRequirements(device, buffer, &req);
    ai.allocationSize = req.size;
    ai.memoryTypeIndex = memory_type(&memory, req.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT);
    CHECK(ai.memoryTypeIndex != UINT32_MAX);
    VkDeviceMemory readback;
    CHECK(vkAllocateMemory(device, &ai, NULL, &readback) == VK_SUCCESS);
    CHECK(vkBindBufferMemory(device, buffer, readback, 0) == VK_SUCCESS);
    VkShaderModule shaders[2];
    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = sizeof(triangle_vert),
                                   .pCode = triangle_vert};
    CHECK(vkCreateShaderModule(device, &sm, NULL, &shaders[0]) == VK_SUCCESS);
    sm.codeSize = sizeof(triangle_frag);
    sm.pCode = triangle_frag;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &shaders[1]) == VK_SUCCESS);
    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .module = shaders[0],
                                                  .pName = "main"},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .module = shaders[1],
                                                  .pName = "main"}};
    VkPipelineLayoutCreateInfo li = {.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &li, NULL, &layout) == VK_SUCCESS);
    VkPipelineVertexInputStateCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo ia = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                 .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport viewport = {.width = 32, .height = 32, .maxDepth = 1};
    VkRect2D rect = {.extent = {32, 32}};
    VkPipelineViewportStateCreateInfo vp = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                            .viewportCount = 1,
                                            .pViewports = &viewport,
                                            .scissorCount = 1,
                                            .pScissors = &rect};
    VkPipelineRasterizationStateCreateInfo rs = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                                                 .lineWidth = 1};
    VkPipelineMultisampleStateCreateInfo ms = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                               .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
    VkPipelineColorBlendAttachmentState attachment = {.colorWriteMask = 15};
    VkPipelineColorBlendStateCreateInfo blend = {.sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO,
                                                 .attachmentCount = 1,
                                                 .pAttachments = &attachment};
    VkPipelineRenderingCreateInfo rendering = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO,
                                               .colorAttachmentCount = 1,
                                               .pColorAttachmentFormats = &format};
    VkGraphicsPipelineCreateInfo pipelineInfo = {.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                                                 .pNext = &rendering,
                                                 .stageCount = 2,
                                                 .pStages = stages,
                                                 .pVertexInputState = &vi,
                                                 .pInputAssemblyState = &ia,
                                                 .pViewportState = &vp,
                                                 .pRasterizationState = &rs,
                                                 .pMultisampleState = &ms,
                                                 .pColorBlendState = &blend,
                                                 .layout = layout,
                                                 .basePipelineIndex = -1};
    VkPipeline pipeline;
    CHECK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &pipelineInfo, NULL, &pipeline) == VK_SUCCESS);
    VkCommandPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
    VkCommandPool pool;
    CHECK(vkCreateCommandPool(device, &pi, NULL, &pool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo ca = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBuffer cmd;
    CHECK(vkAllocateCommandBuffers(device, &ca, &cmd) == VK_SUCCESS);
    VkCommandBufferBeginInfo cb = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkBeginCommandBuffer(cmd, &cb) == VK_SUCCESS);
    VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                    .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                    .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                    .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                    .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .image = image,
                                    .subresourceRange = range};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    VkRenderingAttachmentInfo color = {.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                                       .imageView = view,
                                       .imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                       .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                       .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                       .clearValue.color.float32 = {0, 0, 1, 1}};
    VkRenderingInfo ri = {.sType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                          .renderArea = rect,
                          .layerCount = 1,
                          .colorAttachmentCount = 1,
                          .pColorAttachments = &color};
    beginRendering(cmd, &ri);
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
    vkCmdDraw(cmd, 3, 1, 0, 0);
    endRendering(cmd);
    barrier.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
    barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    barrier.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL,
                         0, NULL, 1, &barrier);
    VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, .imageExtent = {32, 32, 1}};
    vkCmdCopyImageToBuffer(cmd, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buffer, 1, &copy);
    VkMemoryBarrier host = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                            .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                            .dstAccessMask = VK_ACCESS_HOST_READ_BIT};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &host, 0, NULL, 0,
                         NULL);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkQueue queue;
    vkGetDeviceQueue(device, family, 0, &queue);
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    void* mapped;
    CHECK(vkMapMemory(device, readback, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS);
    if (!(memory.memoryTypes[ai.memoryTypeIndex].propertyFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange mappedRange = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = readback, .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mappedRange) == VK_SUCCESS);
    }
    unsigned red = 0, blue = 0;
    for (unsigned i = 0; i < 1024; i++) {
        uint32_t pixel = ((uint32_t*)mapped)[i];
        red += pixel == 0xff0000ff;
        blue += pixel == 0xffff0000;
    }
    CHECK(red == 288 && blue == 736);
    printf("PASS: native %s dynamic rendering, null renderPass pipeline, %u red + %u blue GPU pixels\n",
           khr ? "KHR dependency chain at API 1.1" : "core 1.3", red, blue);
    vkUnmapMemory(device, readback);
    vkDestroyCommandPool(device, pool, NULL);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyShaderModule(device, shaders[0], NULL);
    vkDestroyShaderModule(device, shaders[1], NULL);
    vkDestroyImageView(device, view, NULL);
    vkDestroyImage(device, image, NULL);
    vkDestroyBuffer(device, buffer, NULL);
    vkFreeMemory(device, imageMemory, NULL);
    vkFreeMemory(device, readback, NULL);
    vkDestroyDevice(device, NULL);
    vkDestroyInstance(instance, NULL);
    dlclose(icd);
    return 0;
}
