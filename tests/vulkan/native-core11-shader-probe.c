
// Native-only measurement of the standard Vulkan 1.1 shader targets.
// This does not enable any new guest API version or extension.
#include "shaders/core11-compute-spirv.h"
#include <dlfcn.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <vulkan/vulkan.h>
_Static_assert(sizeof(VkPhysicalDeviceSubgroupProperties) == 32, "subgroup LP64");
_Static_assert(offsetof(VkPhysicalDeviceSubgroupProperties, subgroupSize) == 16, "subgroup size offset");
_Static_assert(offsetof(VkPhysicalDeviceSubgroupProperties, supportedStages) == 20, "subgroup stages offset");
_Static_assert(offsetof(VkPhysicalDeviceSubgroupProperties, supportedOperations) == 24, "subgroup ops offset");
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL: %s\n", #x);                                                                         \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
int main(int argc, char** argv) {
    CHECK(argc == 2);
    void* icd = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    CHECK(icd);
    PFN_vkGetInstanceProcAddr get = (PFN_vkGetInstanceProcAddr)dlsym(icd, "vk_icdGetInstanceProcAddr");
    CHECK(get);
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)get(NULL, "vkCreateInstance");
    CHECK(create);
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_1};
    VkInstanceCreateInfo ii = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app};
    VkInstance instance;
    CHECK(create(&ii, NULL, &instance) == VK_SUCCESS);
#define I(n)                                                                                                           \
    PFN_##n n = (PFN_##n)get(instance, #n);                                                                            \
    CHECK(n)
    I(vkEnumeratePhysicalDevices);
    I(vkGetPhysicalDeviceProperties2);
    I(vkGetPhysicalDeviceMemoryProperties);
    I(vkGetPhysicalDeviceQueueFamilyProperties);
    I(vkCreateDevice);
    I(vkGetDeviceProcAddr);
    I(vkDestroyInstance);
    VkPhysicalDevice physical;
    uint32_t count = 1;
    CHECK(vkEnumeratePhysicalDevices(instance, &count, &physical) == VK_SUCCESS && count == 1);
    VkPhysicalDeviceSubgroupProperties subgroup = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SUBGROUP_PROPERTIES};
    VkPhysicalDeviceProperties2 properties = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,
                                              .pNext = &subgroup};
    vkGetPhysicalDeviceProperties2(physical, &properties);
    CHECK(properties.properties.apiVersion >= VK_API_VERSION_1_1);
    CHECK(subgroup.subgroupSize && !(subgroup.subgroupSize & (subgroup.subgroupSize - 1)) &&
          (subgroup.supportedStages & VK_SHADER_STAGE_COMPUTE_BIT) &&
          (subgroup.supportedOperations & VK_SUBGROUP_FEATURE_BASIC_BIT));
    printf("Native subgroup size %u stages 0x%x operations 0x%x\n", subgroup.subgroupSize, subgroup.supportedStages,
           subgroup.supportedOperations);
    VkQueueFamilyProperties queues[32];
    count = 32;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &count, queues);
    uint32_t family = 0;
    while (family < count && !(queues[family].queueFlags & VK_QUEUE_COMPUTE_BIT))
        family++;
    CHECK(family < count);
    float priority = 1;
    VkDeviceQueueCreateInfo qi = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                  .queueCount = 1,
                                  .queueFamilyIndex = family,
                                  .pQueuePriorities = &priority};
    VkDeviceCreateInfo di = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, .queueCreateInfoCount = 1, .pQueueCreateInfos = &qi};
    VkDevice d;
    CHECK(vkCreateDevice(physical, &di, NULL, &d) == VK_SUCCESS);
