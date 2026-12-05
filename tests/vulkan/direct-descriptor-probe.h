// Genuine driver descriptors are written/copied. Shader consumption is NOT
// implemented by this slice and is not claimed by this test.
_Static_assert(sizeof(VkDescriptorSetLayoutBinding) == 24, "LP64 descriptor binding");
_Static_assert(sizeof(VkDescriptorSetLayoutCreateInfo) == 32, "LP64 descriptor layout");
_Static_assert(sizeof(VkDescriptorPoolCreateInfo) == 40, "LP64 descriptor pool");
_Static_assert(sizeof(VkDescriptorSetAllocateInfo) == 40, "LP64 descriptor allocation");
_Static_assert(sizeof(VkWriteDescriptorSet) == 64, "LP64 descriptor write");
_Static_assert(sizeof(VkCopyDescriptorSet) == 56, "LP64 descriptor copy");
_Static_assert(sizeof(VkDescriptorBufferInfo) == 24, "LP64 buffer descriptor");
_Static_assert(sizeof(VkDescriptorImageInfo) == 24, "LP64 image descriptor");

#ifdef PODISH_VK_SMP
extern int pthread_create(long*, const void*, void* (*)(void*), void*);
extern int pthread_join(long, void**);
extern int sched_yield(void);
struct descriptor_worker {
    PFN_vkGetDeviceProcAddr get;
    VkDevice device;
    VkBuffer buffer;
    int* ready;
};
static int run_descriptor_worker(struct descriptor_worker* w) {
    PFN_vkGetDeviceProcAddr deviceGet = w->get;
    VkDevice device = w->device;
    LOAD(vkCreateDescriptorSetLayout);
    LOAD(vkDestroyDescriptorSetLayout);
    LOAD(vkCreateDescriptorPool);
    LOAD(vkDestroyDescriptorPool);
    LOAD(vkAllocateDescriptorSets);
    LOAD(vkFreeDescriptorSets);
    LOAD(vkUpdateDescriptorSets);
    LOAD(vkResetDescriptorPool);
    __atomic_fetch_add(w->ready, 1, __ATOMIC_SEQ_CST);
    while (__atomic_load_n(w->ready, __ATOMIC_SEQ_CST) != 4)
        sched_yield();
    for (int i = 0; i < 8; ++i) {
        VkDescriptorSetLayoutBinding b = {.descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                          .descriptorCount = 1,
                                          .stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT};
        VkDescriptorSetLayoutCreateInfo li = {
            .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &b};
        VkDescriptorSetLayout l = 0;
        CHECK(vkCreateDescriptorSetLayout(device, &li, NULL, &l) == VK_SUCCESS);
        VkDescriptorPoolSize ps = {VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1};
        VkDescriptorPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                         .flags = VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT,
                                         .maxSets = 1,
                                         .poolSizeCount = 1,
                                         .pPoolSizes = &ps};
        VkDescriptorPool p = 0;
        CHECK(vkCreateDescriptorPool(device, &pi, NULL, &p) == VK_SUCCESS);
        VkDescriptorSetAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                          .descriptorPool = p,
                                          .descriptorSetCount = 1,
                                          .pSetLayouts = &l};
        VkDescriptorSet set = 0;
        CHECK(vkAllocateDescriptorSets(device, &ai, &set) == VK_SUCCESS);
        VkDescriptorBufferInfo bi = {w->buffer, 0, 64};
        VkWriteDescriptorSet write = {.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                      .dstSet = set,
                                      .descriptorCount = 1,
                                      .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                      .pBufferInfo = &bi};
        vkUpdateDescriptorSets(device, 1, &write, 0, NULL);
        if (i & 1)
            CHECK(vkFreeDescriptorSets(device, p, 1, &set) == VK_SUCCESS);
        else
            CHECK(vkResetDescriptorPool(device, p, 0) == VK_SUCCESS);
        CHECK(vkFreeDescriptorSets(device, p, 1, &set) < 0);
        vkDestroyDescriptorPool(device, p, NULL);
        vkDestroyDescriptorSetLayout(device, l, NULL);
    }
    return 0;
}
static void* descriptor_worker_main(void* arg) {
    return (void*)(uintptr_t)run_descriptor_worker(arg);
}
static int shared_descriptor_threads(PFN_vkGetDeviceProcAddr get, VkDevice device, VkBuffer buffer) {
    int ready = 0;
    long threads[4];
    struct descriptor_worker workers[4];
    for (int i = 0; i < 4; ++i) {
        workers[i] = (struct descriptor_worker){get, device, buffer, &ready};
        CHECK(pthread_create(&threads[i], NULL, descriptor_worker_main, &workers[i]) == 0);
    }
    for (int i = 0; i < 4; ++i) {
        void* result = (void*)1;
        CHECK(pthread_join(threads[i], &result) == 0 && !result);
    }
    line("PASS: 32 concurrent shared-device descriptor layout/pool/set/update lifetimes");
    return 0;
}
#endif

