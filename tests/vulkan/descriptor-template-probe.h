// Real native template update with nontrivial guest offsets/stride, followed by
// actual descriptor copies and storage shader dispatch that verify both array entries.
#include "shaders/compute-spirv.h"
#include "shaders/core11-compute-spirv.h"
#include "shaders/device-group-compute-spirv.h"
#include "shaders/relaxed-block-spirv.h"
#include "shaders/robust-buffer-spirv.h"
#include "shaders/storage-class-compute-spirv.h"
#include "shaders/storage16-compute-spirv.h"
#include <string.h>
_Static_assert(sizeof(VkDescriptorUpdateTemplateEntry) == 32, "template entry LP64");
static int descriptor_template_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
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
    PFN_vkCreateDescriptorUpdateTemplateKHR create =
        (PFN_vkCreateDescriptorUpdateTemplateKHR)vkGetDeviceProcAddr(device, "vkCreateDescriptorUpdateTemplateKHR");
    PFN_vkDestroyDescriptorUpdateTemplateKHR destroy =
        (PFN_vkDestroyDescriptorUpdateTemplateKHR)vkGetDeviceProcAddr(device, "vkDestroyDescriptorUpdateTemplateKHR");
    PFN_vkUpdateDescriptorSetWithTemplateKHR update =
        (PFN_vkUpdateDescriptorSetWithTemplateKHR)vkGetDeviceProcAddr(device, "vkUpdateDescriptorSetWithTemplateKHR");
    CHECK(create && destroy && update);
    CHECK(!vkGetDeviceProcAddr(device, "vkCmdPushDescriptorSetWithTemplateKHR"));
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkBuffer buffers[2];
    VkDeviceMemory memories[2];
    VkMemoryPropertyFlags flags[2];
    void* maps[2];
    for (unsigned i = 0; i < 2; i++) {
        VkBufferCreateInfo ci = {
            .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = 64, .usage = VK_BUFFER_USAGE_STORAGE_BUFFER_BIT};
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
            data[j] = j < 4 ? (float)(j + 2 + 10 * i) : -99.0f;
        if (!(flags[i] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[i], .size = VK_WHOLE_SIZE};
            CHECK(vkFlushMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
    }
    VkDescriptorSetLayoutBinding bindings[2] = {{.binding = 2,
                                                 .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                                 .descriptorCount = 1,
                                                 .stageFlags = VK_SHADER_STAGE_COMPUTE_BIT},
                                                {.binding = 3,
                                                 .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                                 .descriptorCount = 2,
                                                 .stageFlags = VK_SHADER_STAGE_COMPUTE_BIT}};
    VkDescriptorSetLayoutCreateInfo di = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 2, .pBindings = bindings};
    VkDescriptorSetLayout layout;
    CHECK(vkCreateDescriptorSetLayout(device, &di, NULL, &layout) == VK_SUCCESS);
    VkDescriptorSetLayoutBinding reversed[2] = {bindings[1], bindings[0]};
    di.pBindings = reversed;
    VkDescriptorSetLayout compatible;
    CHECK(vkCreateDescriptorSetLayout(device, &di, NULL, &compatible) == VK_SUCCESS);
    VkDescriptorPoolSize ps = {VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 3};
    VkDescriptorPoolCreateInfo pi = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, .maxSets = 1, .poolSizeCount = 1, .pPoolSizes = &ps};
    VkDescriptorPool descriptorPool;
    CHECK(vkCreateDescriptorPool(device, &pi, NULL, &descriptorPool) == VK_SUCCESS);
    VkDescriptorSetAllocateInfo dai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                       .descriptorPool = descriptorPool,
                                       .descriptorSetCount = 1,
                                       .pSetLayouts = &compatible};
    VkDescriptorSet set;
    CHECK(vkAllocateDescriptorSets(device, &dai, &set) == VK_SUCCESS);
    VkDescriptorUpdateTemplateEntry entries[2] = {{.dstBinding = 2,
                                                   .descriptorCount = 1,
                                                   .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                                   .offset = 24,
                                                   .stride = 32},
                                                  {.dstBinding = 3,
                                                   .descriptorCount = 2,
                                                   .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                                   .offset = 128,
                                                   .stride = 64}};
    VkDescriptorUpdateTemplateCreateInfo ti = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_UPDATE_TEMPLATE_CREATE_INFO,
                                               .descriptorUpdateEntryCount = 2,
                                               .pDescriptorUpdateEntries = entries,
                                               .templateType = VK_DESCRIPTOR_UPDATE_TEMPLATE_TYPE_DESCRIPTOR_SET,
                                               .descriptorSetLayout = layout};
    VkDescriptorUpdateTemplate templ = VK_NULL_HANDLE;
