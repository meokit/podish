// Opt-in small-budget integration, using the real Vulkan driver.
// No native allocation above the previously advertised 32 MiB limit.
static int memory_limits_probe(void* loader, VkPhysicalDevice physical, VkDevice device, VkQueue queue,
                               uint32_t family) {
    LOAD(vkGetPhysicalDeviceProperties);
    LOAD(vkGetDeviceProcAddr);
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkAllocateMemory);
    LOAD(vkFreeMemory);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkFlushMappedMemoryRanges);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkCreateBuffer);
    LOAD(vkDestroyBuffer);
    LOAD(vkGetBufferMemoryRequirements);
    LOAD(vkBindBufferMemory);
    LOAD(vkCreateCommandPool);
    LOAD(vkDestroyCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdCopyBuffer);
    LOAD(vkCmdFillBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkQueueSubmit);
    LOAD(vkQueueWaitIdle);
    VkPhysicalDeviceProperties props;
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceProperties(physical, &props);
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    uint32_t type = 0;
    VkMemoryPropertyFlags coherent = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    while (type < mp.memoryTypeCount && (mp.memoryTypes[type].propertyFlags & coherent) != coherent)
        type++;
    CHECK(type < mp.memoryTypeCount);
    CHECK(props.limits.maxMemoryAllocationCount == 1024);
    enum { Count = 1024, Small = 16 * 1024, Chunk = 256 * 1024, MapBytes = 2 * Chunk + 4096 };
    CHECK(mp.memoryHeaps[mp.memoryTypes[type].heapIndex].size == 64u * 1024u * 1024u);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = Small, .memoryTypeIndex = type};
    VkDeviceMemory small[Count];
    for (unsigned i = 0; i < Count; i++) {
        CHECK(vkAllocateMemory(device, &ai, NULL, &small[i]) == VK_SUCCESS && small[i]);
        for (unsigned j = 0; j < i; j++)
            CHECK(small[j] != small[i]);
    }
    for (unsigned i = 0; i < Count; i += 2) {
        vkFreeMemory(device, small[i], NULL);
        small[i] = VK_NULL_HANDLE;
    }
    for (unsigned i = 0; i < Count; i += 2) {
        CHECK(vkAllocateMemory(device, &ai, NULL, &small[i]) == VK_SUCCESS && small[i]);
        for (unsigned j = 0; j < Count; j++)
            CHECK(j == i || small[j] != small[i]);
    }

    // Use real allocations at both ends and in the middle of the full live
    // dictionary (including replaced handles). No extra VkDeviceMemory
    // object is needed to record/submit or read back these buffers.
    {
        const unsigned indices[3] = {0, Count / 2, Count - 1};
        VkBuffer used[3];
        VkBufferCreateInfo bi = {
            .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = 4096, .usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT};
        for (unsigned i = 0; i < 3; i++) {
            CHECK(vkCreateBuffer(device, &bi, NULL, &used[i]) == VK_SUCCESS);
            VkMemoryRequirements req;
            vkGetBufferMemoryRequirements(device, used[i], &req);
            CHECK(req.size <= Small && (req.memoryTypeBits & (1u << type)));
            CHECK(vkBindBufferMemory(device, used[i], small[indices[i]], 0) == VK_SUCCESS);
        }
        VkCommandPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
        VkCommandPool pool;
        CHECK(vkCreateCommandPool(device, &pi, NULL, &pool) == VK_SUCCESS);
        VkCommandBufferAllocateInfo ca = {
            .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
        VkCommandBuffer cmd;
        CHECK(vkAllocateCommandBuffers(device, &ca, &cmd) == VK_SUCCESS);
        VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
        for (unsigned i = 0; i < 3; i++)
            vkCmdFillBuffer(cmd, used[i], 0, 4096, 0x12345600u + i);
        VkMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                                   .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                                   .dstAccessMask = VK_ACCESS_HOST_READ_BIT};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &barrier, 0, NULL,
                             0, NULL);
        CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
        VkSubmitInfo submit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
        CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
        CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
        for (unsigned i = 0; i < 3; i++) {
            void* map;
            CHECK(vkMapMemory(device, small[indices[i]], 0, 4096, 0, &map) == VK_SUCCESS && map);
            for (unsigned j = 0; j < 1024; j++)
                CHECK(((const uint32_t*)map)[j] == 0x12345600u + i);
            vkUnmapMemory(device, small[indices[i]]);
        }
        vkDestroyCommandPool(device, pool, NULL);
        for (unsigned i = 0; i < 3; i++)
            vkDestroyBuffer(device, used[i], NULL);
        line("PASS: actual full allocation count, bound first/mid/last native GPU fills and readback");
    }
    for (unsigned i = 0; i < Count; i++)
        vkFreeMemory(device, small[i], NULL);
    line("PASS: 1024 actual native small allocations (16 MiB), free/reallocate half, release all");

    // One actual maximum-sized allocation; only bounded head/tail windows
    // are mapped, no allocation or CPU snapshot larger than existing limits.
    const VkDeviceSize maximum = 32u * 1024u * 1024u;
    ai.allocationSize = maximum;
    VkDeviceMemory large;
    CHECK(vkAllocateMemory(device, &ai, NULL, &large) == VK_SUCCESS && large);
    VkDeviceSize offsets[2] = {4096, maximum - MapBytes};
    for (unsigned i = 0; i < 2; i++) {
        void* map;
        CHECK(vkMapMemory(device, large, offsets[i], MapBytes, 0, &map) == VK_SUCCESS && map);
        uint32_t* words = map;
        for (unsigned j = 0; j < MapBytes / 4; j++)
            words[j] = (0x8ab10000u ^ j) + i;
        VkMappedMemoryRange flush = {
            .sType = VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE, .memory = large, .offset = offsets[i], .size = MapBytes};
        CHECK(vkFlushMappedMemoryRanges(device, 1, &flush) == VK_SUCCESS);
        vkUnmapMemory(device, large);
    }
    for (unsigned i = 0; i < 2; i++) {
        void* map;
        CHECK(vkMapMemory(device, large, offsets[i], MapBytes, 0, &map) == VK_SUCCESS && map);
        const uint32_t* words = map;
        for (unsigned j = 0; j < MapBytes / 4; j++)
            CHECK(words[j] == (0x8ab10000u ^ j) + i);
        vkUnmapMemory(device, large);
    }
    line("PASS: actual 32 MiB allocation, bounded nonzero-offset head/tail map-unmap-remap across chunks");
    // Peak native allocations remain within the preexisting 64 MiB device
    // budget. A further small, otherwise legal request must fail; releasing
    // one allocation restores the quota and permits a real native retry.
    VkDeviceMemory secondLarge, recovered = VK_NULL_HANDLE;
    CHECK(vkAllocateMemory(device, &ai, NULL, &secondLarge) == VK_SUCCESS && secondLarge);
    ai.allocationSize = Small;
    CHECK(vkAllocateMemory(device, &ai, NULL, &recovered) == VK_ERROR_OUT_OF_DEVICE_MEMORY && !recovered);
    vkFreeMemory(device, secondLarge, NULL);
    CHECK(vkAllocateMemory(device, &ai, NULL, &recovered) == VK_SUCCESS && recovered);
    vkFreeMemory(device, recovered, NULL);
    vkFreeMemory(device, large, NULL);
    line("PASS: actual 64 MiB device budget exhausted by legal allocations, OOM, release and native retry");

    // GPU readback crosses multiple 256 KiB chunks and not at their natural
    // alignment. Only the exact destination interval changes.
    enum { Bytes = 3 * Chunk + 64 };
    VkBuffer buffers[2];
    VkMemoryRequirements reqs[2];
    VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                             .size = Bytes,
                             .usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    for (unsigned i = 0; i < 2; i++) {
        CHECK(vkCreateBuffer(device, &bi, NULL, &buffers[i]) == VK_SUCCESS);
        vkGetBufferMemoryRequirements(device, buffers[i], &reqs[i]);
    }
    type = 0;
    while (type < mp.memoryTypeCount && (!(reqs[0].memoryTypeBits & reqs[1].memoryTypeBits & (1u << type)) ||
                                         (mp.memoryTypes[type].propertyFlags & coherent) != coherent))
        type++;
    CHECK(type < mp.memoryTypeCount);
    VkDeviceSize bindOffsets[2] = {0, (reqs[0].size + reqs[1].alignment - 1) & ~(reqs[1].alignment - 1)};
    ai.allocationSize = bindOffsets[1] + reqs[1].size;
    ai.memoryTypeIndex = type;
    VkDeviceMemory shared;
    CHECK(vkAllocateMemory(device, &ai, NULL, &shared) == VK_SUCCESS);
    PFN_vkBindBufferMemory2KHR bind2 =
        (PFN_vkBindBufferMemory2KHR)vkGetDeviceProcAddr(device, "vkBindBufferMemory2KHR");
    if (bind2) {
        VkBindBufferMemoryInfo binds[2];
        for (unsigned i = 0; i < 2; i++)
            binds[i] = (VkBindBufferMemoryInfo){.sType = VK_STRUCTURE_TYPE_BIND_BUFFER_MEMORY_INFO,
                                                .buffer = buffers[i],
                                                .memory = shared,
                                                .memoryOffset = bindOffsets[i]};
        CHECK(bind2(device, 2, binds) == VK_SUCCESS);
    } else
        for (unsigned i = 0; i < 2; i++)
            CHECK(vkBindBufferMemory(device, buffers[i], shared, bindOffsets[i]) == VK_SUCCESS);
    void* map;
    CHECK(vkMapMemory(device, shared, 0, VK_WHOLE_SIZE, 0, &map) == VK_SUCCESS);
    void* maps[2] = {map, (unsigned char*)map + bindOffsets[1]};
    for (unsigned i = 0; i < 2; i++) {
        uint32_t* words = maps[i];
        for (unsigned j = 0; j < Bytes / 4; j++)
            words[j] = i ? 0xaabbccdd : 0x19ac0000u ^ j;
    }
    VkCommandPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
    VkCommandPool pool;
    CHECK(vkCreateCommandPool(device, &pi, NULL, &pool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo ca = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBuffer cmd;
    CHECK(vkAllocateCommandBuffers(device, &ca, &cmd) == VK_SUCCESS);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    VkBufferCopy copy = {.srcOffset = 12, .dstOffset = 20, .size = Bytes - 40};
    vkCmdCopyBuffer(cmd, buffers[0], buffers[1], 1, &copy);
    VkMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                               .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                               .dstAccessMask = VK_ACCESS_HOST_READ_BIT};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &barrier, 0, NULL, 0,
                         NULL);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSubmitInfo si = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &si, 0) == VK_SUCCESS);
    CHECK(vkQueueWaitIdle(queue) == VK_SUCCESS);
    const uint32_t* words = maps[1];
    for (unsigned j = 0; j < Bytes / 4; j++) {
        uint32_t expected = j >= 5 && j < (Bytes - 20) / 4 ? 0x19ac0000u ^ (j - 2) : 0xaabbccdd;
        CHECK(words[j] == expected);
    }
    vkDestroyCommandPool(device, pool, NULL);
    vkDestroyBuffer(device, buffers[0], NULL);
    // The other buffer remains bound. Reuse the first buffer's exact
    // non-overlapping interval after native destruction.
    VkBuffer replacement;
    CHECK(vkCreateBuffer(device, &bi, NULL, &replacement) == VK_SUCCESS);
    VkMemoryRequirements replacementReq;
    vkGetBufferMemoryRequirements(device, replacement, &replacementReq);
    CHECK(replacementReq.size <= bindOffsets[1] && (replacementReq.memoryTypeBits & (1u << type)));
    CHECK(vkBindBufferMemory(device, replacement, shared, 0) == VK_SUCCESS);
    vkDestroyBuffer(device, replacement, NULL);
    vkDestroyBuffer(device, buffers[1], NULL);
    vkUnmapMemory(device, shared);
    vkFreeMemory(device, shared, NULL);
    line("PASS: two non-overlapping buffers on one native allocation, batch bind and replacement range reuse");
    line("PASS: native GPU copy across four bounded staging chunks, nonaligned ranges and untouched guards");
    return 0;
}
