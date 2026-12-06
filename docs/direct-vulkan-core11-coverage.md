# Vulkan 1.1 coverage matrix

> Historical restricted implementation: superseded by [Vulkan lightweight passthrough](vulkan-lightweight-passthrough.md).

Historical output of the former restricted-profile coverage generator. This is an audit of the restricted profile, not a CTS result.
Native measurements: checked-in KosmicKrisp M5 Max Mesa 26.2.7 capability snapshot. Runtime exposure is still capability-gated.
Core advertising remains 1.0; inherited mandatory 1.0 limits/semantics also block a 1.1 claim.

## All 28 new core commands

| Core name | Core exported | Guest KHR alias exported | Semantics |
|---|---|---|---|
| vkBindBufferMemory2 | no | vkBindBufferMemory2KHR | KHR native requirements / bind / trim |
| vkBindImageMemory2 | no | vkBindImageMemory2KHR | KHR native requirements / bind / trim |
| vkCmdDispatchBase | no | vkCmdDispatchBaseKHR | KHR actual singleton mask/DispatchBase; peer query has no legal singleton indices |
| vkCmdSetDeviceMask | no | vkCmdSetDeviceMaskKHR | KHR actual singleton mask/DispatchBase; peer query has no legal singleton indices |
| vkCreateDescriptorUpdateTemplate | no | vkCreateDescriptorUpdateTemplateKHR | KHR native descriptor template; bounded entries and typed snapshot |
| vkCreateSamplerYcbcrConversion | no | — | optional YCbCr feature disabled; core commands missing |
| vkDestroyDescriptorUpdateTemplate | no | vkDestroyDescriptorUpdateTemplateKHR | KHR native descriptor template; bounded entries and typed snapshot |
| vkDestroySamplerYcbcrConversion | no | — | optional YCbCr feature disabled; core commands missing |
| vkEnumerateInstanceVersion | yes | — | version-only (returns 1.0) |
| vkEnumeratePhysicalDeviceGroups | no | vkEnumeratePhysicalDeviceGroupsKHR | KHR actual singleton group enumeration |
| vkGetBufferMemoryRequirements2 | no | vkGetBufferMemoryRequirements2KHR | KHR native requirements / bind / trim |
| vkGetDescriptorSetLayoutSupport | no | vkGetDescriptorSetLayoutSupportKHR | KHR native requirements / bind / trim |
| vkGetDeviceGroupPeerMemoryFeatures | no | vkGetDeviceGroupPeerMemoryFeaturesKHR | KHR actual singleton mask/DispatchBase; peer query has no legal singleton indices |
| vkGetDeviceQueue2 | no | — | native queue2 backend verified; core spelling remains gated |
| vkGetImageMemoryRequirements2 | no | vkGetImageMemoryRequirements2KHR | KHR native requirements / bind / trim |
| vkGetImageSparseMemoryRequirements2 | no | vkGetImageSparseMemoryRequirements2KHR | KHR native requirements / bind / trim |
| vkGetPhysicalDeviceExternalBufferProperties | no | vkGetPhysicalDeviceExternalBufferPropertiesKHR | KHR actual native capability query, no guest generic handle interop |
| vkGetPhysicalDeviceExternalFenceProperties | no | vkGetPhysicalDeviceExternalFencePropertiesKHR | KHR actual native capability query, no guest generic handle interop |
| vkGetPhysicalDeviceExternalSemaphoreProperties | no | vkGetPhysicalDeviceExternalSemaphorePropertiesKHR | KHR actual native capability query, no guest generic handle interop |
| vkGetPhysicalDeviceFeatures2 | no | vkGetPhysicalDeviceFeatures2KHR | KHR bounded queries |
| vkGetPhysicalDeviceFormatProperties2 | no | vkGetPhysicalDeviceFormatProperties2KHR | KHR bounded queries |
| vkGetPhysicalDeviceImageFormatProperties2 | no | vkGetPhysicalDeviceImageFormatProperties2KHR | KHR bounded queries |
| vkGetPhysicalDeviceMemoryProperties2 | no | vkGetPhysicalDeviceMemoryProperties2KHR | KHR bounded queries |
| vkGetPhysicalDeviceProperties2 | no | vkGetPhysicalDeviceProperties2KHR | KHR bounded queries |
| vkGetPhysicalDeviceQueueFamilyProperties2 | no | vkGetPhysicalDeviceQueueFamilyProperties2KHR | KHR bounded queries |
| vkGetPhysicalDeviceSparseImageFormatProperties2 | no | vkGetPhysicalDeviceSparseImageFormatProperties2KHR | KHR bounded queries |
| vkTrimCommandPool | no | vkTrimCommandPoolKHR | KHR native requirements / bind / trim |
| vkUpdateDescriptorSetWithTemplate | no | vkUpdateDescriptorSetWithTemplateKHR | KHR native descriptor template; bounded entries and typed snapshot |

## All promoted extension groups

