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
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_storage_buffer_storage_class") ? 512 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_16bit_storage") ? 1024 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_relaxed_block_layout") ? 2048 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_KHR_shader_draw_parameters") ? 4096 : 0;
        maintenanceBits |= !strcmp(extensions[i].extensionName, "VK_EXT_shader_viewport_index_layer") ? 8192 : 0;
        CHECK(strcmp(extensions[i].extensionName, "VK_KHR_external_memory"));
        CHECK(strcmp(extensions[i].extensionName, "VK_KHR_external_fence"));
        CHECK(strcmp(extensions[i].extensionName, "VK_KHR_external_semaphore"));
    }
    CHECK(maintenanceBits == 16383);
    QUERY(vkGetPhysicalDeviceFeatures2KHR);
    QUERY(vkGetPhysicalDeviceFeatures);
    QUERY(vkGetPhysicalDeviceProperties2KHR);
    QUERY(vkGetPhysicalDeviceProperties);
    QUERY(vkGetPhysicalDeviceMemoryProperties);
    QUERY(vkGetPhysicalDeviceMemoryProperties2KHR);
    QUERY(vkGetPhysicalDeviceQueueFamilyProperties2KHR);
    QUERY(vkGetPhysicalDeviceFormatProperties2KHR);
    QUERY(vkGetPhysicalDeviceImageFormatProperties2KHR);
    QUERY(vkGetPhysicalDeviceSparseImageFormatProperties2KHR);
    QUERY(vkGetPhysicalDeviceExternalBufferPropertiesKHR);
    QUERY(vkGetPhysicalDeviceExternalFencePropertiesKHR);
    QUERY(vkGetPhysicalDeviceExternalSemaphorePropertiesKHR);
    VkPhysicalDevice16BitStorageFeatures storage16 = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_16BIT_STORAGE_FEATURES,
                                                      .uniformAndStorageBuffer16BitAccess = VK_TRUE,
                                                      .storagePushConstant16 = VK_TRUE,
                                                      .storageInputOutput16 = VK_TRUE};
    VkPhysicalDeviceDynamicRenderingFeatures dynamicRendering = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES, .pNext = &storage16};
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
    CHECK(storage16.storageBuffer16BitAccess && !storage16.uniformAndStorageBuffer16BitAccess &&
          !storage16.storagePushConstant16 && !storage16.storageInputOutput16);
    CHECK(dynamicRendering.dynamicRendering == VK_TRUE);
    CHECK(features.features.robustBufferAccess && features.features.independentBlend &&
          !features.features.geometryShader && !features.features.sparseBinding && sync2.synchronization2 == VK_TRUE &&
          timeline.timelineSemaphore == VK_TRUE && mv.multiview == VK_TRUE && !mv.multiviewGeometryShader &&
          !mv.multiviewTessellationShader);
    VkPhysicalDeviceFeatures baseFeatures = {0};
    vkGetPhysicalDeviceFeatures(physical, &baseFeatures);
    CHECK(baseFeatures.robustBufferAccess && baseFeatures.independentBlend && !baseFeatures.geometryShader);
    VkPhysicalDeviceIDProperties id = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES};
    VkPhysicalDeviceDepthStencilResolveProperties ds = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DEPTH_STENCIL_RESOLVE_PROPERTIES, .pNext = &id};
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
    uint8_t nonzeroDevice = 0, nonzeroDriver = 0, differs = 0;
    for (unsigned i = 0; i < VK_UUID_SIZE; i++) {
        nonzeroDevice |= id.deviceUUID[i];
        nonzeroDriver |= id.driverUUID[i];
        differs |= id.deviceUUID[i] ^ id.driverUUID[i];
    }
    CHECK(nonzeroDevice && nonzeroDriver && differs && !id.deviceLUIDValid && !id.deviceNodeMask);
    VkPhysicalDeviceIDProperties id2 = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES};
    VkPhysicalDeviceProperties2 idRoot = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2, .pNext = &id2};
    vkGetPhysicalDeviceProperties2KHR(physical, &idRoot);
    for (unsigned i = 0; i < VK_UUID_SIZE; i++)
        CHECK(id.deviceUUID[i] == id2.deviceUUID[i] && id.driverUUID[i] == id2.driverUUID[i]);
    CHECK(timelineProps.maxTimelineSemaphoreValueDifference >= UINT32_MAX);
    CHECK((ds.supportedDepthResolveModes & ds.supportedStencilResolveModes & VK_RESOLVE_MODE_SAMPLE_ZERO_BIT) != 0);
    CHECK(!(ds.supportedStencilResolveModes & VK_RESOLVE_MODE_AVERAGE_BIT));
    CHECK(mp.maxMultiviewViewCount == 6 && mp.maxMultiviewInstanceIndex >= ((1u << 27) - 1));
    CHECK(clipping.pointClippingBehavior == VK_POINT_CLIPPING_BEHAVIOR_USER_CLIP_PLANES_ONLY);
    CHECK(maintenance.maxPerSetDescriptors == 1024 && maintenance.maxMemoryAllocationSize == 32u * 1024u * 1024u);
    CHECK(properties.properties.apiVersion == VK_API_VERSION_1_0 && driver.driverID == 28 && driver.driverName[0]);
    CHECK(properties.properties.limits.maxImageDimension2D == 2048 &&
          properties.properties.limits.maxImageDimensionCube == 512 &&
          properties.properties.limits.maxImageArrayLayers == 256 &&
          properties.properties.limits.maxMemoryAllocationCount == 2048 &&
          properties.properties.limits.maxFramebufferWidth == 2048 &&
          properties.properties.limits.maxFramebufferHeight == 2048 &&
          properties.properties.limits.maxFramebufferLayers == 256 &&
          properties.properties.limits.maxColorAttachments == 8 &&
          properties.properties.limits.maxFragmentOutputAttachments == 8 &&
          properties.properties.limits.maxBoundDescriptorSets == 4 &&
          properties.properties.limits.maxVertexInputAttributes == 16 &&
          properties.properties.limits.maxVertexInputBindings == 16 &&
          properties.properties.limits.maxVertexInputAttributeOffset == 2047 &&
          properties.properties.limits.maxVertexInputBindingStride == 2048 &&
          properties.properties.limits.maxDrawIndexedIndexValue == 1023 &&
          properties.properties.limits.maxVertexOutputComponents == 64 &&
          properties.properties.limits.maxFragmentInputComponents == 64 &&
          properties.properties.limits.pointSizeRange[0] == 1 && properties.properties.limits.pointSizeRange[1] == 1 &&
          properties.properties.limits.lineWidthRange[0] == 1 && properties.properties.limits.lineWidthRange[1] == 1 &&
          properties.properties.limits.maxPushConstantsSize <= 128 && properties.properties.limits.maxViewports == 1);
    CHECK(properties.properties.limits.maxPerStageDescriptorStorageImages == 4 &&
          properties.properties.limits.maxDescriptorSetStorageImages == 4 &&
          properties.properties.limits.maxPerStageDescriptorInputAttachments == 4 &&
          properties.properties.limits.maxDescriptorSetInputAttachments == 4 &&
          properties.properties.limits.maxPerStageDescriptorSamplers == 48 &&
          properties.properties.limits.maxPerStageDescriptorSampledImages == 48 &&
          properties.properties.limits.maxDescriptorSetSamplers == 96 &&
          properties.properties.limits.maxDescriptorSetSampledImages == 96 &&
          properties.properties.limits.maxPerStageDescriptorUniformBuffers == 72 &&
          properties.properties.limits.maxDescriptorSetUniformBuffers == 72 &&
          properties.properties.limits.maxPerStageDescriptorStorageBuffers == 1025 &&
          properties.properties.limits.maxDescriptorSetStorageBuffers == 1025 &&
          properties.properties.limits.maxPerStageResources == 1025);
    CHECK(properties.properties.limits.maxStorageBufferRange <= 16u * 1024u * 1024u &&
          properties.properties.limits.maxTexelBufferElements <= 4u * 1024u * 1024u);
    VkPhysicalDeviceProperties coreProperties = {0};
    vkGetPhysicalDeviceProperties(physical, &coreProperties);
    CHECK(coreProperties.limits.maxImageDimension2D == properties.properties.limits.maxImageDimension2D &&
          coreProperties.limits.maxMemoryAllocationCount == properties.properties.limits.maxMemoryAllocationCount &&
          coreProperties.limits.maxStorageBufferRange == properties.properties.limits.maxStorageBufferRange);
    VkPhysicalDeviceMemoryProperties2 memory = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MEMORY_PROPERTIES_2};
    vkGetPhysicalDeviceMemoryProperties2KHR(physical, &memory);
    CHECK(memory.memoryProperties.memoryTypeCount > 0);
    VkPhysicalDeviceMemoryProperties coreMemory = {0};
    vkGetPhysicalDeviceMemoryProperties(physical, &coreMemory);
    CHECK(coreMemory.memoryTypeCount == memory.memoryProperties.memoryTypeCount &&
          coreMemory.memoryHeapCount == memory.memoryProperties.memoryHeapCount);
    for (unsigned i = 0; i < coreMemory.memoryHeapCount; i++)
        CHECK(coreMemory.memoryHeaps[i].size == memory.memoryProperties.memoryHeaps[i].size &&
              coreMemory.memoryHeaps[i].size <= 64u * 1024u * 1024u);
    line("PASS: consistent physical capability profile across standard and Properties2 / MemoryProperties2 queries");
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
    const VkFormat extraFormats[] = {VK_FORMAT_R8G8B8A8_SRGB, VK_FORMAT_B8G8R8A8_UNORM, VK_FORMAT_B8G8R8A8_SRGB};
    input.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
    for (unsigned i = 0; i < 3; i++) {
        input.format = extraFormats[i];
        CHECK(vkGetPhysicalDeviceImageFormatProperties2KHR(physical, &input, &image) == VK_SUCCESS);
        CHECK(image.imageFormatProperties.maxExtent.width >= 2 &&
              image.imageFormatProperties.sampleCounts == VK_SAMPLE_COUNT_1_BIT);
        input.usage |= VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
        CHECK(vkGetPhysicalDeviceImageFormatProperties2KHR(physical, &input, &image) == VK_SUCCESS);
        CHECK(image.imageFormatProperties.sampleCounts == VK_SAMPLE_COUNT_1_BIT);
        input.usage &= ~VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
    }
    for (VkFormat compressed = VK_FORMAT_ETC2_R8G8B8_UNORM_BLOCK; compressed <= VK_FORMAT_EAC_R11G11_SNORM_BLOCK;
         compressed++) {
        input.format = compressed;
        CHECK(vkGetPhysicalDeviceImageFormatProperties2KHR(physical, &input, &image) == VK_SUCCESS);
        CHECK(image.imageFormatProperties.maxMipLevels >= 2 &&
              image.imageFormatProperties.sampleCounts == VK_SAMPLE_COUNT_1_BIT);
        input.usage |= VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
        CHECK(vkGetPhysicalDeviceImageFormatProperties2KHR(physical, &input, &image) == VK_ERROR_FORMAT_NOT_SUPPORTED);
        input.usage &= ~VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
    }
    for (VkFormat astc = VK_FORMAT_ASTC_4x4_UNORM_BLOCK; astc <= VK_FORMAT_ASTC_12x12_SRGB_BLOCK; astc++) {
        input.format = astc;
        CHECK(vkGetPhysicalDeviceImageFormatProperties2KHR(physical, &input, &image) == VK_SUCCESS);
        CHECK(image.imageFormatProperties.maxMipLevels >= 2 &&
              image.imageFormatProperties.sampleCounts == VK_SAMPLE_COUNT_1_BIT);
        input.usage |= VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
        CHECK(vkGetPhysicalDeviceImageFormatProperties2KHR(physical, &input, &image) == VK_ERROR_FORMAT_NOT_SUPPORTED);
        input.usage &= ~VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
    }
    CHECK(!baseFeatures.textureCompressionETC2 && !baseFeatures.textureCompressionASTC_LDR &&
          !baseFeatures.textureCompressionBC);
    input.format = VK_FORMAT_R8G8B8A8_UNORM;
    input.flags = VK_IMAGE_CREATE_CUBE_COMPATIBLE_BIT;
    input.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    CHECK(vkGetPhysicalDeviceImageFormatProperties2KHR(physical, &input, &image) == VK_SUCCESS);
    CHECK(image.imageFormatProperties.maxExtent.width == 512 && image.imageFormatProperties.maxArrayLayers >= 6 &&
          image.imageFormatProperties.maxMipLevels >= 4 &&
          image.imageFormatProperties.sampleCounts == VK_SAMPLE_COUNT_1_BIT);
    input.flags = 0;
    input.usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    line("PASS: promoted cube-compatible image format capability intersects real native query and guest cap");
    VkPhysicalDeviceExternalBufferInfo externalBuffer = {.sType =
                                                             VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_BUFFER_INFO,
                                                         .usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
                                                         .handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT};
    VkExternalBufferProperties externalBufferProps = {
        .sType = VK_STRUCTURE_TYPE_EXTERNAL_BUFFER_PROPERTIES,
        .externalMemoryProperties = {.externalMemoryFeatures = UINT32_MAX,
                                     .exportFromImportedHandleTypes = UINT32_MAX,
                                     .compatibleHandleTypes = UINT32_MAX}};
    vkGetPhysicalDeviceExternalBufferPropertiesKHR(physical, &externalBuffer, &externalBufferProps);
    CHECK(!externalBufferProps.externalMemoryProperties.externalMemoryFeatures &&
          !externalBufferProps.externalMemoryProperties.exportFromImportedHandleTypes &&
          externalBufferProps.externalMemoryProperties.compatibleHandleTypes == externalBuffer.handleType);
    externalBuffer.handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_HOST_MAPPED_FOREIGN_MEMORY_BIT_EXT;
    vkGetPhysicalDeviceExternalBufferPropertiesKHR(physical, &externalBuffer, &externalBufferProps);
    CHECK(!externalBufferProps.externalMemoryProperties.externalMemoryFeatures &&
          !externalBufferProps.externalMemoryProperties.exportFromImportedHandleTypes &&
          externalBufferProps.externalMemoryProperties.compatibleHandleTypes == externalBuffer.handleType);
    VkPhysicalDeviceExternalFenceInfo externalFence = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_FENCE_INFO,
                                                       .handleType = VK_EXTERNAL_FENCE_HANDLE_TYPE_SYNC_FD_BIT};
    VkExternalFenceProperties externalFenceProps = {.sType = VK_STRUCTURE_TYPE_EXTERNAL_FENCE_PROPERTIES,
                                                    .externalFenceFeatures = UINT32_MAX,
                                                    .exportFromImportedHandleTypes = UINT32_MAX,
                                                    .compatibleHandleTypes = UINT32_MAX};
    vkGetPhysicalDeviceExternalFencePropertiesKHR(physical, &externalFence, &externalFenceProps);
    CHECK(!externalFenceProps.externalFenceFeatures && !externalFenceProps.exportFromImportedHandleTypes &&
          !externalFenceProps.compatibleHandleTypes);
    VkPhysicalDeviceExternalSemaphoreInfo externalSemaphore = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_SEMAPHORE_INFO,
        .handleType = VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_FD_BIT};
    VkExternalSemaphoreProperties externalSemaphoreProps = {.sType = VK_STRUCTURE_TYPE_EXTERNAL_SEMAPHORE_PROPERTIES,
                                                            .externalSemaphoreFeatures = UINT32_MAX,
                                                            .exportFromImportedHandleTypes = UINT32_MAX,
                                                            .compatibleHandleTypes = UINT32_MAX};
    vkGetPhysicalDeviceExternalSemaphorePropertiesKHR(physical, &externalSemaphore, &externalSemaphoreProps);
    CHECK(!externalSemaphoreProps.externalSemaphoreFeatures && !externalSemaphoreProps.exportFromImportedHandleTypes &&
          !externalSemaphoreProps.compatibleHandleTypes);