#ifdef PODISH_VK_DIRECT_PROMOTED
    entries[1].offset = UINT64_MAX;
    CHECK(create(device, &ti, NULL, &templ) != VK_SUCCESS && !templ);
    entries[1].offset = 128;
    entries[1].descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
    CHECK(create(device, &ti, NULL, &templ) != VK_SUCCESS && !templ);
    entries[1].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
#endif
    CHECK(create(device, &ti, NULL, &templ) == VK_SUCCESS && templ);
    unsigned char payload[256] = {0};
    VkDescriptorBufferInfo bi[2] = {{buffers[0], 0, 48}, {buffers[1], 0, 48}};
    memcpy(payload + 24, &bi[0], sizeof(bi[0]));
    memcpy(payload + 128, &bi[0], sizeof(bi[0]));
    memcpy(payload + 192, &bi[1], sizeof(bi[1]));
    update(device, set, templ, payload);
#ifdef PODISH_VK_DIRECT_PROMOTED
    // Last descriptor is bad. Neither of the earlier descriptors may be
    // mutated; later copies+GPU reads must still select A and B.
    VkDescriptorBufferInfo bad = {(VkBuffer)0x1234, 0, 48};
    memcpy(payload + 128, &bi[1], sizeof(bi[1]));
    memcpy(payload + 192, &bad, sizeof(bad));
    update(device, set, templ, payload);
    memcpy(payload + 128, &bi[0], sizeof(bi[0]));
    memcpy(payload + 192, &bi[1], sizeof(bi[1]));
#endif
    VkPipelineLayoutCreateInfo li = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &compatible};
    VkPipelineLayout pipelineLayout;
    CHECK(vkCreatePipelineLayout(device, &li, NULL, &pipelineLayout) == VK_SUCCESS);
    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = sizeof(storage_class_compute),
                                   .pCode = storage_class_compute};
    VkShaderModule shader;
#ifdef PODISH_VK_DIRECT_PROMOTED
    const uint32_t* futureShaders[] = {spirv11_compute, spirv12_compute, spirv13_compute, subgroup_elect_compute,
                                       subgroup_basic_compute};
    size_t futureSizes[] = {sizeof(spirv11_compute), sizeof(spirv12_compute), sizeof(spirv13_compute),
                            sizeof(subgroup_elect_compute), sizeof(subgroup_basic_compute)};
    for (unsigned i = 0; i < 5; i++) {
        VkShaderModuleCreateInfo future = sm;
        future.codeSize = futureSizes[i];
        future.pCode = futureShaders[i];
        shader = VK_NULL_HANDLE;
        CHECK(vkCreateShaderModule(device, &future, NULL, &shader) == VK_ERROR_FEATURE_NOT_PRESENT && !shader);
    }