| Extension | Guest semantic status | Registry dependency | Registry extra commands outside core 1.1 |
|---|---|---|---|
| VK_KHR_16bit_storage | native-gated storageBuffer16BitAccess; flat bounded scalar/vector storage; other three bits disabled | (VK_KHR_get_physical_device_properties2+VK_KHR_storage_buffer_storage_class),VK_VERSION_1_1 | — |
| VK_KHR_bind_memory2 | bounded batches; device-group/plane pNext absent | — | — |
| VK_KHR_dedicated_allocation | native dedicated requirements and typed dedicated binding; ordinary owned resources | VK_KHR_get_memory_requirements2,VK_VERSION_1_1 | — |
| VK_KHR_descriptor_update_template | native template, typed snapshot and lifetime; no push descriptors | — | vkCmdPushDescriptorSetWithTemplateKHR |
| VK_KHR_device_group | native singleton mask, allocation/bind/submit/render chains, DispatchBase + DeviceIndex shader; no WSI/peer domain | VK_KHR_device_group_creation | vkAcquireNextImage2KHR, vkGetDeviceGroupPresentCapabilitiesKHR, vkGetDeviceGroupSurfacePresentModesKHR, vkGetPhysicalDevicePresentRectanglesKHR |
| VK_KHR_device_group_creation | actual native singleton groups and group device-create chain; multi-device absent | — | — |
| VK_KHR_external_fence | disabled: no guest native external handles | VK_KHR_external_fence_capabilities | — |
| VK_KHR_external_fence_capabilities | actual native query / virtual ID; no guest import/export | VK_KHR_get_physical_device_properties2,VK_VERSION_1_1 | — |
| VK_KHR_external_memory | disabled: private PGR1 is not generic external memory | VK_KHR_external_memory_capabilities,VK_VERSION_1_1 | — |
| VK_KHR_external_memory_capabilities | actual buffer/image query / virtual ID; no guest import/export | VK_KHR_get_physical_device_properties2,VK_VERSION_1_1 | — |
| VK_KHR_external_semaphore | disabled: no guest native external handles | VK_KHR_external_semaphore_capabilities | — |
| VK_KHR_external_semaphore_capabilities | actual native query / virtual ID; no guest import/export | VK_KHR_get_physical_device_properties2,VK_VERSION_1_1 | — |
| VK_KHR_get_memory_requirements2 | bounded native object queries; dedicated chain implemented, plane absent | — | — |
| VK_KHR_get_physical_device_properties2 | bounded core and selected chains including external ID; subgroup/protected absent | — | — |
| VK_KHR_maintenance1 | native trim, negative viewport, transfer queries; restricted limits | — | — |
| VK_KHR_maintenance2 | view usage + mixed depth/stencil; tessellation/input attachment absent | — | — |
| VK_KHR_maintenance3 | native layout query; limits below mandatory minima | VK_KHR_get_physical_device_properties2,VK_VERSION_1_1 | — |
| VK_KHR_multiview | six views and minimum instance index tested; limited shader/attachment domain | VK_KHR_get_physical_device_properties2,VK_VERSION_1_1 | — |
| VK_KHR_relaxed_block_layout | trusted Vulkan1.0 relaxed-block options / core1.1 env; actual bounded scalar/vector storage, uniform and push | — | — |
| VK_KHR_sampler_ycbcr_conversion | disabled: multiplanar resource/sampling path absent | (VK_KHR_maintenance1+VK_KHR_bind_memory2+VK_KHR_get_memory_requirements2+VK_KHR_get_physical_device_properties2),VK_VERSION_1_1 | — |
| VK_KHR_shader_draw_parameters | native-gated KHR extension, real bounded vertex builtins; core feature query remains gated | — | — |
| VK_KHR_storage_buffer_storage_class | standard extension: SPIR-V 1.0 StorageBuffer + Block, bounded static descriptors | — | — |
| VK_KHR_variable_pointers | disabled: validator/resource policy absent | (VK_KHR_get_physical_device_properties2+VK_KHR_storage_buffer_storage_class),VK_VERSION_1_1 | — |

## All registry core 1.1 types

ABI-reviewed means listed in the generated LP64 audit; not complete pNext semantics. Group references use the preceding table.

