// Genuine GPU multi-invocation compute. Both the reflected array range
// and the actual dispatch grid are bounded by the reviewed host policy.
#include "shaders/compute-bounded-loop-spirv.h"
#include "shaders/compute-selection-spirv.h"
#include "shaders/compute-wide-spirv.h"
#include "shaders/multi-invocation-spirv.h"
#include "shaders/workgroup-reduction-spirv.h"
static int multi_invocation_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                                  VkCommandPool pool) {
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
    VkPhysicalDeviceProperties pp;
    vkGetPhysicalDeviceProperties(physical, &pp);
    CHECK(pp.limits.maxComputeWorkGroupInvocations == 128);
    CHECK(pp.limits.maxComputeSharedMemorySize == 1024);
    CHECK(pp.limits.maxComputeWorkGroupSize[0] == 16 && pp.limits.maxComputeWorkGroupSize[1] == 8);
    VkDeviceSize alignment = pp.limits.minStorageBufferOffsetAlignment;
    CHECK(alignment && alignment <= 65536);
    uint32_t offset = alignment < 16 ? 16 : (uint32_t)alignment, size = offset + 256 * 4 + 32;
    VkBuffer buffers[2];
    VkDeviceMemory memories[2];
    VkMemoryPropertyFlags flags[2];
    uint32_t* maps[2];
    for (unsigned i = 0; i < 2; ++i) {
        VkBufferCreateInfo bi = {
            .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = size, .usage = VK_BUFFER_USAGE_STORAGE_BUFFER_BIT};
        CHECK(vkCreateBuffer(device, &bi, NULL, &buffers[i]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetBufferMemoryRequirements(device, buffers[i], &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) ||
                !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)))
            ++type;
        CHECK(type < mp.memoryTypeCount);
        flags[i] = mp.memoryTypes[type].propertyFlags;
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &memories[i]) == VK_SUCCESS);
        CHECK(vkBindBufferMemory(device, buffers[i], memories[i], 0) == VK_SUCCESS);
        CHECK(vkMapMemory(device, memories[i], 0, VK_WHOLE_SIZE, 0, (void**)&maps[i]) == VK_SUCCESS);
    }
    VkDescriptorSetLayoutBinding bindings[2] = {
        {0, VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL},
        {1, VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 1, VK_SHADER_STAGE_COMPUTE_BIT, NULL}};
    VkDescriptorSetLayoutCreateInfo si = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 2, .pBindings = bindings};
    VkDescriptorSetLayout setLayout;
    CHECK(vkCreateDescriptorSetLayout(device, &si, NULL, &setLayout) == VK_SUCCESS);
    VkDescriptorPoolSize ps = {VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 2};
    VkDescriptorPoolCreateInfo pi = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, .maxSets = 1, .poolSizeCount = 1, .pPoolSizes = &ps};
    VkDescriptorPool descriptors;
    CHECK(vkCreateDescriptorPool(device, &pi, NULL, &descriptors) == VK_SUCCESS);
    VkDescriptorSetAllocateInfo dai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                       .descriptorPool = descriptors,
                                       .descriptorSetCount = 1,
                                       .pSetLayouts = &setLayout};
    VkDescriptorSet set;
    CHECK(vkAllocateDescriptorSets(device, &dai, &set) == VK_SUCCESS);
    VkDescriptorBufferInfo infos[2] = {{buffers[0], offset, 256}, {buffers[1], offset, 256}};
    VkWriteDescriptorSet writes[2];
    for (unsigned i = 0; i < 2; ++i)
        writes[i] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                           .dstSet = set,
                                           .dstBinding = i,
                                           .descriptorCount = 1,
                                           .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                           .pBufferInfo = &infos[i]};
    vkUpdateDescriptorSets(device, 2, writes, 0, NULL);
    VkPipelineLayoutCreateInfo pli = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &setLayout};
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &pli, NULL, &layout) == VK_SUCCESS);
    const struct {
        const uint32_t* code;
        size_t size;
        uint32_t x, y, used;
    } cases[] = {{compute_global_x, sizeof(compute_global_x), 3, 1, 24},
                 {compute_local_xy, sizeof(compute_local_xy), 1, 1, 16},
                 {compute_global_xy, sizeof(compute_global_xy), 2, 2, 64},
                 {workgroup_reduction, sizeof(workgroup_reduction), 3, 1, 24},
                 {workgroup_pingpong, sizeof(workgroup_pingpong), 2, 2, 64},
                 {compute_selection, sizeof(compute_selection), 3, 1, 24},
                 {compute_bounded_loop, sizeof(compute_bounded_loop), 3, 1, 24},
                 {compute_bounded_loop_storage, sizeof(compute_bounded_loop_storage), 3, 1, 24},
                 {compute_wide, sizeof(compute_wide), 2, 1, 256},
                 {compute_wide_shared, sizeof(compute_wide_shared), 2, 1, 256}};