#endif
    CHECK(vkCreateShaderModule(device, &sm, NULL, &shader) == VK_SUCCESS);
    VkComputePipelineCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                                      .stage = {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                .stage = VK_SHADER_STAGE_COMPUTE_BIT,
                                                .module = shader,
                                                .pName = "main"},
                                      .layout = pipelineLayout,
                                      .basePipelineIndex = -1};
    VkPipeline pipeline;
    CHECK(vkCreateComputePipelines(device, 0, 1, &ci, NULL, &pipeline) == VK_SUCCESS);
    vkDestroyShaderModule(device, shader, NULL);
    VkCommandBufferAllocateInfo ca = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    for (unsigned i = 0; i < 2; i++) {
        VkCopyDescriptorSet copy = {.sType = VK_STRUCTURE_TYPE_COPY_DESCRIPTOR_SET,
                                    .srcSet = set,
                                    .srcBinding = 3,
                                    .srcArrayElement = i,
                                    .dstSet = set,
                                    .dstBinding = 2,
                                    .descriptorCount = 1};
        vkUpdateDescriptorSets(device, 0, NULL, 1, &copy);
        VkCommandBuffer cmd;
        CHECK(vkAllocateCommandBuffers(device, &ca, &cmd) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipelineLayout, 0, 1, &set, 0, NULL);
        vkCmdDispatch(cmd, 1, 1, 1);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        if (!(flags[i] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[i], .size = VK_WHOLE_SIZE};
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
        const float* data = maps[i];
        for (unsigned j = 0; j < 4; j++)
            CHECK(data[4 + j] == (float)(j + 2 + 10 * i) * (j + 2) + 1.0f);
        for (unsigned j = 8; j < 16; j++)
            CHECK(data[j] == -99.0f);
#ifdef PODISH_VK_DIRECT_PROMOTED
        if (i == 1) {
            update(device, set, templ, payload); // recorded set contents invalidated
            CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS);
        }
#endif
        vkFreeCommandBuffers(device, pool, 1, &cmd);
    }
    // Native nonzero DispatchBase, with the actual shader observing both
    // WorkgroupId and DeviceIndex from the singleton device group.
    PFN_vkCmdDispatchBaseKHR dispatchBase =
        (PFN_vkCmdDispatchBaseKHR)vkGetDeviceProcAddr(device, "vkCmdDispatchBaseKHR");
    PFN_vkCmdSetDeviceMaskKHR setMask = (PFN_vkCmdSetDeviceMaskKHR)vkGetDeviceProcAddr(device, "vkCmdSetDeviceMaskKHR");
    PFN_vkGetDeviceGroupPeerMemoryFeaturesKHR peer =
        (PFN_vkGetDeviceGroupPeerMemoryFeaturesKHR)vkGetDeviceProcAddr(device, "vkGetDeviceGroupPeerMemoryFeaturesKHR");
    CHECK(dispatchBase && setMask && peer);
#ifdef PODISH_VK_DIRECT_PROMOTED
    VkPeerMemoryFeatureFlags untouchedPeer = 0xdeadbeef;
    peer(device, 0, 0, 0, &untouchedPeer);
    CHECK(untouchedPeer == 0xdeadbeef); // equal local/remote illegal
    peer(device, 0, 0, 1, &untouchedPeer);
    CHECK(untouchedPeer == 0xdeadbeef); // invalid remote index
#endif
    update(device, set, templ, payload);
    sm.codeSize = sizeof(device_group_compute);
    sm.pCode = device_group_compute;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &shader) == VK_SUCCESS);
    ci.stage.module = shader;
    ci.flags = VK_PIPELINE_CREATE_DISPATCH_BASE_BIT;