| Type | LP64 audit | Group / disposition |
|---|---|---|
| VK_API_VERSION_1_1 | — | not advertised |
| VkBindBufferMemoryDeviceGroupInfo | yes | VK_KHR_device_group |
| VkBindBufferMemoryInfo | yes | VK_KHR_bind_memory2 |
| VkBindImageMemoryDeviceGroupInfo | yes | VK_KHR_device_group |
| VkBindImageMemoryInfo | yes | VK_KHR_bind_memory2 |
| VkBindImagePlaneMemoryInfo | — | VK_KHR_sampler_ycbcr_conversion |
| VkBufferMemoryRequirementsInfo2 | yes | VK_KHR_get_memory_requirements2 |
| VkChromaLocation | — | VK_KHR_sampler_ycbcr_conversion |
| VkCommandPoolTrimFlags | — | VK_KHR_maintenance1 |
| VkDescriptorSetLayoutSupport | yes | VK_KHR_maintenance3 |
| VkDescriptorUpdateTemplate | — | VK_KHR_descriptor_update_template |
| VkDescriptorUpdateTemplateCreateFlags | — | VK_KHR_descriptor_update_template |
| VkDescriptorUpdateTemplateCreateInfo | yes | VK_KHR_descriptor_update_template |
| VkDescriptorUpdateTemplateEntry | yes | VK_KHR_descriptor_update_template |
| VkDescriptorUpdateTemplateType | — | VK_KHR_descriptor_update_template |
| VkDeviceGroupBindSparseInfo | — | VK_KHR_device_group |
| VkDeviceGroupCommandBufferBeginInfo | yes | VK_KHR_device_group |
| VkDeviceGroupDeviceCreateInfo | yes | VK_KHR_device_group_creation |
| VkDeviceGroupRenderPassBeginInfo | yes | VK_KHR_device_group |
| VkDeviceGroupSubmitInfo | yes | VK_KHR_device_group |
| VkDeviceQueueCreateFlagBits | — | protected memory disabled |
| VkDeviceQueueInfo2 | yes | reviewed native queue2 identity and guest validation; core spelling gated |
| VkExportFenceCreateInfo | — | VK_KHR_external_fence |
| VkExportMemoryAllocateInfo | — | VK_KHR_external_memory |
| VkExportSemaphoreCreateInfo | — | VK_KHR_external_semaphore |
| VkExternalBufferProperties | yes | VK_KHR_external_memory_capabilities |
| VkExternalFenceFeatureFlagBits | — | VK_KHR_external_fence_capabilities |
| VkExternalFenceFeatureFlags | — | VK_KHR_external_fence_capabilities |
| VkExternalFenceHandleTypeFlagBits | — | VK_KHR_external_fence_capabilities |
| VkExternalFenceHandleTypeFlags | — | VK_KHR_external_fence_capabilities |
| VkExternalFenceProperties | yes | VK_KHR_external_fence_capabilities |
| VkExternalImageFormatProperties | yes | VK_KHR_external_memory_capabilities |
| VkExternalMemoryBufferCreateInfo | — | VK_KHR_external_memory |
| VkExternalMemoryFeatureFlagBits | — | VK_KHR_external_memory_capabilities |
| VkExternalMemoryFeatureFlags | — | VK_KHR_external_memory_capabilities |
| VkExternalMemoryHandleTypeFlagBits | — | VK_KHR_external_memory_capabilities |
| VkExternalMemoryHandleTypeFlags | — | VK_KHR_external_memory_capabilities |
| VkExternalMemoryImageCreateInfo | — | VK_KHR_external_memory |
| VkExternalMemoryProperties | — | VK_KHR_external_memory_capabilities |
| VkExternalSemaphoreFeatureFlagBits | — | VK_KHR_external_semaphore_capabilities |
| VkExternalSemaphoreFeatureFlags | — | VK_KHR_external_semaphore_capabilities |
| VkExternalSemaphoreHandleTypeFlagBits | — | VK_KHR_external_semaphore_capabilities |
| VkExternalSemaphoreHandleTypeFlags | — | VK_KHR_external_semaphore_capabilities |
| VkExternalSemaphoreProperties | yes | VK_KHR_external_semaphore_capabilities |
| VkFenceImportFlagBits | — | VK_KHR_external_fence |
| VkFenceImportFlags | — | VK_KHR_external_fence |
| VkFormatProperties2 | yes | VK_KHR_get_physical_device_properties2 |
| VkImageFormatProperties2 | yes | VK_KHR_get_physical_device_properties2 |
| VkImageMemoryRequirementsInfo2 | yes | VK_KHR_get_memory_requirements2 |
| VkImagePlaneMemoryRequirementsInfo | — | VK_KHR_sampler_ycbcr_conversion |
| VkImageSparseMemoryRequirementsInfo2 | yes | VK_KHR_get_memory_requirements2 |
| VkImageViewUsageCreateInfo | yes | VK_KHR_maintenance2 |
| VkInputAttachmentAspectReference | — | VK_KHR_maintenance2 |
| VkMemoryAllocateFlagBits | — | VK_KHR_device_group |
| VkMemoryAllocateFlags | — | VK_KHR_device_group |
| VkMemoryAllocateFlagsInfo | yes | VK_KHR_device_group |
| VkMemoryDedicatedAllocateInfo | yes | VK_KHR_dedicated_allocation |
| VkMemoryDedicatedRequirements | yes | VK_KHR_dedicated_allocation |
| VkMemoryRequirements2 | yes | VK_KHR_get_memory_requirements2 |
| VkPeerMemoryFeatureFlagBits | — | VK_KHR_device_group |
| VkPeerMemoryFeatureFlags | — | VK_KHR_device_group |
| VkPhysicalDevice16BitStorageFeatures | yes | VK_KHR_16bit_storage |
| VkPhysicalDeviceExternalBufferInfo | yes | VK_KHR_external_memory_capabilities |
| VkPhysicalDeviceExternalFenceInfo | yes | VK_KHR_external_fence_capabilities |
| VkPhysicalDeviceExternalImageFormatInfo | yes | VK_KHR_external_memory_capabilities |
| VkPhysicalDeviceExternalSemaphoreInfo | yes | VK_KHR_external_semaphore_capabilities |
| VkPhysicalDeviceFeatures2 | yes | VK_KHR_get_physical_device_properties2 |
| VkPhysicalDeviceGroupProperties | yes | VK_KHR_device_group_creation |
| VkPhysicalDeviceIDProperties | yes | VK_KHR_external_fence_capabilities, VK_KHR_external_memory_capabilities, VK_KHR_external_semaphore_capabilities |
| VkPhysicalDeviceImageFormatInfo2 | yes | VK_KHR_get_physical_device_properties2 |
| VkPhysicalDeviceMaintenance3Properties | yes | VK_KHR_maintenance3 |
| VkPhysicalDeviceMemoryProperties2 | yes | VK_KHR_get_physical_device_properties2 |
| VkPhysicalDeviceMultiviewFeatures | yes | VK_KHR_multiview |
| VkPhysicalDeviceMultiviewProperties | yes | VK_KHR_multiview |
| VkPhysicalDevicePointClippingProperties | yes | VK_KHR_maintenance2 |
| VkPhysicalDeviceProperties2 | yes | VK_KHR_get_physical_device_properties2 |
| VkPhysicalDeviceProtectedMemoryFeatures | — | protected memory disabled; query missing |
| VkPhysicalDeviceProtectedMemoryProperties | — | protected memory disabled; query missing |
| VkPhysicalDeviceSamplerYcbcrConversionFeatures | — | VK_KHR_sampler_ycbcr_conversion |
| VkPhysicalDeviceShaderDrawParameterFeatures | — | alias; core query remains gated |
| VkPhysicalDeviceShaderDrawParametersFeatures | — | KHR extension implemented; core feature query remains gated |
| VkPhysicalDeviceSparseImageFormatInfo2 | yes | VK_KHR_get_physical_device_properties2 |
| VkPhysicalDeviceSubgroupProperties | — | native subgroup query and single-invocation compute verified; guest core query gated |
| VkPhysicalDeviceVariablePointerFeatures | — | VK_KHR_variable_pointers, VK_KHR_variable_pointers |
| VkPhysicalDeviceVariablePointersFeatures | — | VK_KHR_variable_pointers, VK_KHR_variable_pointers |
| VkPipelineTessellationDomainOriginStateCreateInfo | — | VK_KHR_maintenance2 |
| VkPointClippingBehavior | — | VK_KHR_maintenance2 |
| VkProtectedSubmitInfo | — | protected memory disabled |
| VkQueueFamilyProperties2 | yes | VK_KHR_get_physical_device_properties2 |
| VkRenderPassInputAttachmentAspectCreateInfo | — | VK_KHR_maintenance2 |
| VkRenderPassMultiviewCreateInfo | yes | VK_KHR_multiview |
| VkSamplerYcbcrConversion | — | VK_KHR_sampler_ycbcr_conversion |
| VkSamplerYcbcrConversionCreateInfo | — | VK_KHR_sampler_ycbcr_conversion |
| VkSamplerYcbcrConversionImageFormatProperties | — | VK_KHR_sampler_ycbcr_conversion |
| VkSamplerYcbcrConversionInfo | — | VK_KHR_sampler_ycbcr_conversion |
| VkSamplerYcbcrModelConversion | — | VK_KHR_sampler_ycbcr_conversion |
| VkSamplerYcbcrRange | — | VK_KHR_sampler_ycbcr_conversion |
| VkSemaphoreImportFlagBits | — | VK_KHR_external_semaphore |
| VkSemaphoreImportFlags | — | VK_KHR_external_semaphore |
| VkSparseImageFormatProperties2 | — | VK_KHR_get_physical_device_properties2 |
| VkSparseImageMemoryRequirements2 | — | VK_KHR_get_memory_requirements2 |
| VkSubgroupFeatureFlagBits | — | native basic compute subset; full guest domain missing |
| VkSubgroupFeatureFlags | — | native basic compute subset; full guest domain missing |
| VkTessellationDomainOrigin | — | VK_KHR_maintenance2 |