#ifdef PODISH_VK_DIRECT_PROMOTED
    externalBuffer.handleType =
        VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT | VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_WIN32_BIT;
    externalBufferProps.externalMemoryProperties.externalMemoryFeatures = UINT32_MAX;
    vkGetPhysicalDeviceExternalBufferPropertiesKHR(physical, &externalBuffer, &externalBufferProps);
    CHECK(externalBufferProps.externalMemoryProperties.externalMemoryFeatures ==
          UINT32_MAX); // invalid multi-bit type never writes
#endif
    VkPhysicalDeviceExternalImageFormatInfo externalImage = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_IMAGE_FORMAT_INFO,
        .handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT};
    VkExternalImageFormatProperties externalImageProps = {
        .sType = VK_STRUCTURE_TYPE_EXTERNAL_IMAGE_FORMAT_PROPERTIES,
        .externalMemoryProperties = {.externalMemoryFeatures = UINT32_MAX}};
    input.pNext = &externalImage;
    image.pNext = &externalImageProps;
    CHECK(vkGetPhysicalDeviceImageFormatProperties2KHR(physical, &input, &image) == VK_ERROR_FORMAT_NOT_SUPPORTED);
    CHECK(image.imageFormatProperties.maxExtent.width == 0 && image.imageFormatProperties.maxMipLevels == 0 &&
          image.imageFormatProperties.maxResourceSize == 0);
    externalImage.handleType = 0; // regular image query; external output ignored
    externalImageProps.externalMemoryProperties.externalMemoryFeatures = UINT32_MAX;
    CHECK(vkGetPhysicalDeviceImageFormatProperties2KHR(physical, &input, &image) == VK_SUCCESS);
    CHECK(image.imageFormatProperties.maxExtent.width >= 32 &&
          externalImageProps.externalMemoryProperties.externalMemoryFeatures == UINT32_MAX);
    input.pNext = NULL;
    image.pNext = NULL;
    line("PASS: actual external memory/fence/semaphore capabilities intersect empty guest generic import/export "
         "domain, stable virtual device ID and image rejection");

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
