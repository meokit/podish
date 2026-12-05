// Actual distinct uniform ranges; all static array elements consumed by
// the native compute shader. No allocation count/byte stress.
#include "shaders/descriptor-storage-minima-spirv.h"
#include "shaders/descriptor-uniform-minima-spirv.h"
static int descriptor_uniform_minima_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                                           VkCommandPool pool, unsigned count, bool storageInputs) {
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkGetPhysicalDeviceProperties);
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
    VkPhysicalDeviceProperties props;
    vkGetPhysicalDeviceProperties(physical, &props);
    CHECK(storageInputs
              ? ((count == 3 || count == 24) && props.limits.maxPerStageDescriptorStorageBuffers >= count + 1 &&
                 props.limits.maxDescriptorSetStorageBuffers >= count + 1)
              : ((count == 12 || count == 24 || count == 72) &&
                 props.limits.maxPerStageDescriptorUniformBuffers >= count &&
                 props.limits.maxDescriptorSetUniformBuffers >= count));
    uint32_t perSet = count / 3;
    VkDescriptorType inputType = storageInputs ? VK_DESCRIPTOR_TYPE_STORAGE_BUFFER : VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
    VkDeviceSize step =
        storageInputs ? props.limits.minStorageBufferOffsetAlignment : props.limits.minUniformBufferOffsetAlignment;
    CHECK(step && step <= 65536);
    if (step < 32)
        step = 32;
    VkDeviceSize bytes[2] = {(count + 2) * step, 64};
    VkBuffer buffers[2];
    VkDeviceMemory memory[2];
    VkMemoryPropertyFlags flags[2];
    float* maps[2];
    for (unsigned i = 0; i < 2; ++i) {
        VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                                 .size = bytes[i],
                                 .usage = i || storageInputs ? VK_BUFFER_USAGE_STORAGE_BUFFER_BIT
                                                             : VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT};
        CHECK(vkCreateBuffer(device, &bi, NULL, &buffers[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetBufferMemoryRequirements(device, buffers[i], &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) ||
                !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
            ++type;
        CHECK(type < mp.memoryTypeCount && req.size <= 8u * 1024 * 1024);
        flags[i] = mp.memoryTypes[type].propertyFlags;
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &memory[i]) == VK_SUCCESS);
        CHECK(vkBindBufferMemory(device, buffers[i], memory[i], 0) == VK_SUCCESS);
        CHECK(vkMapMemory(device, memory[i], 0, VK_WHOLE_SIZE, 0, (void**)&maps[i]) == VK_SUCCESS);
        for (unsigned j = 0; j < bytes[i] / 4; ++j)
            maps[i][j] = -99;
        if (!i)
            for (unsigned j = 0; j < count; ++j)
                for (unsigned ch = 0; ch < 4; ++ch)
                    maps[0][(j + 1) * step / 4 + ch] = (float)(3 * j + ch + 1);
        if (!(flags[i] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory[i], .size = VK_WHOLE_SIZE};
            CHECK(vkFlushMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
    }
    VkDescriptorSetLayout layouts[4];
    VkDescriptorSetLayoutBinding bindings[4];
    PFN_vkGetDescriptorSetLayoutSupportKHR supportQuery =
        (PFN_vkGetDescriptorSetLayoutSupportKHR)vkGetDeviceProcAddr(device, "vkGetDescriptorSetLayoutSupportKHR");
    CHECK(supportQuery);
    for (unsigned i = 0; i < 4; ++i) {
        bindings[i] =
            (VkDescriptorSetLayoutBinding){i == 3 ? 7 : 3, i == 3 ? VK_DESCRIPTOR_TYPE_STORAGE_BUFFER : inputType,
                                           i == 3 ? 1 : perSet, VK_SHADER_STAGE_COMPUTE_BIT, NULL};
        VkDescriptorSetLayoutCreateInfo li = {
            .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &bindings[i]};
        VkDescriptorSetLayoutSupport support = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_SUPPORT};
        supportQuery(device, &li, &support);
        CHECK(support.supported && vkCreateDescriptorSetLayout(device, &li, NULL, &layouts[i]) == VK_SUCCESS);
    }
#ifdef PODISH_VK_DIRECT_PROMOTED
    if (!storageInputs) {
        VkDescriptorSetLayoutBinding bad = bindings[0];
        bad.descriptorCount = props.limits.maxPerStageDescriptorUniformBuffers + 1;
        VkDescriptorSetLayoutCreateInfo li = {
            .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &bad};
        VkDescriptorSetLayoutSupport support = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_SUPPORT};
        supportQuery(device, &li, &support);
        CHECK(!support.supported);
        VkDescriptorSetLayout rejected = VK_NULL_HANDLE;
        CHECK(vkCreateDescriptorSetLayout(device, &li, NULL, &rejected) != VK_SUCCESS && !rejected);
        // Separate legal set layout, aggregate exceeds the advertised count.
        bad.descriptorCount = props.limits.maxDescriptorSetUniformBuffers - count + 1;
        bad.stageFlags = VK_SHADER_STAGE_VERTEX_BIT;
        VkDescriptorSetLayout extra;
        CHECK(vkCreateDescriptorSetLayout(device, &li, NULL, &extra) == VK_SUCCESS);
        VkDescriptorSetLayout tooMany[] = {layouts[0], layouts[1], layouts[2], extra};
        VkPipelineLayoutCreateInfo pli = {
            .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 4, .pSetLayouts = tooMany};
        VkPipelineLayout reject = VK_NULL_HANDLE;
        CHECK(vkCreatePipelineLayout(device, &pli, NULL, &reject) != VK_SUCCESS && !reject);
        vkDestroyDescriptorSetLayout(device, extra, NULL);
    }