## Feature requirements

All features below are optional unless the pinned registry specifies an unconditional or conditional requirement.
Inherited mandatory robustBufferAccess is now host-gated, genuinely enabled on request and GPU-tested in the bounded dedicated-buffer shader domain; general dynamic and vertex access remain restricted.
IndependentBlend is host-gated and enabled only on guest request; distinct native attachment blend states are GPU-tested for all three render scope ABIs.
SPIR-V 1.1–1.3 validator target and native compute subgroupElect, scalar subgroup builtins and bounded subgroup barriers are GPU/validator-tested; guest target remains SPIR-V 1.0 until core version promotion. Full subgroup basic stage/barrier/builtin and broader shader semantics remain blockers.
Protected memory and YCbCr are optional; return explicit false and implement legal query/command domains before core promotion.

| Field | Measured host | Guest policy | Registry requirement |
|---|---|---|---|
| storageBuffer16BitAccess | 1 | 1 (gated) | VkPhysicalDevice16BitStorageFeatures::uniformAndStorageBuffer16BitAccess |
| uniformAndStorageBuffer16BitAccess | 1 | 0 | optional |
| storagePushConstant16 | 1 | 0 | optional |
| storageInputOutput16 | 0 | 0 | optional |
| multiview | 1 | 1 (gated) | unconditional |
| multiviewGeometryShader | 0 | 0 | optional |
| multiviewTessellationShader | 0 | 0 | optional |
| variablePointersStorageBuffer | 1 | 0 | optional |
| variablePointers | 1 | 0 | optional |
| protectedMemory | 0 | 0 | optional |
| samplerYcbcrConversion | 1 | 0 | optional |
| shaderDrawParameters | 1 | KHR ext only (gated) | VK_KHR_shader_draw_parameters |

