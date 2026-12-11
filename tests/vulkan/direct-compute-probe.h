// Actual native compute shader, explicit descriptor and checked readback.
// This fixture has no software shader execution fallback.
#include "shaders/compute-spirv.h"
_Static_assert(sizeof(VkComputePipelineCreateInfo) == 96, "LP64 compute pipeline");
_Static_assert(offsetof(VkComputePipelineCreateInfo, stage) == 24, "compute stage offset");

static int run_compute(PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkQueue queue, uint32_t family,
                       const struct api* api, const VkPhysicalDeviceMemoryProperties* mp, VkDeviceSize atom,
                       unsigned seed, int alt) {
    LOAD(vkCreateShaderModule);
    LOAD(vkDestroyShaderModule);
    LOAD(vkCreateDescriptorSetLayout);
    LOAD(vkDestroyDescriptorSetLayout);
    LOAD(vkCreateDescriptorPool);
    LOAD(vkDestroyDescriptorPool);
    LOAD(vkAllocateDescriptorSets);
    LOAD(vkUpdateDescriptorSets);
    LOAD(vkCreatePipelineLayout);
    LOAD(vkDestroyPipelineLayout);
    LOAD(vkCreateComputePipelines);
    LOAD(vkDestroyPipeline);
    LOAD(vkCreateCommandPool);
    LOAD(vkDestroyCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdBindDescriptorSets);
    LOAD(vkCmdDispatch);
    LOAD(vkCmdDispatchIndirect);
    LOAD(vkCmdPushConstants);
    LOAD(vkCmdCopyBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkFlushMappedMemoryRanges);
    LOAD(vkInvalidateMappedMemoryRanges);

    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = sizeof(unsupported_compute_local_size),
                                   .pCode = unsupported_compute_local_size};
    VkShaderModule shader = 0;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &shader) == VK_ERROR_FEATURE_NOT_PRESENT && !shader);
    sm.pCode = unsupported_compute_workgroup_size;
    sm.codeSize = sizeof(unsupported_compute_workgroup_size);
    CHECK(vkCreateShaderModule(device, &sm, NULL, &shader) == VK_ERROR_FEATURE_NOT_PRESENT && !shader);
    sm.pCode = alt ? storage_compute_alt : storage_compute;
    sm.codeSize = alt ? sizeof(storage_compute_alt) : sizeof(storage_compute);
    CHECK(vkCreateShaderModule(device, &sm, NULL, &shader) == VK_SUCCESS && shader);
    VkDescriptorSetLayoutBinding binding = {.binding = alt ? 3 : 2,
                                            .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                            .descriptorCount = 1,
                                            .stageFlags = VK_SHADER_STAGE_COMPUTE_BIT};
    VkDescriptorSetLayoutCreateInfo di = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &binding};
    VkDescriptorSetLayout setLayout = 0;
    CHECK(vkCreateDescriptorSetLayout(device, &di, NULL, &setLayout) == VK_SUCCESS);
    VkPipelineLayoutCreateInfo li = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &setLayout};
    VkPushConstantRange pr = {VK_SHADER_STAGE_COMPUTE_BIT, 0, 32};
    if (alt) {
        li.pushConstantRangeCount = 1;
        li.pPushConstantRanges = &pr;
    }
    uint32_t push[8] = {7, 5, 3, 2, 11, 11, 11, 11};
    VkPipelineLayout layout = 0;
    CHECK(vkCreatePipelineLayout(device, &li, NULL, &layout) == VK_SUCCESS);
    VkComputePipelineCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                                      .stage = {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                .stage = VK_SHADER_STAGE_COMPUTE_BIT,
                                                .module = shader,
                                                .pName = "main"},
                                      .layout = layout,
                                      .basePipelineIndex = -1};
    VkPipeline pipeline = 0;
    pi.stage.pName = "missing";
    CHECK(vkCreateComputePipelines(device, 0, 1, &pi, NULL, &pipeline) != VK_SUCCESS && !pipeline);
    pi.stage.pName = "main";
    CHECK(vkCreateComputePipelines(device, 0, 1, &pi, NULL, (VkPipeline*)(uintptr_t)1) != VK_SUCCESS);
    CHECK(vkCreateComputePipelines(device, 0, 1, &pi, NULL, &pipeline) == VK_SUCCESS && pipeline);
    vkDestroyShaderModule(device, shader, NULL);
    VkDescriptorPoolSize ps = {VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 1};
    VkDescriptorPoolCreateInfo dpi = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, .maxSets = 1, .poolSizeCount = 1, .pPoolSizes = &ps};
    VkDescriptorPool pool = 0;
    CHECK(vkCreateDescriptorPool(device, &dpi, NULL, &pool) == VK_SUCCESS);
    VkDescriptorSetAllocateInfo dai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                       .descriptorPool = pool,
                                       .descriptorSetCount = 1,
                                       .pSetLayouts = &setLayout};
    VkDescriptorSet set = 0;
    CHECK(vkAllocateDescriptorSets(device, &dai, &set) == VK_SUCCESS);

    // Float variant uses a coherent (or explicit noncoherent) CPU-visible
    // storage buffer; integer variant uses an unmapped GPU storage resource
    // with native transfer upload/readback in separate submissions.
    VkBufferUsageFlags use =
        VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    struct resource staging = {0}, gpu = {0}, indirect = {0};
    CHECK(make_resource_usage(api, device, mp, atom, 1,
                              alt ? VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT : use,
                              &staging) == 0);
    if (alt)
        CHECK(make_resource_usage(api, device, mp, atom, 0, use, &gpu) == 0);
    void* map = NULL;
    CHECK(vkMapMemory(device, staging.memory, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS);
    uint32_t* data = (uint32_t*)((unsigned char*)map + staging.bindOffset);
    VkMappedMemoryRange mapped = whole_range(&staging);
    CHECK(make_resource_usage(api, device, mp, atom, 1, VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT, &indirect) == 0);
    CHECK(indirect.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    void* indirectMap = NULL;
    CHECK(vkMapMemory(device, indirect.memory, 0, VK_WHOLE_SIZE, 0, &indirectMap) == VK_SUCCESS);
    VkDeviceSize argOffset = 16;
    VkDispatchIndirectCommand* arguments =
        (VkDispatchIndirectCommand*)((unsigned char*)indirectMap + indirect.bindOffset + argOffset);
    *arguments = (VkDispatchIndirectCommand){1, 1, 1};
    int coherent = (staging.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) != 0;
    VkDescriptorBufferInfo bi = {alt ? gpu.buffer : staging.buffer, 0, 16}; // shorter than reflected block
    VkWriteDescriptorSet write = {.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                  .dstSet = set,
                                  .dstBinding = binding.binding,
                                  .descriptorCount = 1,
                                  .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                  .pBufferInfo = &bi};
    vkUpdateDescriptorSets(device, 1, &write, 0, NULL);

    VkCommandPoolCreateInfo pci = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                                   .flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                                   .queueFamilyIndex = family};
    VkCommandPool cp = 0;
    CHECK(vkCreateCommandPool(device, &pci, NULL, &cp) == VK_SUCCESS);
    VkCommandBufferAllocateInfo cai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                       .commandPool = cp,
                                       .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                       .commandBufferCount = 1};
    VkCommandBuffer command = NULL;
    CHECK(vkAllocateCommandBuffers(device, &cai, &command) == VK_SUCCESS);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
    vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
    if (alt)
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(push), push);
    vkCmdDispatch(command, 1, 1, 1);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    bi.range = 48;
    vkUpdateDescriptorSets(device, 1, &write, 0, NULL);
    if (alt) {
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
        vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, 16, push);
        vkCmdDispatch(command, 1, 1, 1);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    }
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
    vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
    if (alt)
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(push), push);
    vkCmdDispatch(command, 2, 1, 1); // unsupported race-prone domain
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
    vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
    if (alt)
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(push), push);
    vkCmdDispatchIndirect(command, indirect.buffer, argOffset);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    arguments->x = 2; // mutate after recording, actual submit must reject
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    arguments->x = 1;
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
    vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
    if (alt)
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(push), push);
    vkCmdDispatchIndirect(command, indirect.buffer, argOffset);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    vkUnmapMemory(device, indirect.memory); // no live coherent staging at submit
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkMapMemory(device, indirect.memory, 0, VK_WHOLE_SIZE, 0, &indirectMap) == VK_SUCCESS);
    arguments = (VkDispatchIndirectCommand*)((unsigned char*)indirectMap + indirect.bindOffset + argOffset);
    *arguments = (VkDispatchIndirectCommand){1, 1, 1};
    VkBufferCopy copy = {.size = 64};
    for (int iteration = 0; iteration < 2; ++iteration) {
        for (unsigned i = 0; i < 16; ++i)
            data[i] = 0x9a9a0000u + i;
        if (alt)
            for (unsigned i = 0; i < 4; ++i)
                data[i] = i + 2 + iteration;
        else
            for (unsigned i = 0; i < 4; ++i)
                ((float*)data)[i] = (float)(i + 2 + iteration);
        if (!coherent)
            CHECK(vkFlushMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
        if (alt) {
            CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
            vkCmdCopyBuffer(command, staging.buffer, gpu.buffer, 1, &copy);
            CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
            CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        }
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
        vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
        if (alt) {
            push[0] = 7;
            for (unsigned i = 4; i < 8; ++i)
                push[i] = 11 + iteration;
            vkCmdPushConstants(command, layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, 16, push);
            vkCmdPushConstants(command, layout, VK_SHADER_STAGE_COMPUTE_BIT, 16, 16, &push[4]);
            push[0] = 0; // record-time snapshot, driver must not retain guest pointer
        }
        if (iteration)
            vkCmdDispatchIndirect(command, indirect.buffer, argOffset);
        else
            vkCmdDispatch(command, 1, 1, 1);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        if (alt) {
            CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
            vkCmdCopyBuffer(command, gpu.buffer, staging.buffer, 1, &copy);
            CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
            CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        }
        if (!coherent)
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
        const uint32_t factors[4] = {7, 5, 3, 2};
        for (unsigned i = 0; i < 4; ++i) {
            if (alt)
                CHECK(data[4 + i] == (i + 2 + iteration) * factors[i] + 11 + iteration);
            else
                CHECK(((float*)data)[4 + i] == (float)(i + 2 + iteration) * (i + 2) + 1);
        }
        for (unsigned i = 8; i < 16; ++i)
            CHECK(data[i] == 0x9a9a0000u + i);
    }
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
    vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
    if (alt)
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(push), push);
    vkCmdDispatch(command, 1, 1, 1);
    VkBufferCopy overlap = {.srcOffset = 16, .dstOffset = 128, .size = 16};
    vkCmdCopyBuffer(command, bi.buffer, staging.buffer, 1, &overlap);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) !=
          VK_SUCCESS); // same-command graphics/compute resource hazard outside slice
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
    vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
    if (alt)
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(push), push);
    vkCmdDispatch(command, 1, 1, 1);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    vkUpdateDescriptorSets(device, 1, &write, 0, NULL);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS);
    if (seed == 0)
        line(alt ? "PASS: real uint storage compute, GPU-only allocation and native transfer readback"
                 : "PASS: real float storage compute, mapped input/output and untouched sentinel");
    if (seed == 0 && alt)
        line("PASS: real compute push constants, partial writes and record-time snapshot");
    if (seed == 0)
        line("PASS: real native indirect dispatch, validated GPU-visible argument snapshot and mapping lifetime");
    if (seed == 4 && alt)
        return 0; // live compute objects/storage invalidate at owner teardown
    vkDestroyCommandPool(device, cp, NULL);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyDescriptorPool(device, pool, NULL);
    vkDestroyDescriptorSetLayout(device, setLayout, NULL);
    vkUnmapMemory(device, indirect.memory);
    api->destroyBuffer(device, indirect.buffer, NULL);
    api->freeMemory(device, indirect.memory, NULL);
    vkUnmapMemory(device, staging.memory);
    api->destroyBuffer(device, staging.buffer, NULL);
    api->freeMemory(device, staging.memory, NULL);
    if (alt) {
        api->destroyBuffer(device, gpu.buffer, NULL);
        api->freeMemory(device, gpu.memory, NULL);
    }
    return 0;
}
