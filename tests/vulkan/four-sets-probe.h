// Four actual descriptor sets with repeated binding numbers across sets.
#include "shaders/four-sets-spirv.h"
static int four_sets_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                           VkCommandPool pool) {
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetDeviceProcAddr);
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
    LOAD(vkAllocateDescriptorSets);
    LOAD(vkUpdateDescriptorSets);
    LOAD(vkCreateShaderModule);
    LOAD(vkDestroyShaderModule);
    LOAD(vkCreatePipelineLayout);
    LOAD(vkDestroyPipelineLayout);
    LOAD(vkCreateComputePipelines);
    LOAD(vkDestroyPipeline);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkFreeCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdBindDescriptorSets);
    LOAD(vkCmdDispatch);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkBuffer buffers[4];
    VkDeviceMemory memories[4];
    VkMemoryPropertyFlags flags[4];
    void* maps[4];
    for (unsigned i = 0; i < 4; i++) {
        VkBufferCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                                 .size = 64,
                                 .usage =
                                     i < 2 ? VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT : VK_BUFFER_USAGE_STORAGE_BUFFER_BIT};
        CHECK(vkCreateBuffer(device, &ci, NULL, &buffers[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetBufferMemoryRequirements(device, buffers[i], &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) ||
                !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
            type++;
        CHECK(type < mp.memoryTypeCount);
        flags[i] = mp.memoryTypes[type].propertyFlags;
        VkMemoryDedicatedAllocateInfo dedicated = {.sType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO,
                                                   .buffer = buffers[i]};
        VkMemoryAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                                   .pNext = &dedicated,
                                   .allocationSize = req.size,
                                   .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &memories[i]) == VK_SUCCESS);
        CHECK(vkBindBufferMemory(device, buffers[i], memories[i], 0) == VK_SUCCESS);
        CHECK(vkMapMemory(device, memories[i], 0, VK_WHOLE_SIZE, 0, &maps[i]) == VK_SUCCESS);
        float* data = maps[i];
        for (unsigned j = 0; j < 16; j++)
            data[j] = j < 4 ? (float)(j + 1 + 10 * i) : -99.0f;
        if (!(flags[i] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[i], .size = VK_WHOLE_SIZE};
            CHECK(vkFlushMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
    }

    VkDescriptorSetLayout layouts[4];
    VkDescriptorSetLayoutBinding binding[4];
    for (unsigned i = 0; i < 4; ++i) {
        binding[i] = (VkDescriptorSetLayoutBinding){.binding = i < 2 ? 3 : 7,
                                                    .descriptorType = i < 2 ? VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER
                                                                            : VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                                    .descriptorCount = 1,
                                                    .stageFlags = VK_SHADER_STAGE_COMPUTE_BIT};
        VkDescriptorSetLayoutCreateInfo ci = {
            .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &binding[i]};
        CHECK(vkCreateDescriptorSetLayout(device, &ci, NULL, &layouts[i]) == VK_SUCCESS);
    }
    VkDescriptorPoolSize sizes[2] = {{VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 2}, {VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 2}};
    VkDescriptorPoolCreateInfo pi = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, .maxSets = 4, .poolSizeCount = 2, .pPoolSizes = sizes};
    VkDescriptorPool descriptorPool;
    CHECK(vkCreateDescriptorPool(device, &pi, NULL, &descriptorPool) == VK_SUCCESS);
    VkDescriptorSet sets[4];
    VkDescriptorSetAllocateInfo si = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                      .descriptorPool = descriptorPool,
                                      .descriptorSetCount = 4,
                                      .pSetLayouts = layouts};
    CHECK(vkAllocateDescriptorSets(device, &si, sets) == VK_SUCCESS);
    VkDescriptorBufferInfo infos[4];
    VkWriteDescriptorSet writes[4];
    for (unsigned i = 0; i < 4; ++i) {
        infos[i] = (VkDescriptorBufferInfo){buffers[i], 0, 16};
        writes[i] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                           .dstSet = sets[i],
                                           .dstBinding = binding[i].binding,
                                           .descriptorCount = 1,
                                           .descriptorType = binding[i].descriptorType,
                                           .pBufferInfo = &infos[i]};
    }
    vkUpdateDescriptorSets(device, 4, writes, 0, NULL);
    VkPipelineLayoutCreateInfo li = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 4, .pSetLayouts = layouts};
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &li, NULL, &layout) == VK_SUCCESS);
    VkShaderModuleCreateInfo mi = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = sizeof(four_sets_compute),
                                   .pCode = four_sets_compute};
    VkShaderModule shader;
    CHECK(vkCreateShaderModule(device, &mi, NULL, &shader) == VK_SUCCESS);
    VkComputePipelineCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                                      .stage = {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                .stage = VK_SHADER_STAGE_COMPUTE_BIT,
                                                .module = shader,
                                                .pName = "main"},
                                      .layout = layout,
                                      .basePipelineIndex = -1};
    VkPipeline pipeline;
    CHECK(vkCreateComputePipelines(device, VK_NULL_HANDLE, 1, &ci, NULL, &pipeline) == VK_SUCCESS);
    VkCommandBufferAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkCommandBuffer cmd;
    CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
    // Bind the nonzero suffix first, then the prefix, and replace one
    // middle slot without disturbing any other slot for the same layout.
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 2, 2, &sets[2], 0, NULL);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 2, sets, 0, NULL);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 1, 1, &sets[1], 0, NULL);
    vkCmdDispatch(cmd, 1, 1, 1);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    for (unsigned i = 0; i < 4; ++i) {
        if (!(flags[i] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[i], .size = VK_WHOLE_SIZE};
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
        float* data = maps[i];
        for (unsigned j = 0; j < 16; ++j)
            CHECK(data[j] == (j < 4 ? (i == 3 ? (float)(34 + 4 * j) : (float)(j + 1 + 10 * i)) : -99.0f));
    }
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyShaderModule(device, shader, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyDescriptorPool(device, descriptorPool, NULL);
    for (unsigned i = 0; i < 4; ++i) {
        vkDestroyDescriptorSetLayout(device, layouts[i], NULL);
        vkUnmapMemory(device, memories[i]);
        vkDestroyBuffer(device, buffers[i], NULL);
        vkFreeMemory(device, memories[i], NULL);
    }
    line("PASS: four native descriptor sets, partial rebind, two uniform inputs and storage input/output GPU readback, "
         "guards intact");
    return 0;
}