#define D(n)                                                                                                           \
    PFN_##n n = (PFN_##n)vkGetDeviceProcAddr(d, #n);                                                                   \
    CHECK(n)
    D(vkGetDeviceQueue);
    D(vkCreateBuffer);
    D(vkGetBufferMemoryRequirements);
    D(vkAllocateMemory);
    D(vkBindBufferMemory);
    D(vkMapMemory);
    D(vkUnmapMemory);
    D(vkCreateDescriptorSetLayout);
    D(vkCreateDescriptorPool);
    D(vkAllocateDescriptorSets);
    D(vkUpdateDescriptorSets);
    D(vkCreatePipelineLayout);
    D(vkCreateShaderModule);
    D(vkCreateComputePipelines);
    D(vkCreateCommandPool);
    D(vkAllocateCommandBuffers);
    D(vkBeginCommandBuffer);
    D(vkEndCommandBuffer);
    D(vkCmdBindPipeline);
    D(vkCmdBindDescriptorSets);
    D(vkCmdDispatch);
    D(vkCmdPipelineBarrier);
    D(vkQueueSubmit);
    D(vkQueueWaitIdle);
    D(vkResetCommandPool);
    D(vkDestroyPipeline);
    D(vkDestroyShaderModule);
    D(vkDestroyCommandPool);
    D(vkDestroyPipelineLayout);
    D(vkDestroyDescriptorPool);
    D(vkDestroyDescriptorSetLayout);
    D(vkDestroyBuffer);
    D(vkFreeMemory);
    D(vkDestroyDevice);
    VkQueue queue;
    vkGetDeviceQueue(d, family, 0, &queue);
    VkBufferCreateInfo bi = {
        .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = 64, .usage = VK_BUFFER_USAGE_STORAGE_BUFFER_BIT};
    VkBuffer buffer;
    CHECK(vkCreateBuffer(d, &bi, NULL, &buffer) == VK_SUCCESS);
    VkMemoryRequirements req;
    vkGetBufferMemoryRequirements(d, buffer, &req);
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    uint32_t type = 0;
    const VkMemoryPropertyFlags flags = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    while (type < mp.memoryTypeCount &&
           (!(req.memoryTypeBits & (1u << type)) || (mp.memoryTypes[type].propertyFlags & flags) != flags))
        type++;
    CHECK(type < mp.memoryTypeCount);
    VkMemoryAllocateInfo mi = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    VkDeviceMemory memory;
    CHECK(vkAllocateMemory(d, &mi, NULL, &memory) == VK_SUCCESS);
    CHECK(vkBindBufferMemory(d, buffer, memory, 0) == VK_SUCCESS);
    void* map;
    CHECK(vkMapMemory(d, memory, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS);
    VkDescriptorSetLayoutBinding binding = {.binding = 2,
                                            .descriptorCount = 1,
                                            .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                            .stageFlags = VK_SHADER_STAGE_COMPUTE_BIT};
    VkDescriptorSetLayoutCreateInfo li = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &binding};
    VkDescriptorSetLayout layout;
    CHECK(vkCreateDescriptorSetLayout(d, &li, NULL, &layout) == VK_SUCCESS);
    VkDescriptorPoolSize ps = {VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 1};
    VkDescriptorPoolCreateInfo pi = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, .maxSets = 1, .poolSizeCount = 1, .pPoolSizes = &ps};
    VkDescriptorPool dp;
    CHECK(vkCreateDescriptorPool(d, &pi, NULL, &dp) == VK_SUCCESS);
    VkDescriptorSetAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                      .descriptorPool = dp,
                                      .descriptorSetCount = 1,
                                      .pSetLayouts = &layout};
    VkDescriptorSet set;
    CHECK(vkAllocateDescriptorSets(d, &ai, &set) == VK_SUCCESS);
    VkDescriptorBufferInfo dbi = {buffer, 0, 64};
    VkWriteDescriptorSet write = {.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                  .dstSet = set,
                                  .dstBinding = 2,
                                  .descriptorCount = 1,
                                  .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                  .pBufferInfo = &dbi};
    vkUpdateDescriptorSets(d, 1, &write, 0, NULL);
    VkPipelineLayoutCreateInfo pli = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &layout};
    VkPipelineLayout pl;
    CHECK(vkCreatePipelineLayout(d, &pli, NULL, &pl) == VK_SUCCESS);
    VkCommandPoolCreateInfo pooli = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
    VkCommandPool pool;
    CHECK(vkCreateCommandPool(d, &pooli, NULL, &pool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo ca = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBuffer cmd;
    CHECK(vkAllocateCommandBuffers(d, &ca, &cmd) == VK_SUCCESS);
    const uint32_t* shaders[] = {spirv11_compute, spirv12_compute, spirv13_compute, subgroup_elect_compute,
                                 subgroup_basic_compute};
    size_t sizes[] = {sizeof(spirv11_compute), sizeof(spirv12_compute), sizeof(spirv13_compute),
                      sizeof(subgroup_elect_compute), sizeof(subgroup_basic_compute)};
    for (unsigned i = 0; i < 5; i++) {
        memset(map, 0, 64);
        if (i < 3)
            for (unsigned j = 0; j < 4; j++)
                ((float*)map)[j] = (float)(j + 2);
        else
            for (unsigned j = 0; j < 4; j++)
                ((uint32_t*)map)[j] = 10 + j;
        VkShaderModuleCreateInfo si = {
            .sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, .codeSize = sizes[i], .pCode = shaders[i]};
        VkShaderModule shader;
        CHECK(vkCreateShaderModule(d, &si, NULL, &shader) == VK_SUCCESS);
        VkComputePipelineCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                                          .stage = {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                    .stage = VK_SHADER_STAGE_COMPUTE_BIT,
                                                    .module = shader,
                                                    .pName = "main"},
                                          .layout = pl,
                                          .basePipelineIndex = -1};
        VkPipeline p;
        CHECK(vkCreateComputePipelines(d, 0, 1, &ci, NULL, &p) == VK_SUCCESS);
        VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, p);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pl, 0, 1, &set, 0, NULL);
        vkCmdDispatch(cmd, 1, 1, 1);
        VkMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                                   .srcAccessMask = VK_ACCESS_SHADER_WRITE_BIT,
                                   .dstAccessMask = VK_ACCESS_HOST_READ_BIT};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &barrier, 0,
                             NULL, 0, NULL);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS && vkQueueWaitIdle(queue) == VK_SUCCESS);
        if (i < 3)
            for (unsigned j = 0; j < 4; j++)
                CHECK(((float*)map)[4 + j] == (float)((j + 2) * (j + 2) + 1));
        else if (i == 3) {
            const uint32_t expected[] = {17, 22, 25, 30};
            CHECK(!memcmp((uint32_t*)map + 4, expected, sizeof(expected)));
        } else {
            const uint32_t* values = (uint32_t*)map + 4;
            CHECK(values[0] == subgroup.subgroupSize && values[1] < values[0] && values[2] == 1 && values[3] == 0);
            CHECK(!memcmp(map, values, 16));
            printf("Native subgroup builtins: %u,%u,%u,%u\n", values[0], values[1], values[2], values[3]);
        }
        CHECK(vkResetCommandPool(d, pool, 0) == VK_SUCCESS);
        vkDestroyPipeline(d, p, NULL);
        vkDestroyShaderModule(d, shader, NULL);
        printf("PASS: native SPIR-V 1.%u%s compute GPU readback\n", i < 3 ? i + 1 : 3,
               i == 3   ? " subgroupElect"
               : i == 4 ? " subgroup builtins + barriers"
                        : "");
    }
    vkDestroyCommandPool(d, pool, NULL);
    vkDestroyPipelineLayout(d, pl, NULL);
    vkDestroyDescriptorPool(d, dp, NULL);
    vkDestroyDescriptorSetLayout(d, layout, NULL);
    vkUnmapMemory(d, memory);
    vkDestroyBuffer(d, buffer, NULL);
    vkFreeMemory(d, memory, NULL);
    vkDestroyDevice(d, NULL);
    vkDestroyInstance(instance, NULL);
    dlclose(icd);
    return 0;
}