#ifdef PODISH_VK_DIRECT_PROMOTED
    const struct {
        const uint32_t* code;
        size_t size;
    } rejected[] = {{compute_unsafe_index, sizeof(compute_unsafe_index)},
                    {compute_unsafe_store, sizeof(compute_unsafe_store)},
                    {compute_unsafe_mixed, sizeof(compute_unsafe_mixed)},
                    {workgroup_reduction_no_barrier, sizeof(workgroup_reduction_no_barrier)},
                    {workgroup_reduction_race, sizeof(workgroup_reduction_race)},
                    {workgroup_reduction_constant_store, sizeof(workgroup_reduction_constant_store)},
                    {workgroup_reduction_memory_only, sizeof(workgroup_reduction_memory_only)},
                    {workgroup_reduction_conditional_barrier, sizeof(workgroup_reduction_conditional_barrier)},
                    {compute_selection_unsafe_join, sizeof(compute_selection_unsafe_join)},
                    {compute_selection_unsafe_write, sizeof(compute_selection_unsafe_write)},
                    {compute_bounded_loop_unsafe_bound, sizeof(compute_bounded_loop_unsafe_bound)},
                    {compute_bounded_loop_unsafe_step, sizeof(compute_bounded_loop_unsafe_step)},
                    {compute_bounded_loop_unsafe_data_bound, sizeof(compute_bounded_loop_unsafe_data_bound)},
                    {compute_bounded_loop_unsafe_counter, sizeof(compute_bounded_loop_unsafe_counter)},
                    {compute_bounded_loop_unsafe_index, sizeof(compute_bounded_loop_unsafe_index)},
                    {compute_wide_unsafe_array, sizeof(compute_wide_unsafe_array)},
                    {compute_wide_unsafe_small, sizeof(compute_wide_unsafe_small)},
                    {compute_wide_unsafe_shared, sizeof(compute_wide_unsafe_shared)}};
    for (unsigned i = 0; i < sizeof(rejected) / sizeof(rejected[0]); ++i) {
        VkShaderModuleCreateInfo mi = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                       .codeSize = rejected[i].size,
                                       .pCode = rejected[i].code};
        VkShaderModule invalid = VK_NULL_HANDLE;
        CHECK(vkCreateShaderModule(device, &mi, NULL, &invalid) == VK_ERROR_FEATURE_NOT_PRESENT && !invalid);
    }
