// Shared query coverage for direct and stock Android loader personalities.
static int promoted_queries(PFN_vkGetInstanceProcAddr get, VkInstance instance, VkPhysicalDevice physical) {
#define QUERY(name)                                                                                                    \
    PFN_##name name = (PFN_##name)get(instance, #name);                                                                \
    CHECK(name)
    QUERY(vkEnumerateDeviceExtensionProperties);
    VkExtensionProperties extensions[32];
    uint32_t extensionCount = 32;
    CHECK(vkEnumerateDeviceExtensionProperties(physical, NULL, &extensionCount, extensions) == VK_SUCCESS);
    unsigned maintenanceBits = 0;
    extern int strcmp(const char*, const char*);
    for (uint32_t i = 0; i < extensionCount; i++) {
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_maintenance1") ? 1 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_maintenance2") ? 2 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_multiview") ? 4 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_create_renderpass2") ? 8 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_depth_stencil_resolve") ? 16 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_dynamic_rendering") ? 32 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_dedicated_allocation") ? 64 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_descriptor_update_template") ? 128 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_device_group") ? 256 : 0;
    }
    CHECK(maintenanceBits == 511);
    QUERY(vkGetPhysicalDeviceFeatures2KHR);
    QUERY(vkGetPhysicalDeviceProperties2KHR);
    QUERY(vkGetPhysicalDeviceMemoryProperties2KHR);
    QUERY(vkGetPhysicalDeviceQueueFamilyProperties2KHR);
    QUERY(vkGetPhysicalDeviceFormatProperties2KHR);
    QUERY(vkGetPhysicalDeviceImageFormatProperties2KHR);
    QUERY(vkGetPhysicalDeviceSparseImageFormatProperties2KHR);
    VkPhysicalDeviceDynamicRenderingFeatures dynamicRendering = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES};
    VkPhysicalDeviceMultiviewFeatures mv = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MULTIVIEW_FEATURES,
                                            .pNext = &dynamicRendering,
                                            .multiviewGeometryShader = VK_TRUE,
                                            .multiviewTessellationShader = VK_TRUE};
    VkPhysicalDeviceTimelineSemaphoreFeatures timeline = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES, .pNext = &mv};
    VkPhysicalDeviceSynchronization2Features sync2 = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES, .pNext = &timeline};
    VkPhysicalDeviceFeatures2 features = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, .pNext = &sync2};
    features.features.geometryShader = VK_TRUE;
    vkGetPhysicalDeviceFeatures2KHR(physical, &features);
    CHECK(dynamicRendering.dynamicRendering == VK_TRUE);
    CHECK(!features.features.robustBufferAccess && !features.features.geometryShader &&
          !features.features.sparseBinding && sync2.synchronization2 == VK_TRUE &&
          timeline.timelineSemaphore == VK_TRUE && mv.multiview == VK_TRUE && !mv.multiviewGeometryShader &&
          !mv.multiviewTessellationShader);
    VkPhysicalDeviceDepthStencilResolveProperties ds = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DEPTH_STENCIL_RESOLVE_PROPERTIES};
    VkPhysicalDeviceMultiviewProperties mp = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MULTIVIEW_PROPERTIES,
                                              .pNext = &ds};
    VkPhysicalDevicePointClippingProperties clipping = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_POINT_CLIPPING_PROPERTIES, .pNext = &mp};
    VkPhysicalDeviceTimelineSemaphoreProperties timelineProps = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_PROPERTIES, .pNext = &clipping};
    VkPhysicalDeviceMaintenance3Properties maintenance = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MAINTENANCE_3_PROPERTIES, .pNext = &timelineProps};
    VkPhysicalDeviceDriverProperties driver = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES,
                                               .pNext = &maintenance};
    VkPhysicalDeviceProperties2 properties = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,
                                              .pNext = &driver};
    vkGetPhysicalDeviceProperties2KHR(physical, &properties);
    CHECK(timelineProps.maxTimelineSemaphoreValueDifference >= UINT32_MAX);
    CHECK((ds.supportedDepthResolveModes & ds.supportedStencilResolveModes & VK_RESOLVE_MODE_SAMPLE_ZERO_BIT) != 0);
    CHECK(!(ds.supportedStencilResolveModes & VK_RESOLVE_MODE_AVERAGE_BIT));
    CHECK(mp.maxMultiviewViewCount == 6 && mp.maxMultiviewInstanceIndex >= ((1u << 27) - 1));
    CHECK(clipping.pointClippingBehavior == VK_POINT_CLIPPING_BEHAVIOR_USER_CLIP_PLANES_ONLY);
    CHECK(maintenance.maxPerSetDescriptors == 16 && maintenance.maxMemoryAllocationSize == 32u * 1024u * 1024u);
    CHECK(properties.properties.apiVersion == VK_API_VERSION_1_0 && driver.driverID == 28 && driver.driverName[0]);
    CHECK(properties.properties.limits.maxImageDimension2D <= 1024 &&
          properties.properties.limits.maxImageArrayLayers == 6 &&
          properties.properties.limits.maxMemoryAllocationCount == 64 &&
          properties.properties.limits.maxFramebufferWidth <= 1024 &&
          properties.properties.limits.maxFramebufferHeight <= 1024 &&
          properties.properties.limits.maxFramebufferLayers == 1 &&
          properties.properties.limits.maxColorAttachments == 1 &&
          properties.properties.limits.maxBoundDescriptorSets == 1 &&
          properties.properties.limits.maxPushConstantsSize <= 128 && properties.properties.limits.maxViewports == 1);
    VkPhysicalDeviceMemoryProperties2 memory = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MEMORY_PROPERTIES_2};
    vkGetPhysicalDeviceMemoryProperties2KHR(physical, &memory);
    CHECK(memory.memoryProperties.memoryTypeCount > 0);
    uint32_t count = 0;
    vkGetPhysicalDeviceQueueFamilyProperties2KHR(physical, &count, NULL);
    CHECK(count > 0);
    VkQueueFamilyProperties2 queue = {.sType = VK_STRUCTURE_TYPE_QUEUE_FAMILY_PROPERTIES_2};
    count = 1;
    vkGetPhysicalDeviceQueueFamilyProperties2KHR(physical, &count, &queue);
    CHECK(count == 1 && queue.queueFamilyProperties.queueCount == 1);
    VkFormatProperties2 format = {.sType = VK_STRUCTURE_TYPE_FORMAT_PROPERTIES_2};
    vkGetPhysicalDeviceFormatProperties2KHR(physical, VK_FORMAT_R8G8B8A8_UNORM, &format);
    CHECK(format.formatProperties.optimalTilingFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT);
    VkFormatFeatureFlags transferBits = VK_FORMAT_FEATURE_TRANSFER_SRC_BIT | VK_FORMAT_FEATURE_TRANSFER_DST_BIT;
    CHECK((format.formatProperties.optimalTilingFeatures & transferBits) == transferBits);
    CHECK((format.formatProperties.linearTilingFeatures & transferBits) == transferBits);
    VkPhysicalDeviceImageFormatInfo2 input = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_IMAGE_FORMAT_INFO_2,
                                              .format = VK_FORMAT_R8G8B8A8_UNORM,
                                              .type = VK_IMAGE_TYPE_2D,
                                              .tiling = VK_IMAGE_TILING_OPTIMAL,
                                              .usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT};
    VkImageFormatProperties2 image = {.sType = VK_STRUCTURE_TYPE_IMAGE_FORMAT_PROPERTIES_2};
    CHECK(vkGetPhysicalDeviceImageFormatProperties2KHR(physical, &input, &image) == VK_SUCCESS);
    CHECK(image.imageFormatProperties.maxExtent.width >= 32);
    VkPhysicalDeviceSparseImageFormatInfo2 sparse = {.sType =
                                                         VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SPARSE_IMAGE_FORMAT_INFO_2,
                                                     .format = input.format,
                                                     .type = input.type,
                                                     .samples = VK_SAMPLE_COUNT_1_BIT,
                                                     .usage = input.usage,
                                                     .tiling = input.tiling};
    count = 99;
    vkGetPhysicalDeviceSparseImageFormatProperties2KHR(physical, &sparse, &count, NULL);
    CHECK(count == 0);
    line("PASS: promoted Properties2/Features2/memory/queue/format queries and actual driver identity");
#undef QUERY
    return 0;
}