## Known limiting minima (not exhaustive)

| Limit | Core minimum | Host measured | Guest cap | Status | Implementation |
|---|---:|---:|---:|---|---|
| limits.maxImageDimension2D | 4096 | 32768 | 2048 | BLOCKER | PhysicalProfile.ImageSide / framebuffer extent |
| limits.maxImageDimensionCube | 4096 | 32768 | 512 | BLOCKER | PhysicalProfile.CubeSide / native cube-compatible query and six-face sampling |
| limits.maxImageArrayLayers | 256 | 2048 | 256 | PASS | PhysicalProfile.ArrayLayers |
| limits.maxMemoryAllocationCount | 4096 | 4096 | 2048 | BLOCKER | PhysicalProfile.AllocationCount |
| limits.maxBoundDescriptorSets | 4 | 32 | 4 | PASS | Query + CreateLayout |
| limits.maxPerStageDescriptorUniformBuffers | 12 | 1048576 | 72 | PASS | native 12/24/72 compute, plus 36 vertex and 36 fragment ranges |
| limits.maxDescriptorSetUniformBuffers | 72 | 1048576 | 72 | PASS | all 72 distinct ranges consumed in native compute and graphics |
| limits.maxPerStageDescriptorSamplers | 16 | 1048576 | 48 | PASS | 48 combined static elements per graphics stage; 16 separate; scalar compute explicit LOD |
| limits.maxDescriptorSetSamplers | 96 | 1048576 | 96 | PASS | 96 actual combined static elements across vertex and fragment |
| limits.maxPerStageDescriptorSampledImages | 16 | 1048576 | 48 | PASS | 48 combined static elements per graphics stage; 16 separate; scalar compute explicit LOD |
| limits.maxDescriptorSetSampledImages | 96 | 1048576 | 96 | PASS | 96 actual combined static elements across vertex and fragment |
| limits.maxPerStageDescriptorStorageImages | 4 | 1048576 | 4 | PASS | four independent typed compute storage images, two read/two write |
| limits.maxDescriptorSetStorageImages | 24 | 1048576 | 4 | BLOCKER | four independent typed compute storage images, two read/two write |
| limits.maxPerStageDescriptorInputAttachments | 4 | 1048576 | 4 | PASS | four independent native RGBA8 color inputs, RenderPass/RenderPass2 |
| limits.maxDescriptorSetInputAttachments | 4 | 1048576 | 4 | PASS | four independent scalar input descriptors; wider format/graph domain pending |
| limits.maxPerStageDescriptorStorageBuffers | 4 | 1048576 | 1025 | PASS | layout cap 1025; 4/25/56 actual native compute descriptors; bounded graphics read-only |
| limits.maxDescriptorSetStorageBuffers | 24 | 1048576 | 1025 | PASS | 1025 declared sparse-layout support; 56 distinctly consumed across sets; static/dynamic graphics read-only |
| limits.maxPerStageResources | 128 | 4294967295 | 1025 | PASS | 128 active compute resources (72 UBO + 56 SSBO); 1025 declared sparse-layout capacity |
| limits.maxDescriptorSetUniformBuffersDynamic | 8 | 32 | 8 | PASS | PhysicalProfile.DynamicUniforms / ordered offset snapshots |
| limits.maxDescriptorSetStorageBuffersDynamic | 4 | 32 | 4 | PASS | PhysicalProfile.DynamicStorages / typed compute readback |
| limits.maxComputeSharedMemorySize | 16384 | 32768 | 1024 | BLOCKER | native 16x8 shared arrays and uniform workgroup barriers |
| limits.maxComputeWorkGroupInvocations | 128 | 1024 | 128 | PASS | ComputeDomain / native 16x8 workgroup; other shapes remain restricted |
| limits.maxVertexInputAttributes | 16 | 32 | 16 | PASS | typed float vector inputs, native SFLOAT/normalized fetch |
| limits.maxVertexInputBindings | 16 | 32 | 16 | PASS | per-binding vertex/instance owner and range validation |
| limits.maxVertexInputAttributeOffset | 2047 | 2047 | 2047 | PASS | bounded aligned native attribute offset |
| limits.maxVertexInputBindingStride | 2048 | 2048 | 2048 | PASS | bounded vertex/instance binding stride |
| limits.maxVertexOutputComponents | 64 | 128 | 64 | PASS | native smooth/flat/noperspective float varying interface |
| limits.maxFragmentInputComponents | 64 | 128 | 64 | PASS | native smooth/flat/noperspective float varying interface |
| limits.maxDrawIndexedIndexValue | 16777215 | 4294967295 | 1023 | BLOCKER | validated coherent index snapshot and per-stream range |
| limits.maxFramebufferWidth | 4096 | 16384 | 2048 | BLOCKER | PhysicalProfile.ImageSide / framebuffer extent |
| limits.maxFramebufferHeight | 4096 | 16384 | 2048 | BLOCKER | PhysicalProfile.ImageSide / framebuffer extent |
| limits.maxFramebufferLayers | 256 | 2048 | 256 | PASS | ordinary layered framebuffer profile |
| limits.maxColorAttachments | 4 | 8 | 8 | PASS | attachment profile |
| limits.maxFragmentOutputAttachments | 4 | 8 | 8 | PASS | fragment output profile |
| limits.maxPushConstantsSize | 128 | 256 | 128 | PASS | PhysicalProfile.PushBytes |
| core11Properties.maxPerSetDescriptors | 1024 | 4294967295 | 1024 | PASS | PhysicalProfile.DescriptorSlots |
| core11Properties.maxMemoryAllocationSize | 1073741824 | 41747087360 | 33554432 | BLOCKER | PhysicalProfile.AllocationBytes |
| core11Properties.maxMultiviewViewCount | 6 | 32 | 6 | PASS | multiview negotiated |
| core11Properties.maxMultiviewInstanceIndex | 134217727 | 4294967295 | 134217727 | PASS | multiview negotiated |