#endif
    for (unsigned mode = 0; mode < sizeof(cases) / sizeof(cases[0]); ++mode) {
        const uint32_t guard = 0xa1b2c3d4;
        unsigned elements = mode >= 8 ? 256 : 64;
        infos[0].range = infos[1].range = elements * 4;
        vkUpdateDescriptorSets(device, 2, writes, 0, NULL);
        for (unsigned b = 0; b < 2; ++b) {
            for (unsigned j = 0; j < size / 4; ++j)
                maps[b][j] = guard;
            if (b == 0)
                for (unsigned j = 0; j < elements; ++j)
                    maps[b][offset / 4 + j] = 11 * j + 3 + mode;
            if (b == 1 && mode >= 5 && mode < 8)
                for (unsigned j = 0; j < 64; ++j)
                    maps[b][offset / 4 + j] = 1000 + j;
            if (!(flags[b] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
                VkMappedMemoryRange range = {
                    .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[b], .size = VK_WHOLE_SIZE};
                CHECK(vkFlushMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
            }
        }
        VkShaderModuleCreateInfo mi = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                       .codeSize = cases[mode].size,
                                       .pCode = cases[mode].code};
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
        CHECK(vkCreateComputePipelines(device, 0, 1, &ci, NULL, &pipeline) == VK_SUCCESS);
        vkDestroyShaderModule(device, shader, NULL);
        VkCommandBufferAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
        VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        VkCommandBuffer cmd;
#ifdef PODISH_VK_DIRECT_PROMOTED
        // Reject excess/overlapping grid, short descriptor, aliased writer.
        for (unsigned invalid = 0; invalid < 3; ++invalid) {
            if (invalid == 1) {
                infos[1].range = elements * 2;
                vkUpdateDescriptorSets(device, 1, &writes[1], 0, NULL);
            }
            if (invalid == 2) {
                infos[1].range = elements * 4;
                infos[1].buffer = buffers[0];
                vkUpdateDescriptorSets(device, 1, &writes[1], 0, NULL);
            }
            CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
            CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
            vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
            vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
            vkCmdDispatch(cmd,
                          invalid == 0 ? (mode >= 8                             ? 1
                                          : mode == 0 || mode == 3 || mode >= 5 ? 9
                                          : mode == 1                           ? 2
                                                                                : 3)
                                       : cases[mode].x,
                          invalid == 0 ? (mode >= 8 ? 2 : 1) : cases[mode].y, 1);
            CHECK(vkEndCommandBuffer(cmd) != VK_SUCCESS);
            vkFreeCommandBuffers(device, pool, 1, &cmd);
        }
        infos[1].buffer = buffers[1];
        vkUpdateDescriptorSets(device, 1, &writes[1], 0, NULL);
#endif
        CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, NULL);
        vkCmdDispatch(cmd, cases[mode].x, cases[mode].y, 1);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        for (unsigned b = 0; b < 2; ++b) {
            if (!(flags[b] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
                VkMappedMemoryRange range = {
                    .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[b], .size = VK_WHOLE_SIZE};
                CHECK(vkInvalidateMappedMemoryRanges(device, 1, &range) == VK_SUCCESS);
            }
            for (unsigned j = 0; j < size / 4; ++j) {
                uint32_t expected = guard;
                if (j >= offset / 4) {
                    unsigned k = j - offset / 4;
                    if (b == 0 && k < elements)
                        expected = 11 * k + 3 + mode;
                    else if (b == 1 && mode >= 5 && mode < 8 && k < 64) {
                        expected = 1000 + k;
                        uint32_t v = 11 * k + 3 + mode;
                        if (k < cases[mode].used) {
                            if (mode == 5) {
                                if ((k & 1) == 0)
                                    expected = v % 3 == 0 ? v * 2 + 3 : v + 7;
                                else if ((k & 3) == 1)
                                    expected += v * 3;
                            } else if (mode == 6) {
                                for (unsigned j = 0; j < 5; ++j)
                                    v = v * 3 + j + 1;
                                if ((k & 1) == 0)
                                    expected = v;
                                else if ((k & 3) == 1)
                                    expected += v;
                            } else
                                expected += v * 10;
                        }
                    } else if (b == 1 && k < cases[mode].used) {
                        if (mode < 3 || mode == 8)
                            expected = (11 * k + 3 + mode) * 3 + k * 7 + 5;
                        else if (mode == 3) {
                            expected = 0;
                            unsigned base = k / 8 * 8;
                            for (unsigned lane = 0; lane < 8; ++lane)
                                expected += 2 * (11 * (base + lane) + 3 + mode) + lane;
                        } else if (mode == 9) {
                            unsigned bx = (k % 32) / 16 * 16;
                            uint32_t first = 11 * bx + 3 + mode, last = 11 * (7 * 32 + bx + 15) + 3 + mode;
                            uint32_t current = 11 * k + 3 + mode;
                            expected = 2 * (current + first + last) + 3 * last;
                        } else {
                            expected = 0;
                            unsigned bx = (k % 8) / 4 * 4, by = (k / 8) / 4 * 4;
                            unsigned first = 11 * (by * 8 + bx) + 3 + mode;
                            for (unsigned y = 0; y < 4; ++y)
                                for (unsigned x = 0; x < 4; ++x)
                                    expected += 2 * (11 * ((by + y) * 8 + bx + x) + 3 + mode) + first;
                        }
                    }
                }
                CHECK(maps[b][j] == expected);
            }
        }
        vkFreeCommandBuffers(device, pool, 1, &cmd);
        vkDestroyPipeline(device, pipeline, NULL);
        line(mode == 0   ? "PASS: native 8x1 three workgroups, 24 GlobalInvocationID.x elements, all guards"
             : mode == 1 ? "PASS: native 4x4 LocalInvocationID flattened tile, 16 elements, all guards"
             : mode == 2 ? "PASS: native 4x4 four workgroups, 64 flattened GlobalInvocationID elements, all guards"
             : mode == 3
                 ? "PASS: native workgroup shared reduction 8x1 three independent groups, barrier and 24 broadcast sums"
             : mode == 4
                 ? "PASS: native 4x4 two shared arrays, two barriers, four independent workgroup sums and 64 elements"
             : mode == 5 ? "PASS: native structured nested selection, local index joins, conditional per-element "
                           "updates and preserved words"
             : mode == 6
                 ? "PASS: native five-iteration constant loop, conditional per-element output and preserved guards"
             : mode == 7
                 ? "PASS: native four-iteration signed counter loop, repeated typed storage reads/writes and guards"
             : mode == 8
                 ? "PASS: native 16x8 local, two workgroups, 256 elements and guards"
                 : "PASS: native 16x8 local, two 128-cell shared arrays (1KiB), two barriers and 256 guarded results");
    }
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyDescriptorPool(device, descriptors, NULL);
    vkDestroyDescriptorSetLayout(device, setLayout, NULL);
    for (unsigned i = 0; i < 2; ++i) {
        vkUnmapMemory(device, memories[i]);
        vkDestroyBuffer(device, buffers[i], NULL);
        vkFreeMemory(device, memories[i], NULL);
    }
    return 0;
}