#ifdef PODISH_VK_DIRECT_PROMOTED
    VkPipeline ordinaryPipeline;
    ci.flags = 0;
    CHECK(vkCreateComputePipelines(device, 0, 1, &ci, NULL, &ordinaryPipeline) == VK_SUCCESS);
    VkCommandBuffer ordinary;
    CHECK(vkAllocateCommandBuffers(device, &ca, &ordinary) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(ordinary, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(ordinary, VK_PIPELINE_BIND_POINT_COMPUTE, ordinaryPipeline);
    vkCmdBindDescriptorSets(ordinary, VK_PIPELINE_BIND_POINT_COMPUTE, pipelineLayout, 0, 1, &set, 0, NULL);
    dispatchBase(ordinary, 3, 5, 7, 1, 1, 1);
    CHECK(vkEndCommandBuffer(ordinary) != VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &ordinary);
    vkDestroyPipeline(device, ordinaryPipeline, NULL);
    ci.flags = VK_PIPELINE_CREATE_DISPATCH_BASE_BIT;
#endif
    VkPipeline groupPipeline;
    CHECK(vkCreateComputePipelines(device, 0, 1, &ci, NULL, &groupPipeline) == VK_SUCCESS);
    vkDestroyShaderModule(device, shader, NULL);
    uint32_t* groupData = maps[0];
    for (unsigned j = 0; j < 16; j++)
        groupData[j] = j < 4 ? 100 + j : 0xa9b80000u + j;
    if (!(flags[0] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[0], .size = VK_WHOLE_SIZE};
        CHECK(vkFlushMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    VkDeviceGroupCommandBufferBeginInfo maskInfo = {.sType = VK_STRUCTURE_TYPE_DEVICE_GROUP_COMMAND_BUFFER_BEGIN_INFO,
                                                    .deviceMask = 1};
    begin.pNext = &maskInfo;
    VkCommandBuffer groupCmd;
    CHECK(vkAllocateCommandBuffers(device, &ca, &groupCmd) == VK_SUCCESS);
#ifdef PODISH_VK_DIRECT_PROMOTED
    maskInfo.deviceMask = 2;
    CHECK(vkBeginCommandBuffer(groupCmd, &begin) != VK_SUCCESS);
    maskInfo.deviceMask = 1;
    CHECK(vkBeginCommandBuffer(groupCmd, &begin) == VK_SUCCESS);
    setMask(groupCmd, 2);
    CHECK(vkEndCommandBuffer(groupCmd) != VK_SUCCESS);
    vkFreeCommandBuffers(device, pool, 1, &groupCmd);
    CHECK(vkAllocateCommandBuffers(device, &ca, &groupCmd) == VK_SUCCESS);
#endif
    CHECK(vkBeginCommandBuffer(groupCmd, &begin) == VK_SUCCESS);
    setMask(groupCmd, 1);
    vkCmdBindPipeline(groupCmd, VK_PIPELINE_BIND_POINT_COMPUTE, groupPipeline);
    vkCmdBindDescriptorSets(groupCmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipelineLayout, 0, 1, &set, 0, NULL);
    dispatchBase(groupCmd, 3, 5, 7, 1, 1, 1);
    CHECK(vkEndCommandBuffer(groupCmd) == VK_SUCCESS);
    uint32_t mask = 1;
    VkDeviceGroupSubmitInfo groupSubmit = {.sType = VK_STRUCTURE_TYPE_DEVICE_GROUP_SUBMIT_INFO,
                                           .commandBufferCount = 1,
                                           .pCommandBufferDeviceMasks = &mask};
    VkSubmitInfo groupSi = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                            .pNext = &groupSubmit,
                            .commandBufferCount = 1,
                            .pCommandBuffers = &groupCmd};
#ifdef PODISH_VK_DIRECT_PROMOTED
    mask = 0;
    CHECK(vkQueueSubmit(queue, 1, &groupSi, 0) != VK_SUCCESS);
    mask = 1;
#endif
    CHECK(vkQueueSubmit(queue, 1, &groupSi, 0) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    if (!(flags[0] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[0], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    CHECK(groupData[4] == 103 && groupData[5] == 106 && groupData[6] == 109 && groupData[7] == 103);
    for (unsigned j = 8; j < 16; j++)
        CHECK(groupData[j] == 0xa9b80000u + j);
    vkFreeCommandBuffers(device, pool, 1, &groupCmd);
    vkDestroyPipeline(device, groupPipeline, NULL);
    line("PASS: real singleton CMD device mask, native nonzero DispatchBase(3,5,7) and SPV_KHR_device_group "
         "DeviceIndex=0, GPU readback");
    // Core robust reads are exercised only within an exclusively owned
    // dedicated buffer, using a short descriptor and a static block.
    VkDescriptorBufferInfo shortRange = {buffers[0], 0, 32};
    VkWriteDescriptorSet shortWrite = {.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                       .dstSet = set,
                                       .dstBinding = 2,
                                       .descriptorCount = 1,
                                       .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                       .pBufferInfo = &shortRange};
    vkUpdateDescriptorSets(device, 1, &shortWrite, 0, NULL);
    sm.codeSize = sizeof(robust_buffer_compute);
    sm.pCode = robust_buffer_compute;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &shader) == VK_SUCCESS);
    ci.stage.module = shader;
    ci.flags = 0;
    VkPipeline robustPipeline;
    CHECK(vkCreateComputePipelines(device, 0, 1, &ci, NULL, &robustPipeline) == VK_SUCCESS);
    vkDestroyShaderModule(device, shader, NULL);
    VkCommandBuffer robustCmd;
    begin.pNext = NULL;
    CHECK(vkAllocateCommandBuffers(device, &ca, &robustCmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(robustCmd, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(robustCmd, VK_PIPELINE_BIND_POINT_COMPUTE, robustPipeline);
    vkCmdBindDescriptorSets(robustCmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipelineLayout, 0, 1, &set, 0, NULL);
    vkCmdDispatch(robustCmd, 1, 1, 1);
    CHECK(vkEndCommandBuffer(robustCmd) == VK_SUCCESS);
    VkSubmitInfo robustSubmit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &robustCmd};
    CHECK(vkQueueSubmit(queue, 1, &robustSubmit, 0) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    if (!(flags[0] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[0], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    // Actual KosmicKrisp returns zero here. The core feature does not
    // guarantee zero for every access on every implementation.
    for (unsigned j = 4; j < 8; j++)
        CHECK(groupData[j] == 0);
    for (unsigned j = 8; j < 16; j++)
        CHECK(groupData[j] == 0xa9b80000u + j);
    vkFreeCommandBuffers(device, pool, 1, &robustCmd);
    vkDestroyPipeline(device, robustPipeline, NULL);
    line("PASS: real native robustBufferAccess, bounded dedicated storage read and GPU result");
    // Exact 18-byte descriptor, actual 8-byte vec4 and 2-byte scalar writes.
    // Padding is not part of the shader's resource domain.
    uint16_t* half = maps[0];
    for (unsigned j = 0; j < 32; j++)
        half[j] = (uint16_t)(j < 4 ? 100 + j : 0xbeef);
    if (!(flags[0] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[0], .size = VK_WHOLE_SIZE};
        CHECK(vkFlushMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    shortRange.range = 18;
    vkUpdateDescriptorSets(device, 1, &shortWrite, 0, NULL);
    sm.codeSize = sizeof(storage16_compute);
    sm.pCode = storage16_compute;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &shader) == VK_SUCCESS);
    ci.stage.module = shader;
    VkPipeline halfPipeline;
    CHECK(vkCreateComputePipelines(device, 0, 1, &ci, NULL, &halfPipeline) == VK_SUCCESS);
    vkDestroyShaderModule(device, shader, NULL);
    VkCommandBuffer halfCmd;
    CHECK(vkAllocateCommandBuffers(device, &ca, &halfCmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(halfCmd, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(halfCmd, VK_PIPELINE_BIND_POINT_COMPUTE, halfPipeline);
    vkCmdBindDescriptorSets(halfCmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipelineLayout, 0, 1, &set, 0, NULL);
    vkCmdDispatch(halfCmd, 1, 1, 1);
    CHECK(vkEndCommandBuffer(halfCmd) == VK_SUCCESS);
    VkSubmitInfo halfSubmit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &halfCmd};
    CHECK(vkQueueSubmit(queue, 1, &halfSubmit, 0) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    if (!(flags[0] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[0], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    const uint16_t expectedHalf[] = {103, 106, 109, 114, 0x4321};
    CHECK(!memcmp(half + 4, expectedHalf, sizeof(expectedHalf)));
    for (unsigned j = 0; j < 4; j++)
        CHECK(half[j] == 100 + j);
    for (unsigned j = 9; j < 32; j++)
        CHECK(half[j] == 0xbeef);
    vkFreeCommandBuffers(device, pool, 1, &halfCmd);
    vkDestroyPipeline(device, halfPipeline, NULL);
    line("PASS: native 16-bit storage feature, exact 18-byte descriptor, vector and scalar GPU write/readback, padding "
         "unchanged");
    float* relaxed = maps[0];
    for (unsigned j = 0; j < 16; j++)
        relaxed[j] = -99.0f;
    relaxed[0] = 1;
    relaxed[1] = 2;
    relaxed[2] = 3;
    relaxed[3] = 4;
    relaxed[4] = 77;
    if (!(flags[0] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[0], .size = VK_WHOLE_SIZE};
        CHECK(vkFlushMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    shortRange.range = 32;
    vkUpdateDescriptorSets(device, 1, &shortWrite, 0, NULL);
    sm.codeSize = sizeof(relaxed_compute);
    sm.pCode = relaxed_compute;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &shader) == VK_SUCCESS);
    ci.stage.module = shader;
    VkPipeline relaxedPipeline;
    CHECK(vkCreateComputePipelines(device, 0, 1, &ci, NULL, &relaxedPipeline) == VK_SUCCESS);
    vkDestroyShaderModule(device, shader, NULL);
    VkCommandBuffer relaxedCmd;
    CHECK(vkAllocateCommandBuffers(device, &ca, &relaxedCmd) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(relaxedCmd, &begin) == VK_SUCCESS);
    vkCmdBindPipeline(relaxedCmd, VK_PIPELINE_BIND_POINT_COMPUTE, relaxedPipeline);
    vkCmdBindDescriptorSets(relaxedCmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipelineLayout, 0, 1, &set, 0, NULL);
    vkCmdDispatch(relaxedCmd, 1, 1, 1);
    CHECK(vkEndCommandBuffer(relaxedCmd) == VK_SUCCESS);
    VkSubmitInfo relaxedSubmit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &relaxedCmd};
    CHECK(vkQueueSubmit(queue, 1, &relaxedSubmit, 0) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    if (!(flags[0] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange r = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[0], .size = VK_WHOLE_SIZE};
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
    }
    CHECK(relaxed[0] == 1 && relaxed[1] == 2 && relaxed[2] == 3 && relaxed[3] == 4 && relaxed[4] == 77);
    CHECK(relaxed[5] == 5 && relaxed[6] == 10 && relaxed[7] == 17);
    for (unsigned j = 8; j < 16; j++)
        CHECK(relaxed[j] == -99);
    vkFreeCommandBuffers(device, pool, 1, &relaxedCmd);
    vkDestroyPipeline(device, relaxedPipeline, NULL);
    line("PASS: real relaxed block layout, vec3 offsets 4 and 20, exact GPU storage readback and untouched guards");
    destroy(device, templ, NULL);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, pipelineLayout, NULL);
    vkDestroyDescriptorPool(device, descriptorPool, NULL);
    vkDestroyDescriptorSetLayout(device, compatible, NULL);
    vkDestroyDescriptorSetLayout(device, layout, NULL);
    for (unsigned i = 0; i < 2; i++) {
        vkUnmapMemory(device, memories[i]);
        vkDestroyBuffer(device, buffers[i], NULL);
        vkFreeMemory(device, memories[i], NULL);
    }
    line("PASS: actual native descriptor update template, sparse guest offsets/stride, identically defined reversed "
         "layout, both array elements copied and GPU StorageBuffer class shader readback");
    return 0;
}