## Complete native limit inventory and pending guest audit

Every field in fixed-registry VkPhysicalDeviceLimits must have a disposition. Unknown minimum/implemented semantics remain blockers, even if the guest currently copies a native value.

| Field | Host snapshot | Guest audit |
|---|---:|---|
| maxImageDimension1D | 32768 | UNVERIFIED: native value is not evidence of guest support |
| maxImageDimension2D | 32768 | minimum 4096, implemented cap 2048 |
| maxImageDimension3D | 2048 | UNVERIFIED: native value is not evidence of guest support |
| maxImageDimensionCube | 32768 | minimum 4096, implemented cap 512 |
| maxImageArrayLayers | 2048 | minimum 256, implemented cap 256 |
| maxTexelBufferElements | 268435456 | UNVERIFIED: native value is not evidence of guest support |
| maxUniformBufferRange | 65536 | UNVERIFIED: native value is not evidence of guest support |
| maxStorageBufferRange | 4294967295 | UNVERIFIED: native value is not evidence of guest support |
| maxPushConstantsSize | 256 | minimum 128, implemented cap 128 |
| maxMemoryAllocationCount | 4096 | minimum 4096, implemented cap 2048 |
| maxSamplerAllocationCount | 4000 | UNVERIFIED: native value is not evidence of guest support |
| bufferImageGranularity | 16 | UNVERIFIED: native value is not evidence of guest support |
| sparseAddressSpaceSize | 549755813888 | UNVERIFIED: native value is not evidence of guest support |
| maxBoundDescriptorSets | 32 | minimum 4, implemented cap 4 |
| maxPerStageDescriptorSamplers | 1048576 | minimum 16, implemented cap 48 |
| maxPerStageDescriptorUniformBuffers | 1048576 | minimum 12, implemented cap 72 |
| maxPerStageDescriptorStorageBuffers | 1048576 | minimum 4, implemented cap 1025 |
| maxPerStageDescriptorSampledImages | 1048576 | minimum 16, implemented cap 48 |
| maxPerStageDescriptorStorageImages | 1048576 | minimum 4, implemented cap 4 |
| maxPerStageDescriptorInputAttachments | 1048576 | minimum 4, implemented cap 4 |
| maxPerStageResources | 4294967295 | minimum 128, implemented cap 1025 |
| maxDescriptorSetSamplers | 1048576 | minimum 96, implemented cap 96 |
| maxDescriptorSetUniformBuffers | 1048576 | minimum 72, implemented cap 72 |
| maxDescriptorSetUniformBuffersDynamic | 32 | minimum 8, implemented cap 8 |
| maxDescriptorSetStorageBuffers | 1048576 | minimum 24, implemented cap 1025 |
| maxDescriptorSetStorageBuffersDynamic | 32 | minimum 4, implemented cap 4 |
| maxDescriptorSetSampledImages | 1048576 | minimum 96, implemented cap 96 |
| maxDescriptorSetStorageImages | 1048576 | minimum 24, implemented cap 4 |
| maxDescriptorSetInputAttachments | 1048576 | minimum 4, implemented cap 4 |
| maxVertexInputAttributes | 32 | minimum 16, implemented cap 16 |
| maxVertexInputBindings | 32 | minimum 16, implemented cap 16 |
| maxVertexInputAttributeOffset | 2047 | minimum 2047, implemented cap 2047 |
| maxVertexInputBindingStride | 2048 | minimum 2048, implemented cap 2048 |
| maxVertexOutputComponents | 128 | minimum 64, implemented cap 64 |
| maxTessellationGenerationLevel | 64 | UNVERIFIED: native value is not evidence of guest support |
| maxTessellationPatchSize | 32 | UNVERIFIED: native value is not evidence of guest support |
| maxTessellationControlPerVertexInputComponents | 128 | UNVERIFIED: native value is not evidence of guest support |
| maxTessellationControlPerVertexOutputComponents | 128 | UNVERIFIED: native value is not evidence of guest support |
| maxTessellationControlPerPatchOutputComponents | 120 | UNVERIFIED: native value is not evidence of guest support |
| maxTessellationControlTotalOutputComponents | 4216 | UNVERIFIED: native value is not evidence of guest support |
| maxTessellationEvaluationInputComponents | 128 | UNVERIFIED: native value is not evidence of guest support |
| maxTessellationEvaluationOutputComponents | 128 | UNVERIFIED: native value is not evidence of guest support |
| maxGeometryShaderInvocations | 32 | UNVERIFIED: native value is not evidence of guest support |
| maxGeometryInputComponents | 128 | UNVERIFIED: native value is not evidence of guest support |
| maxGeometryOutputComponents | 128 | UNVERIFIED: native value is not evidence of guest support |
| maxGeometryOutputVertices | 1024 | UNVERIFIED: native value is not evidence of guest support |
| maxGeometryTotalOutputComponents | 1024 | UNVERIFIED: native value is not evidence of guest support |
| maxFragmentInputComponents | 128 | minimum 64, implemented cap 64 |
| maxFragmentOutputAttachments | 8 | minimum 4, implemented cap 8 |
| maxFragmentDualSrcAttachments | 1 | UNVERIFIED: native value is not evidence of guest support |
| maxFragmentCombinedOutputResources | 1048576 | UNVERIFIED: native value is not evidence of guest support |
| maxComputeSharedMemorySize | 32768 | minimum 16384, implemented cap 1024 |
| maxComputeWorkGroupCount | 2147483647, 65535, 65535 | BLOCKER: direct dispatch bounded to 64 invocations for old profiles and 256 for 16x8; native limit retained for legacy singleton DispatchBase |
| maxComputeWorkGroupInvocations | 1024 | minimum 128, implemented cap 128 |
| maxComputeWorkGroupSize | 1024, 1024, 1024 | reviewed 16,8,1 caps; only 1x1, 8x1, 4x4 and 16x8 shapes |
| subPixelPrecisionBits | 8 | UNVERIFIED: native value is not evidence of guest support |
| subTexelPrecisionBits | 8 | UNVERIFIED: native value is not evidence of guest support |
| mipmapPrecisionBits | 8 | UNVERIFIED: native value is not evidence of guest support |
| maxDrawIndexedIndexValue | 4294967295 | minimum 16777215, implemented cap 1023 |
| maxDrawIndirectCount | 65535 | UNVERIFIED: native value is not evidence of guest support |
| maxSamplerLodBias | 15 | UNVERIFIED: native value is not evidence of guest support |
| maxSamplerAnisotropy | 16 | UNVERIFIED: native value is not evidence of guest support |
| maxViewports | 16 | UNVERIFIED: native value is not evidence of guest support |
| maxViewportDimensions | 32768, 32768 | UNVERIFIED: native value is not evidence of guest support |
| viewportBoundsRange | -65536, 65536 | UNVERIFIED: native value is not evidence of guest support |
| viewportSubPixelBits | 8 | UNVERIFIED: native value is not evidence of guest support |
| minMemoryMapAlignment | 16384 | UNVERIFIED: native value is not evidence of guest support |
| minTexelBufferOffsetAlignment | 16 | UNVERIFIED: native value is not evidence of guest support |
| minUniformBufferOffsetAlignment | 64 | UNVERIFIED: native value is not evidence of guest support |
| minStorageBufferOffsetAlignment | 16 | UNVERIFIED: native value is not evidence of guest support |
| minTexelOffset | 18446744073709551608 | UNVERIFIED: native value is not evidence of guest support |
| maxTexelOffset | 7 | UNVERIFIED: native value is not evidence of guest support |
| minTexelGatherOffset | 18446744073709551608 | UNVERIFIED: native value is not evidence of guest support |
| maxTexelGatherOffset | 7 | UNVERIFIED: native value is not evidence of guest support |
| minInterpolationOffset | -0.5 | UNVERIFIED: native value is not evidence of guest support |
| maxInterpolationOffset | 0.4375 | UNVERIFIED: native value is not evidence of guest support |
| subPixelInterpolationOffsetBits | 4 | UNVERIFIED: native value is not evidence of guest support |
| maxFramebufferWidth | 16384 | minimum 4096, implemented cap 2048 |
| maxFramebufferHeight | 16384 | minimum 4096, implemented cap 2048 |
| maxFramebufferLayers | 2048 | minimum 256, implemented cap 256 |
| framebufferColorSampleCounts | 15 | UNVERIFIED: native value is not evidence of guest support |
| framebufferDepthSampleCounts | 15 | UNVERIFIED: native value is not evidence of guest support |
| framebufferStencilSampleCounts | 15 | UNVERIFIED: native value is not evidence of guest support |
| framebufferNoAttachmentsSampleCounts | 15 | UNVERIFIED: native value is not evidence of guest support |
| maxColorAttachments | 8 | minimum 4, implemented cap 8 |
| sampledImageColorSampleCounts | 15 | UNVERIFIED: native value is not evidence of guest support |
| sampledImageIntegerSampleCounts | 15 | UNVERIFIED: native value is not evidence of guest support |
| sampledImageDepthSampleCounts | 15 | UNVERIFIED: native value is not evidence of guest support |
| sampledImageStencilSampleCounts | 15 | UNVERIFIED: native value is not evidence of guest support |
| storageImageSampleCounts | 1 | UNVERIFIED: native value is not evidence of guest support |
| maxSampleMaskWords | 1 | UNVERIFIED: native value is not evidence of guest support |
| timestampComputeAndGraphics | 1 | UNVERIFIED: native value is not evidence of guest support |
| timestampPeriod | 41.6667 | UNVERIFIED: native value is not evidence of guest support |
| maxClipDistances | 8 | UNVERIFIED: native value is not evidence of guest support |
| maxCullDistances | 8 | UNVERIFIED: native value is not evidence of guest support |
| maxCombinedClipAndCullDistances | 8 | UNVERIFIED: native value is not evidence of guest support |
| discreteQueuePriorities | 2 | UNVERIFIED: native value is not evidence of guest support |
| pointSizeRange | 1, 511 | 1, 1: native unit point size, largePoints disabled |
| lineWidthRange | 1, 1 | 1, 1: native unit line width, wideLines disabled |
| pointSizeGranularity | 0.0625 | UNVERIFIED: native value is not evidence of guest support |
| lineWidthGranularity | 0 | UNVERIFIED: native value is not evidence of guest support |
| strictLines | 0 | native non-strict line behavior retained; unit line pixel domain verified |
| standardSampleLocations | 1 | UNVERIFIED: native value is not evidence of guest support |
| optimalBufferCopyOffsetAlignment | 1 | UNVERIFIED: native value is not evidence of guest support |
| optimalBufferCopyRowPitchAlignment | 1 | UNVERIFIED: native value is not evidence of guest support |
| nonCoherentAtomSize | 64 | UNVERIFIED: native value is not evidence of guest support |

