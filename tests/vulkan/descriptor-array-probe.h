// Real full-count arrays with ordinary writes, copies and sparse template payload.
#include "shaders/descriptor-array-spirv.h"
#include <stdlib.h>
#include <string.h>
static int descriptor_array_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                                  VkCommandPool pool, unsigned count) {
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
    PFN_vkGetDescriptorSetLayoutSupportKHR supportQuery =
        (PFN_vkGetDescriptorSetLayoutSupportKHR)vkGetDeviceProcAddr(device, "vkGetDescriptorSetLayoutSupportKHR");
    PFN_vkCreateDescriptorUpdateTemplateKHR createTemplate =
        (PFN_vkCreateDescriptorUpdateTemplateKHR)vkGetDeviceProcAddr(device, "vkCreateDescriptorUpdateTemplateKHR");
    PFN_vkUpdateDescriptorSetWithTemplateKHR updateTemplate =
        (PFN_vkUpdateDescriptorSetWithTemplateKHR)vkGetDeviceProcAddr(device, "vkUpdateDescriptorSetWithTemplateKHR");
    PFN_vkDestroyDescriptorUpdateTemplateKHR destroyTemplate =
        (PFN_vkDestroyDescriptorUpdateTemplateKHR)vkGetDeviceProcAddr(device, "vkDestroyDescriptorUpdateTemplateKHR");
    CHECK(supportQuery && createTemplate && updateTemplate && destroyTemplate);
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    VkBuffer buffers[4];
    VkDeviceMemory memories[4];
    VkMemoryPropertyFlags flags[4];
    void* maps[4];
    for (unsigned i = 0; i < 4; i++) {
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
            data[j] = j < 4 ? (float)(j + 1 + 10 * i) : -99.0f;
        if (!(flags[i] & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange r = {
                .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = memories[i], .size = VK_WHOLE_SIZE};
            CHECK(vkFlushMappedMemoryRanges(device, 1, &r) == VK_SUCCESS);
        }
    }

    VkDescriptorSetLayout layouts[2];
    VkDescriptorSetLayoutBinding binding = {.binding = 3,
                                            .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                            .descriptorCount = count,
                                            .stageFlags = VK_SHADER_STAGE_COMPUTE_BIT};
    VkDescriptorSetLayoutCreateInfo li = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &binding};
    VkDescriptorSetLayoutSupport support = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_SUPPORT};
    supportQuery(device, &li, &support);
    CHECK(support.supported && vkCreateDescriptorSetLayout(device, &li, NULL, &layouts[0]) == VK_SUCCESS);
    binding.binding = 7;
    binding.descriptorCount = 1;
    CHECK(vkCreateDescriptorSetLayout(device, &li, NULL, &layouts[1]) == VK_SUCCESS);
    VkDescriptorPoolSize ps = {VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 2 * count + 1};
    VkDescriptorPoolCreateInfo pi = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, .maxSets = 3, .poolSizeCount = 1, .pPoolSizes = &ps};
    VkDescriptorPool descriptorPool;
    CHECK(vkCreateDescriptorPool(device, &pi, NULL, &descriptorPool) == VK_SUCCESS);
    VkDescriptorSetLayout setLayouts[3] = {layouts[0], layouts[0], layouts[1]};
    VkDescriptorSet sets[3];
    VkDescriptorSetAllocateInfo si = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                      .descriptorPool = descriptorPool,
                                      .descriptorSetCount = 3,
                                      .pSetLayouts = setLayouts};
    CHECK(vkAllocateDescriptorSets(device, &si, sets) == VK_SUCCESS);
    VkDescriptorBufferInfo* infos = calloc(count, sizeof(*infos));
    CHECK(infos);
    for (unsigned i = 0; i < count; ++i)
        infos[i] = (VkDescriptorBufferInfo){buffers[i == count - 1 ? 1 : 0], 0, 16};
    VkDescriptorBufferInfo output = {buffers[3], 0, 16};
    VkWriteDescriptorSet writes[2] = {{.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                       .dstSet = sets[0],
                                       .dstBinding = 3,
                                       .descriptorCount = count,
                                       .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                       .pBufferInfo = infos},
                                      {.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                       .dstSet = sets[2],
                                       .dstBinding = 7,
                                       .descriptorCount = 1,
                                       .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                       .pBufferInfo = &output}};
    VkCopyDescriptorSet copy = {.sType = VK_STRUCTURE_TYPE_COPY_DESCRIPTOR_SET,
                                .srcSet = sets[0],
                                .srcBinding = 3,
                                .dstSet = sets[1],
                                .dstBinding = 3,
                                .descriptorCount = count};
    // Copy observes all earlier writes in the same atomic translation.
    vkUpdateDescriptorSets(device, 2, writes, 1, &copy);

    VkDescriptorUpdateTemplateEntry entries[2] = {{.dstBinding = 3,
                                                   .descriptorCount = count / 2,
                                                   .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                                   .offset = 8,
                                                   .stride = 32},
                                                  {.dstBinding = 3,
                                                   .dstArrayElement = count / 2,
                                                   .descriptorCount = count / 2,
                                                   .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                                   .offset = 8 + 32 * (count / 2),
                                                   .stride = 32}};
    VkDescriptorUpdateTemplateCreateInfo ti = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_UPDATE_TEMPLATE_CREATE_INFO,
                                               .descriptorUpdateEntryCount = 2,
                                               .pDescriptorUpdateEntries = entries,
                                               .templateType = VK_DESCRIPTOR_UPDATE_TEMPLATE_TYPE_DESCRIPTOR_SET,
                                               .descriptorSetLayout = layouts[0]};
    VkDescriptorUpdateTemplate tmpl;
    CHECK(createTemplate(device, &ti, NULL, &tmpl) == VK_SUCCESS);
    VkPipelineLayoutCreateInfo pli = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 2, .pSetLayouts = layouts};
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &pli, NULL, &layout) == VK_SUCCESS);
    const uint32_t* code = NULL;
    size_t codeSize = 0;
    switch (count) {
#define CASE(N)                                                                                                        \
    case N:                                                                                                            \
        code = descriptor_array_##N;                                                                                   \
        codeSize = sizeof(descriptor_array_##N);                                                                       \
        break
        CASE(16);
        CASE(64);
        CASE(256);
        CASE(1024);
#undef CASE
    default:
        CHECK(0);
    }
    VkShaderModuleCreateInfo mi = {
        .sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, .codeSize = codeSize, .pCode = code};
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
    for (unsigned pass = 0; pass < 2; ++pass) {
        if (pass) {
            // Unrelated guest offsets and strides; all count entries are translated.
            unsigned char* data = calloc(count, 32);
            CHECK(data);
            infos[count / 2].buffer = buffers[2];
            for (unsigned i = 0; i < count; ++i)
                memcpy(data + 8 + 32 * i, &infos[i], sizeof(infos[i]));
            updateTemplate(device, sets[1], tmpl, data);
            free(data);
        }
        VkCommandBufferAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
        VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        VkCommandBuffer cmd;
        CHECK(vkAllocateCommandBuffers(device, &ai, &cmd) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 2, &sets[1], 0, NULL);
        vkCmdDispatch(cmd, 1, 1, 1);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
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
                CHECK(data[j] ==
                      (j < 4 ? (i == 3 ? (float)((pass ? 87 : 47) + 7 * j) : (float)(j + 1 + 10 * i)) : -99.0f));
        }
        vkFreeCommandBuffers(device, pool, 1, &cmd);
    }
    free(infos);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyShaderModule(device, shader, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    destroyTemplate(device, tmpl, NULL);
    vkDestroyDescriptorPool(device, descriptorPool, NULL);
    for (unsigned i = 0; i < 2; ++i)
        vkDestroyDescriptorSetLayout(device, layouts[i], NULL);
    for (unsigned i = 0; i < 4; ++i) {
        vkUnmapMemory(device, memories[i]);
        vkDestroyBuffer(device, buffers[i], NULL);
        vkFreeMemory(device, memories[i], NULL);
    }
    if (count == 16)
        line("PASS: 16 native descriptor slots, full write/copy/template, static first/mid/last GPU readback");
    else if (count == 64)
        line("PASS: 64 native descriptor slots, full write/copy/template, static first/mid/last GPU readback");
    else if (count == 256)
        line("PASS: 256 native descriptor slots, full write/copy/template, static first/mid/last GPU readback");
    else if (count == 1024)
        line("PASS: 1024 native descriptor slots, full write/copy/template, static first/mid/last GPU readback");
    return 0;
}
