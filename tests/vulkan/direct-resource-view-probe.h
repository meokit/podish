_Static_assert(sizeof(VkBufferViewCreateInfo) == 56, "LP64 buffer view");
_Static_assert(sizeof(VkSubresourceLayout) == 40, "LP64 subresource layout");

static int run_resource_views(PFN_vkGetPhysicalDeviceImageFormatProperties query, VkPhysicalDevice physical,
                              PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkDevice foreignDevice,
                              const struct api* api, const VkPhysicalDeviceMemoryProperties* mp, VkDeviceSize atom,
                              VkFormatProperties format) {
    LOAD(vkCreateBufferView);
    LOAD(vkDestroyBufferView);
    LOAD(vkCreateImage);
    LOAD(vkDestroyImage);
    LOAD(vkGetImageMemoryRequirements);
    LOAD(vkBindImageMemory);
    LOAD(vkGetImageSubresourceLayout);
    VkBufferUsageFlags usage = 0;
    if (format.bufferFeatures & VK_FORMAT_FEATURE_UNIFORM_TEXEL_BUFFER_BIT)
        usage |= VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT;
    if (format.bufferFeatures & VK_FORMAT_FEATURE_STORAGE_TEXEL_BUFFER_BIT)
        usage |= VK_BUFFER_USAGE_STORAGE_TEXEL_BUFFER_BIT;
    if (usage) {
        struct resource texel = {0};
        CHECK(make_resource_usage(api, device, mp, atom, 0, usage, &texel) == 0);
        VkBufferViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO,
                                     .buffer = texel.buffer,
                                     .format = VK_FORMAT_R8G8B8A8_UNORM,
                                     .offset = 0,
                                     .range = VK_WHOLE_SIZE};
        VkBufferView view = 0;
        vi.range = 3;
        CHECK(vkCreateBufferView(device, &vi, NULL, &view) < 0);
        vi.range = VK_WHOLE_SIZE;
        if (foreignDevice)
            CHECK(vkCreateBufferView(foreignDevice, &vi, NULL, &view) < 0);
        CHECK(vkCreateBufferView(device, &vi, NULL, (VkBufferView*)(uintptr_t)1) < 0);
        CHECK(vkCreateBufferView(device, &vi, NULL, &view) == VK_SUCCESS && view);
        api->destroyBuffer(device, texel.buffer, NULL); // live view protects parent
        VkMemoryRequirements req = {0};
        api->requirements(device, texel.buffer, &req);
        CHECK(req.size >= Bytes);
        vkDestroyBufferView(device, view, NULL);
        vkDestroyBufferView(device, view, NULL);
        api->destroyBuffer(device, texel.buffer, NULL);
        api->freeMemory(device, texel.memory, NULL);
        line("PASS: native RGBA texel buffer view and parent lifetime");
    } else
        line("SKIP: RGBA texel buffer format unsupported");
    VkImageUsageFlags imageUsage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    VkImageFormatProperties props = {0};
    VkResult qr =
        query(physical, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_TYPE_2D, VK_IMAGE_TILING_LINEAR, imageUsage, 0, &props);
    if (qr == VK_ERROR_FORMAT_NOT_SUPPORTED) {
        line("SKIP: native linear RGBA transfer format unavailable");
        return 0;
    }
    CHECK(qr == VK_SUCCESS);
    VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                            .imageType = VK_IMAGE_TYPE_2D,
                            .format = VK_FORMAT_R8G8B8A8_UNORM,
                            .extent = {17, 9, 1},
                            .mipLevels = 1,
                            .arrayLayers = 1,
                            .samples = VK_SAMPLE_COUNT_1_BIT,
                            .tiling = VK_IMAGE_TILING_LINEAR,
                            .usage = imageUsage};
    VkImage image = 0;
    CHECK(vkCreateImage(device, &ci, NULL, &image) == VK_SUCCESS && image);
    VkMemoryRequirements req = {0};
    vkGetImageMemoryRequirements(device, image, &req);
    uint32_t type = 0;
    while (type < mp->memoryTypeCount &&
           (!(req.memoryTypeBits & (1u << type)) || mp->memoryTypes[type].propertyFlags & ~0xfu))
        ++type;
    CHECK(type < mp->memoryTypeCount);
    VkMemoryAllocateInfo ai = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
    VkDeviceMemory memory = 0;
    CHECK(api->allocate(device, &ai, NULL, &memory) == VK_SUCCESS);
    CHECK(vkBindImageMemory(device, image, memory, 0) == VK_SUCCESS);
    VkImageSubresource sub = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0};
    VkSubresourceLayout layout = {0};
    if (foreignDevice) {
        vkGetImageSubresourceLayout(foreignDevice, image, &sub, &layout);
        CHECK(!layout.size);
    }
    sub.mipLevel = 1;
    vkGetImageSubresourceLayout(device, image, &sub, &layout);
    CHECK(!layout.size);
    sub.mipLevel = 0;
    vkGetImageSubresourceLayout(device, image, &sub, &layout);
    CHECK(layout.rowPitch >= 17 * 4 && layout.offset + layout.size <= req.size &&
          layout.size >= 8 * layout.rowPitch + 17 * 4);
    vkDestroyImage(device, image, NULL);
    api->freeMemory(device, memory, NULL);
    line("PASS: actual native linear image subresource layout (17x9)");
    return 0;
}