## Complete 1.1 aggregate property inventory

| Field | Host snapshot | Guest disposition |
|---|---:|---|
| deviceUUID | 209, 6, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 | virtual device identity from actual native UUIDs; no LUID interoperability |
| driverUUID | 182, 191, 139, 205, 249, 158, 55, 110, 185, 179, 56, 128, 247, 60, 42, 51 | virtual device identity from actual native UUIDs; no LUID interoperability |
| deviceLUID | 0, 0, 0, 0, 0, 0, 0, 0 | virtual device identity from actual native UUIDs; no LUID interoperability |
| deviceNodeMask | 0 | virtual device identity from actual native UUIDs; no LUID interoperability |
| deviceLUIDValid | 0 | virtual device identity from actual native UUIDs; no LUID interoperability |
| subgroupSize | 32 | subgroup execution absent |
| subgroupSupportedStages | 48 | subgroup execution absent |
| subgroupSupportedOperations | 1791 | subgroup execution absent |
| subgroupQuadOperationsInAllStages | 1 | subgroup execution absent |
| pointClippingBehavior | 1 | actual maintenance2 property |
| maxMultiviewViewCount | 32 | 6, native gated |
| maxMultiviewInstanceIndex | 4294967295 | 2^27-1, native gated |
| protectedNoFault | 0 | protected memory disabled; query absent |
| maxPerSetDescriptors | 4294967295 | 1024: verified native cardinality, restricted descriptor types and shader semantics |
| maxMemoryAllocationSize | 41747087360 | 32 MiB: mandatory minimum blocker |

## Measured native external capability versus guest policy

The native snapshot is an actual trusted ICD query, generated with probe-host-capabilities.py. The guest exposes the three standard query extensions but no generic external import/export.

| Native query | Host | Guest result |
|---|---:|---|
| external.buffer.1.features | 0 | 0 |
| external.buffer.1.exportFrom | 0 | 0 |
| external.buffer.1.compatible | 1 | 1 (self) |
| external.buffer.256.features | 4 | 0 |
| external.buffer.256.exportFrom | 0 | 0 |
| external.buffer.256.compatible | 384 | 256 (self) |
| external.fence.syncfd.features | 3 | 0 |
| external.semaphore.opaquefd.features | 0 | 0 |
| external.image.opaquefd.result | -11 | -11 (format not supported) |

Sources: [Feature requirements](https://docs.vulkan.org/spec/latest/chapters/features.html#features-requirements), [Core revisions](https://docs.vulkan.org/spec/latest/appendices/versions.html), [Limits](https://docs.vulkan.org/spec/latest/chapters/limits.html).
Priority: dedicated allocation; descriptor templates; single-device group + queue2; external capability queries; shader/feature, resource/profile and minimum-limit audit. No version bump until all mandatory semantics and minimum limits are proven.