static int run_descriptors(PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkDevice foreignDevice, VkQueue queue,
                           VkCommandBuffer command, const struct api* api, const VkPhysicalDeviceMemoryProperties* mp,
                           VkDeviceSize atom, VkFormatProperties format, unsigned seed) {
    LOAD(vkCreateDescriptorSetLayout);
    LOAD(vkDestroyDescriptorSetLayout);
    LOAD(vkCreateDescriptorPool);
    LOAD(vkDestroyDescriptorPool);
    LOAD(vkResetDescriptorPool);
    LOAD(vkAllocateDescriptorSets);
    LOAD(vkFreeDescriptorSets);
    LOAD(vkUpdateDescriptorSets);
    LOAD(vkCreateSampler);
    LOAD(vkDestroySampler);
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkBindImageMemory);
    LOAD(vkCreateImageView);
    LOAD(vkDestroyImageView);
    LOAD(vkCreateBufferView);
    LOAD(vkDestroyBufferView);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdClearColorImage);
    LOAD(vkQueueSubmit);
    CHECK(format.optimalTilingFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT);
    struct resource uniform = {0}, storage = {0}, replacement = {0}, texel = {0};
    CHECK(make_resource_usage(api, device, mp, atom, 0, VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT, &uniform) == 0);
#ifdef PODISH_VK_SMP
    if (foreignDevice)
        CHECK(shared_descriptor_threads(deviceGet, device, uniform.buffer) == 0);