#endif
    VkDescriptorPoolSize sizes[] = {{inputType, count + (storageInputs ? 1 : 0)},
                                    {VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 1}};
    VkDescriptorPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                     .maxSets = 4,
                                     .poolSizeCount = storageInputs ? 1 : 2,
                                     .pPoolSizes = sizes};
    VkDescriptorPool descriptorPool;
    CHECK(vkCreateDescriptorPool(device, &pi, NULL, &descriptorPool) == VK_SUCCESS);
    VkDescriptorSet sets[4];
    VkDescriptorSetAllocateInfo si = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                      .descriptorPool = descriptorPool,
                                      .descriptorSetCount = 4,
                                      .pSetLayouts = layouts};
    CHECK(vkAllocateDescriptorSets(device, &si, sets) == VK_SUCCESS);
    VkDescriptorBufferInfo infos[73];
    CHECK(count + 1 <= sizeof(infos) / sizeof(infos[0]));
    for (unsigned i = 0; i < count; ++i)
        infos[i] = (VkDescriptorBufferInfo){buffers[0], (i + 1) * step, 16};
    infos[count] = (VkDescriptorBufferInfo){buffers[1], 0, 16};
    VkWriteDescriptorSet writes[4];
    for (unsigned i = 0; i < 4; ++i)
        writes[i] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                           .dstSet = sets[i],
                                           .dstBinding = bindings[i].binding,
                                           .descriptorCount = bindings[i].descriptorCount,
                                           .descriptorType = bindings[i].descriptorType,
                                           .pBufferInfo = &infos[i * perSet]};
    vkUpdateDescriptorSets(device, 4, writes, 0, NULL);
    VkPipelineLayoutCreateInfo pli = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 4, .pSetLayouts = layouts};
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &pli, NULL, &layout) == VK_SUCCESS);
    VkShaderModuleCreateInfo mi = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = count == 12   ? sizeof(descriptor_uniform_12)
                                               : count == 24 ? sizeof(descriptor_uniform_24)
                                                             : sizeof(descriptor_uniform_72),
                                   .pCode = count == 12   ? descriptor_uniform_12
                                            : count == 24 ? descriptor_uniform_24
                                                          : descriptor_uniform_72};
    if (storageInputs) {
        mi.pCode = count == 3 ? descriptor_storage_3 : descriptor_storage_24;
        mi.codeSize = count == 3 ? sizeof(descriptor_storage_3) : sizeof(descriptor_storage_24);
    }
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
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 4, sets, 0, NULL);
    vkCmdDispatch(cmd, 1, 1, 1);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    for (unsigned i = 0; i < 2; ++i) {
        if (!(flags[i] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memory[i], .size = VK_WHOLE_SIZE};
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
        for (unsigned j = 0; j < bytes[i] / 4; ++j) {
            float expected = -99;
            if (i && j < 4) {
                expected = 0;
                for (unsigned k = 0; k < count; ++k)
                    expected += (float)((k + 1) * (3 * k + j + 1));
            } else if (!i && j / (step / 4) >= 1 && j / (step / 4) <= count && j % (step / 4) < 4)
                expected = (float)(3 * (j / (step / 4) - 1) + j % (step / 4) + 1);
            CHECK(maps[i][j] == expected);
        }
    }
    vkFreeCommandBuffers(device, pool, 1, &cmd);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyShaderModule(device, shader, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyDescriptorPool(device, descriptorPool, NULL);
    for (unsigned i = 0; i < 4; ++i)
        vkDestroyDescriptorSetLayout(device, layouts[i], NULL);
    for (unsigned i = 0; i < 2; ++i) {
        vkUnmapMemory(device, memory[i]);
        vkDestroyBuffer(device, buffers[i], NULL);
        vkFreeMemory(device, memory[i], NULL);
    }
    if (storageInputs)
        line(count == 3
                 ? "PASS: four active native storage buffer descriptors, weighted readback and guards"
                 : "PASS: twenty-five active native storage buffer descriptors, distinct aligned ranges, all guards");
    else
        line(count == 12
                 ? "PASS: 12 distinct native uniform descriptor ranges, three sets + output, weighted GPU readback "
                   "and guards"
             : count == 24 ? "PASS: 24 distinct native uniform descriptor ranges, three sets + output, weighted GPU "
                             "readback and guards"
                           : "PASS: 72 distinct native uniform descriptor ranges, three sets + output, weighted GPU "
                             "readback and guards");
    return 0;
}