#endif
    CHECK(make_resource_usage(api, device, mp, atom, 0, VK_BUFFER_USAGE_STORAGE_BUFFER_BIT, &storage) == 0);
    CHECK(make_resource_usage(api, device, mp, atom, 0, VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT, &replacement) == 0);
    int haveTexel = (format.bufferFeatures & VK_FORMAT_FEATURE_UNIFORM_TEXEL_BUFFER_BIT) != 0;
    VkBufferView texelView = 0;
    if (haveTexel) {
        CHECK(make_resource_usage(api, device, mp, atom, 0, VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT, &texel) == 0);
        VkBufferViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO,
                                     .buffer = texel.buffer,
                                     .format = VK_FORMAT_R8G8B8A8_UNORM,
                                     .range = VK_WHOLE_SIZE};
        CHECK(vkCreateBufferView(device, &vi, NULL, &texelView) == VK_SUCCESS);
    }
    VkImageCreateInfo ic = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                            .imageType = VK_IMAGE_TYPE_2D,
                            .format = VK_FORMAT_R8G8B8A8_UNORM,
                            .extent = {16, 16, 1},
                            .mipLevels = 1,
                            .arrayLayers = 1,
                            .samples = VK_SAMPLE_COUNT_1_BIT,
                            .usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT};
    VkImage image = 0;
    VkDeviceMemory imageMemory = 0;
    CHECK(vkCreateImage(device, &ic, NULL, &image) == VK_SUCCESS);
    VkMemoryRequirements req = {0};
    vkGetImageMemoryRequirements(device, image, &req);
    uint32_t type = 0;
    while (type < mp->memoryTypeCount &&
           (!(req.memoryTypeBits & (1u << type)) || mp->memoryTypes[type].propertyFlags & ~0xfu))
        ++type;
    CHECK(type < mp->memoryTypeCount);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    CHECK(api->allocate(device, &ai, NULL, &imageMemory) == VK_SUCCESS);
    CHECK(vkBindImageMemory(device, image, imageMemory, 0) == VK_SUCCESS);
    VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                .image = image,
                                .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                .format = VK_FORMAT_R8G8B8A8_UNORM,
                                .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    VkImageView view = 0;
    CHECK(vkCreateImageView(device, &vi, NULL, &view) == VK_SUCCESS);
    VkSamplerCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
                              .magFilter = VK_FILTER_NEAREST,
                              .minFilter = VK_FILTER_NEAREST,
                              .maxLod = 1};
    VkSampler sampler = 0;
    CHECK(vkCreateSampler(device, &si, NULL, &sampler) == VK_SUCCESS);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    VkImageMemoryBarrier initial = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                    .dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                    .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
                                    .newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                    .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .image = image,
                                    .subresourceRange = vi.subresourceRange};
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
                         NULL, 1, &initial);
    VkClearColorValue color = {.float32 = {1, 0, 0, 1}};
    vkCmdClearColorImage(command, image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &color, 1, &vi.subresourceRange);
    VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                    .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                    .dstAccessMask = VK_ACCESS_SHADER_READ_BIT,
                                    .oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                    .newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                                    .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .image = image,
                                    .subresourceRange = vi.subresourceRange};
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, NULL, 0,
                         NULL, 1, &barrier);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);

    const VkDescriptorType types[] = {VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                                      VK_DESCRIPTOR_TYPE_SAMPLER,        VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
                                      VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,  VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER};
    uint32_t bindingCount = haveTexel ? 6 : 5;
    VkDescriptorSetLayoutBinding bindings[6] = {0};
    VkDescriptorPoolSize sizes[6] = {0};
    for (uint32_t i = 0; i < bindingCount; ++i) {
        bindings[i] = (VkDescriptorSetLayoutBinding){.binding = i,
                                                     .descriptorType = types[i],
                                                     .descriptorCount = i == 0 ? 2 : 1,
                                                     .stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT};
        sizes[i] = (VkDescriptorPoolSize){types[i], i == 0 ? 4 : 2};
    }
    VkDescriptorSetLayoutCreateInfo li = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                                          .bindingCount = bindingCount,
                                          .pBindings = bindings};
    VkDescriptorSetLayout layout = 0;
    bindings[0].pImmutableSamplers = &sampler;
    CHECK(vkCreateDescriptorSetLayout(device, &li, NULL, &layout) < 0);
    bindings[0].pImmutableSamplers = NULL;
    CHECK(vkCreateDescriptorSetLayout(device, &li, NULL, (VkDescriptorSetLayout*)(uintptr_t)1) < 0);
    CHECK(vkCreateDescriptorSetLayout(device, &li, NULL, &layout) == VK_SUCCESS && layout);
    VkDescriptorPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                     .flags = VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT,
                                     .maxSets = 2,
                                     .poolSizeCount = bindingCount,
                                     .pPoolSizes = sizes};
    VkDescriptorPool pool = 0, otherPool = 0;
    CHECK(vkCreateDescriptorPool(device, &pi, NULL, &pool) == VK_SUCCESS);
    pi.flags = 0;
    CHECK(vkCreateDescriptorPool(device, &pi, NULL, &otherPool) == VK_SUCCESS);
    VkDescriptorSetLayout layouts[2] = {layout, layout};
    VkDescriptorSet sets[2] = {0};
    VkDescriptorSetAllocateInfo alloc = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                         .descriptorPool = pool,
                                         .descriptorSetCount = 2,
                                         .pSetLayouts = layouts};
    if (foreignDevice)
        CHECK(vkAllocateDescriptorSets(foreignDevice, &alloc, sets) < 0);
    CHECK(vkAllocateDescriptorSets(device, &alloc, (VkDescriptorSet*)(uintptr_t)1) < 0);
    CHECK(vkAllocateDescriptorSets(device, &alloc, sets) == VK_SUCCESS && sets[0] && sets[1]);
    VkDescriptorSet extra[2] = {0};
    CHECK(vkAllocateDescriptorSets(device, &alloc, extra) < 0);
    VkDescriptorBufferInfo buffers[2] = {{uniform.buffer, 0, 64}, {uniform.buffer, 0, VK_WHOLE_SIZE}};
    VkDescriptorBufferInfo storageInfo = {storage.buffer, 0, 128};
    VkDescriptorImageInfo imageInfo = {sampler, view, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
    VkWriteDescriptorSet writes[6] = {0};
    VkCopyDescriptorSet copies[6] = {0};
    for (uint32_t i = 0; i < bindingCount; ++i) {
        writes[i] = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                           .dstSet = sets[0],
                                           .dstBinding = i,
                                           .descriptorType = types[i],
                                           .descriptorCount = i == 0 ? 2 : 1};
        copies[i] = (VkCopyDescriptorSet){.sType = VK_STRUCTURE_TYPE_COPY_DESCRIPTOR_SET,
                                          .srcSet = sets[0],
                                          .srcBinding = i,
                                          .dstSet = sets[1],
                                          .dstBinding = i,
                                          .descriptorCount = i == 0 ? 2 : 1};
    }
    writes[0].pBufferInfo = buffers;
    writes[1].pBufferInfo = &storageInfo;
    writes[2].pImageInfo = &imageInfo;
    writes[3].pImageInfo = &imageInfo;
    writes[4].pImageInfo = &imageInfo;
    writes[5].pTexelBufferView = &texelView;
    // Native update writes both buffer descriptors, sampler + combined/sampled
    // image, and optional texel view, then copies to a second real native set.
    vkUpdateDescriptorSets(device, bindingCount, writes, bindingCount, copies);
    // Host references prove full batch passed translation and real native update
    // (bookkeeping only commits afterwards). Freeing one set leaves the copy.
    CHECK(vkFreeDescriptorSets(device, otherPool, 1, sets) < 0);
    CHECK(vkFreeDescriptorSets(device, pool, 1, sets) == VK_SUCCESS);
    api->destroyBuffer(device, uniform.buffer, NULL);
    req = (VkMemoryRequirements){0};
    api->requirements(device, uniform.buffer, &req);
    CHECK(req.size >= Bytes);
    api->destroyBuffer(device, storage.buffer, NULL);
    req = (VkMemoryRequirements){0};
    api->requirements(device, storage.buffer, &req);
    CHECK(req.size >= Bytes);
    if (seed == 4) {
        line("PASS: abandon live native descriptor pool/set and referenced resources for owner teardown");
        return 0;
    }
    // Invalid nested pointer in a later write must reject the entire batch.
    VkDescriptorBufferInfo newInfo = {replacement.buffer, 0, 64};
    VkWriteDescriptorSet bad[2] = {writes[0], writes[1]};
    bad[0].dstSet = sets[1];
    bad[0].descriptorCount = 1;
    bad[0].pBufferInfo = &newInfo;
    bad[1].dstSet = sets[1];
    bad[1].pBufferInfo = (VkDescriptorBufferInfo*)(uintptr_t)1;
    vkUpdateDescriptorSets(device, 2, bad, 0, NULL);
    if (foreignDevice) {
        struct resource foreign = {0};
        CHECK(make_resource_usage(api, foreignDevice, mp, atom, 0, VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT, &foreign) == 0);
        VkDescriptorBufferInfo foreignInfo = {foreign.buffer, 0, 64};
        bad[0].pBufferInfo = &foreignInfo;
        vkUpdateDescriptorSets(device, 1, bad, 0, NULL);
        api->destroyBuffer(foreignDevice, foreign.buffer, NULL);
        api->freeMemory(foreignDevice, foreign.memory, NULL);
    }
    VkDescriptorBufferInfo wrong = {(VkBuffer)sampler, 0, 64};
    bad[0].pBufferInfo = &wrong;
    vkUpdateDescriptorSets(device, 1, bad, 0, NULL);
    api->destroyBuffer(device, uniform.buffer, NULL);
    req = (VkMemoryRequirements){0};
    api->requirements(device, uniform.buffer, &req);
    CHECK(req.size >= Bytes);
    api->destroyBuffer(device, replacement.buffer, NULL);
    req = (VkMemoryRequirements){0};
    api->requirements(device, replacement.buffer, &req);
    CHECK(!req.size);
    api->freeMemory(device, replacement.memory, NULL);
    // Wrong pool, stale set, foreign device and destroyed references are rejected.
    CHECK(vkFreeDescriptorSets(device, pool, 1, sets) < 0);
    vkDestroyImageView(device, view, NULL); // still referenced by set1
    vkDestroyImage(device, image, NULL);
    req = (VkMemoryRequirements){0};
    vkGetImageMemoryRequirements(device, image, &req);
    CHECK(req.size);
    vkDestroySampler(device, sampler, NULL);
    vkDestroyDescriptorSetLayout(device, layout, NULL); // retained until sets released
    CHECK(vkResetDescriptorPool(device, pool, 0) == VK_SUCCESS);
    CHECK(vkFreeDescriptorSets(device, pool, 1, &sets[1]) < 0);
    alloc.descriptorPool = otherPool;
    CHECK(vkAllocateDescriptorSets(device, &alloc, extra) == VK_SUCCESS);
    CHECK(vkFreeDescriptorSets(device, otherPool, 1, extra) < 0); // no-free pool
    vkDestroyDescriptorPool(device, otherPool, NULL);             // implicit release
    CHECK(vkAllocateDescriptorSets(device, &alloc, extra) < 0);
    vkDestroyDescriptorPool(device, pool, NULL);
    vkDestroyDescriptorPool(device, pool, NULL);
    vkDestroyDescriptorSetLayout(device, layout, NULL);
    vkDestroyDescriptorSetLayout(device, layout, NULL);
    vkDestroySampler(device, sampler, NULL);
    vkDestroyImageView(device, view, NULL);
    vkDestroyImage(device, image, NULL);
    api->freeMemory(device, imageMemory, NULL);
    if (haveTexel) {
        vkDestroyBufferView(device, texelView, NULL);
        api->destroyBuffer(device, texel.buffer, NULL);
        api->freeMemory(device, texel.memory, NULL);
    }
    api->destroyBuffer(device, uniform.buffer, NULL);
    req = (VkMemoryRequirements){0};
    api->requirements(device, uniform.buffer, &req);
    CHECK(!req.size);
    api->freeMemory(device, uniform.memory, NULL);
    api->destroyBuffer(device, storage.buffer, NULL);
    req = (VkMemoryRequirements){0};
    api->requirements(device, storage.buffer, &req);
    CHECK(!req.size);
    api->freeMemory(device, storage.memory, NULL);
    line("PASS: real native descriptor buffer/image/sampler writes and copies, pool/set lifecycle (no shader "
         "consumption)");
    return 0;
}
