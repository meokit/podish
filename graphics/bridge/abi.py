"""Reviewed graphics symbol inventories shared by guest and host generators."""
import re
import json
from pathlib import Path

GLES_FIRST = 64
GLES2_COUNT = 142
GLES_COUNT = 246


def gles_declarations(header):
    """Preserve the existing GLES wire opcode ordering from Khronos headers."""
    declarations = re.findall(r"^GL_APICALL (.+?)\s*GL_APIENTRY (gl\w+) \(([^\n]*)\);",
                              header.read_text(), re.M)
    if len(declarations) != GLES_COUNT:
        raise ValueError(f"Expected {GLES_COUNT} GLES declarations, got {len(declarations)}")
    return declarations


VULKAN_DEVICE = "podish-vulkan-direct"
VULKAN_SONAME = "libvulkan-podish.so"
VULKAN_FRAME_WORDS = 8
VULKAN_REQUEST = 0xc0405056
VULKAN_EXTENDED_FRAME_WORDS = 12
VULKAN_EXTENDED_REQUEST = 0xc0605056
VULKAN_LONG_FRAME_WORDS = 14
VULKAN_LONG_REQUEST = 0xc0705056
VULKAN_HAL_SONAME = "vulkan.podish-direct.so"
VULKAN_HAL_REQUEST = 0xc0405057
VULKAN_HAL_EXTENDED_REQUEST = 0xc0605057
VULKAN_HAL_LONG_REQUEST = 0xc0705057
VULKAN_HAL_OPEN = 0x100
VULKAN_HAL_CLOSE = 0x101
VULKAN_RESOLVER_CHECK = 0x102
VULKAN_HAL_DEVICE_SIZE = 144
VULKAN_HAL_FD_OFFSET = 144
VULKAN_WRAPPER_FD_OFFSET = 16

# Registry records signatures for supported and deferred commands alike.
VULKAN_INVENTORY = json.loads(Path(__file__).with_name("vulkan_registry.json").read_text())
VULKAN_REGISTRY = VULKAN_INVENTORY["commands"]
VULKAN_REGISTRY_ALIASES = VULKAN_INVENTORY["aliases"]

# Private Android loader/HAL ABI, from the same pinned vk.xml disabled
# VK_ANDROID_native_buffer block. Keep this distinct from Vulkan 1.0 registry
# and from the token ELF. Android extension structures are host-decoded.
_ANDROID_REGISTRY = {
    "vkGetSwapchainGrallocUsageANDROID": ["VkResult", [["VkDevice device", "VkDevice"], ["VkFormat format", "VkFormat"], ["VkImageUsageFlags imageUsage", "VkImageUsageFlags"], ["int* grallocUsage", "int"]]],
    "vkGetSwapchainGrallocUsage2ANDROID": ["VkResult", [["VkDevice device", "VkDevice"], ["VkFormat format", "VkFormat"], ["VkImageUsageFlags imageUsage", "VkImageUsageFlags"], ["VkSwapchainImageUsageFlagsANDROID swapchainImageUsage", "VkSwapchainImageUsageFlagsANDROID"], ["uint64_t* grallocConsumerUsage", "uint64_t"], ["uint64_t* grallocProducerUsage", "uint64_t"]]],
    "vkAcquireImageANDROID": ["VkResult", [["VkDevice device", "VkDevice"], ["VkImage image", "VkImage"], ["int nativeFenceFd", "int"], ["VkSemaphore semaphore", "VkSemaphore"], ["VkFence fence", "VkFence"]]],
    "vkQueueSignalReleaseImageANDROID": ["VkResult", [["VkQueue queue", "VkQueue"], ["uint32_t waitSemaphoreCount", "uint32_t"], ["const VkSemaphore* pWaitSemaphores", "VkSemaphore"], ["VkImage image", "VkImage"], ["int* pNativeFenceFd", "int"]]],
}
_ALL_VULKAN_REGISTRY = VULKAN_REGISTRY | _ANDROID_REGISTRY

# Reviewed forwarding policy: name, wire opcode, descriptor lifetime, resolver scope.
_VULKAN_POLICY = (
    ("vkCreateInstance", 1, "create", "global"),
    ("vkDestroyInstance", 2, "destroy", "instance"),
    ("vkEnumeratePhysicalDevices", 3, "borrow", "instance"),
    ("vkGetPhysicalDeviceProperties", 4, "borrow", "instance"),
    ("vkGetPhysicalDeviceFeatures", 5, "borrow", "instance"),
    ("vkGetPhysicalDeviceMemoryProperties", 6, "borrow", "instance"),
    ("vkGetPhysicalDeviceQueueFamilyProperties", 7, "borrow", "instance"),
    ("vkEnumerateInstanceExtensionProperties", 8, "temporary", "global"),
    ("vkEnumerateInstanceLayerProperties", 9, "temporary", "global"),
    ("vkEnumerateInstanceVersion", 10, "temporary", "global"),
    ("vkEnumerateDeviceExtensionProperties", 11, "borrow", "instance"),
    ("vkCreateDevice", 12, "borrow", "instance"),
    ("vkDestroyDevice", 13, "borrow", "device"),
    ("vkCreateBuffer", 14, "borrow", "device"),
    ("vkDestroyBuffer", 15, "borrow", "device"),
    ("vkGetBufferMemoryRequirements", 16, "borrow", "device"),
    ("vkAllocateMemory", 17, "borrow", "device"),
    ("vkFreeMemory", 18, "borrow", "device"),
    ("vkBindBufferMemory", 19, "borrow", "device"),
    ("vkMapMemory", 20, "borrow", "device"),
    ("vkUnmapMemory", 21, "borrow", "device"),
    ("vkFlushMappedMemoryRanges", 22, "borrow", "device"),
    ("vkInvalidateMappedMemoryRanges", 23, "borrow", "device"),
    ("vkGetDeviceQueue", 24, "borrow", "device"),
    ("vkQueueWaitIdle", 25, "borrow", "device"),
    ("vkDeviceWaitIdle", 26, "borrow", "device"),
    ("vkCreateCommandPool", 27, "borrow", "device"),
    ("vkDestroyCommandPool", 28, "borrow", "device"),
    ("vkResetCommandPool", 29, "borrow", "device"),
    ("vkAllocateCommandBuffers", 30, "borrow", "device"),
    ("vkFreeCommandBuffers", 31, "borrow", "device"),
    ("vkBeginCommandBuffer", 32, "borrow", "device"),
    ("vkEndCommandBuffer", 33, "borrow", "device"),
    ("vkResetCommandBuffer", 34, "borrow", "device"),
    ("vkCmdFillBuffer", 35, "borrow", "device"),
    ("vkCmdCopyBuffer", 36, "borrow", "device"),
    ("vkQueueSubmit", 37, "borrow", "device"),
    ("vkGetPhysicalDeviceFormatProperties", 38, "borrow", "instance"),
    ("vkGetPhysicalDeviceImageFormatProperties", 39, "borrow", "instance"),
    ("vkCreateImage", 40, "borrow", "device"),
    ("vkDestroyImage", 41, "borrow", "device"),
    ("vkGetImageMemoryRequirements", 42, "borrow", "device"),
    ("vkBindImageMemory", 43, "borrow", "device"),
    ("vkCmdPipelineBarrier", 44, "borrow", "device"),
    ("vkCmdClearColorImage", 45, "borrow", "device"),
    ("vkCmdCopyImageToBuffer", 46, "borrow", "device"),
    ("vkCreateImageView", 47, "borrow", "device"),
    ("vkDestroyImageView", 48, "borrow", "device"),
    ("vkCreateShaderModule", 49, "borrow", "device"),
    ("vkDestroyShaderModule", 50, "borrow", "device"),
    ("vkCreateRenderPass", 51, "borrow", "device"),
    ("vkDestroyRenderPass", 52, "borrow", "device"),
    ("vkCreateFramebuffer", 53, "borrow", "device"),
    ("vkDestroyFramebuffer", 54, "borrow", "device"),
    ("vkCreatePipelineLayout", 55, "borrow", "device"),
    ("vkDestroyPipelineLayout", 56, "borrow", "device"),
    ("vkCreateGraphicsPipelines", 57, "borrow", "device"),
    ("vkDestroyPipeline", 58, "borrow", "device"),
    ("vkCmdBeginRenderPass", 59, "borrow", "device"),
    ("vkCmdEndRenderPass", 60, "borrow", "device"),
    ("vkCmdBindPipeline", 61, "borrow", "device"),
    ("vkCmdDraw", 62, "borrow", "device"),
    ("vkGetPhysicalDeviceSparseImageFormatProperties", 63, "borrow", "instance"),
    ("vkEnumerateDeviceLayerProperties", 64, "borrow", "instance"),
    ("vkGetImageSparseMemoryRequirements", 65, "borrow", "device"),
    ("vkCreateFence", 66, "borrow", "device"),
    ("vkDestroyFence", 67, "borrow", "device"),
    ("vkResetFences", 68, "borrow", "device"),
    ("vkGetFenceStatus", 69, "borrow", "device"),
    ("vkWaitForFences", 70, "borrow", "device"),
    ("vkCreateSemaphore", 71, "borrow", "device"),
    ("vkDestroySemaphore", 72, "borrow", "device"),
    ("vkCreateEvent", 73, "borrow", "device"),
    ("vkDestroyEvent", 74, "borrow", "device"),
    ("vkGetEventStatus", 75, "borrow", "device"),
    ("vkSetEvent", 76, "borrow", "device"),
    ("vkResetEvent", 77, "borrow", "device"),
    ("vkCreateQueryPool", 78, "borrow", "device"),
    ("vkDestroyQueryPool", 79, "borrow", "device"),
    ("vkGetQueryPoolResults", 80, "borrow", "device"),
    ("vkCmdResetQueryPool", 81, "borrow", "device"),
    ("vkCmdWriteTimestamp", 82, "borrow", "device"),
    ("vkCreatePipelineCache", 83, "borrow", "device"),
    ("vkDestroyPipelineCache", 84, "borrow", "device"),
    ("vkGetPipelineCacheData", 85, "borrow", "device"),
    ("vkMergePipelineCaches", 86, "borrow", "device"),
    ("vkCreateSampler", 87, "borrow", "device"),
    ("vkDestroySampler", 88, "borrow", "device"),
    ("vkGetRenderAreaGranularity", 89, "borrow", "device"),
    ("vkCmdUpdateBuffer", 90, "borrow", "device"),
    ("vkCmdCopyBufferToImage", 91, "borrow", "device"),
    ("vkCmdCopyImage", 92, "borrow", "device"),
    ("vkCmdBlitImage", 93, "borrow", "device"),
    ("vkCreateBufferView", 94, "borrow", "device"),
    ("vkDestroyBufferView", 95, "borrow", "device"),
    ("vkGetImageSubresourceLayout", 96, "borrow", "device"),
    ("vkCreateDescriptorSetLayout", 97, "borrow", "device"),
    ("vkDestroyDescriptorSetLayout", 98, "borrow", "device"),
    ("vkCreateDescriptorPool", 99, "borrow", "device"),
    ("vkDestroyDescriptorPool", 100, "borrow", "device"),
    ("vkResetDescriptorPool", 101, "borrow", "device"),
    ("vkAllocateDescriptorSets", 102, "borrow", "device"),
    ("vkFreeDescriptorSets", 103, "borrow", "device"),
    ("vkUpdateDescriptorSets", 104, "borrow", "device"),
    ("vkCmdBindDescriptorSets", 105, "borrow", "device"),
    ("vkCmdBindVertexBuffers", 106, "borrow", "device"),
    ("vkCmdBindIndexBuffer", 107, "borrow", "device"),
    ("vkCmdDrawIndexed", 108, "borrow", "device"),
    ("vkCmdSetViewport", 109, "borrow", "device"),
    ("vkCmdSetScissor", 110, "borrow", "device"),
    ("vkCmdSetLineWidth", 111, "borrow", "device"),
    ("vkCreateComputePipelines", 112, "borrow", "device"),
    ("vkCmdDispatch", 113, "borrow", "device"),
    ("vkCmdDrawIndirect", 114, "borrow", "device"),
    ("vkCmdDrawIndexedIndirect", 115, "borrow", "device"),
    ("vkCmdDispatchIndirect", 116, "borrow", "device"),
    ("vkCmdPushConstants", 117, "borrow", "device"),
    ("vkCmdSetEvent", 118, "borrow", "device"),
    ("vkCmdResetEvent", 119, "borrow", "device"),
    ("vkCmdWaitEvents", 120, "borrow", "device"),
    ("vkCmdBeginQuery", 121, "borrow", "device"),
    ("vkCmdEndQuery", 122, "borrow", "device"),
    ("vkCmdCopyQueryPoolResults", 123, "borrow", "device"),
    ("vkCmdNextSubpass", 124, "borrow", "device"),
    ("vkCmdExecuteCommands", 125, "borrow", "device"),
    ("vkCmdSetBlendConstants", 126, "borrow", "device"),
    ("vkCmdClearAttachments", 127, "borrow", "device"),
    ("vkCmdResolveImage", 128, "borrow", "device"),
    ("vkCmdClearDepthStencilImage", 129, "borrow", "device"),
    ("vkCmdSetDepthBias", 130, "borrow", "device"),
    ("vkCmdSetDepthBounds", 131, "borrow", "device"),
    ("vkCmdSetStencilCompareMask", 132, "borrow", "device"),
    ("vkCmdSetStencilWriteMask", 133, "borrow", "device"),
    ("vkCmdSetStencilReference", 134, "borrow", "device"),
    ("vkGetDeviceMemoryCommitment", 135, "borrow", "device"),
    ("vkQueueBindSparse", 136, "borrow", "device"),
)

# Promoted extension aliases only while the guest core profile stays 1.0.
# Registry canonical names determine the single managed operation (future
# core spellings can use the same opcode). Bits are host policy identities,
# not native VkFeatureFlags.
VULKAN_PROMOTED_POLICY = (
    ("vkGetPhysicalDeviceFeatures2KHR", 141, 1, "instance"),
    ("vkGetPhysicalDeviceProperties2KHR", 142, 1, "instance"),
    ("vkGetPhysicalDeviceFormatProperties2KHR", 143, 1, "instance"),
    ("vkGetPhysicalDeviceImageFormatProperties2KHR", 144, 1, "instance"),
    ("vkGetPhysicalDeviceQueueFamilyProperties2KHR", 145, 1, "instance"),
    ("vkGetPhysicalDeviceMemoryProperties2KHR", 146, 1, "instance"),
    ("vkGetPhysicalDeviceSparseImageFormatProperties2KHR", 147, 1, "instance"),
    ("vkGetBufferMemoryRequirements2KHR", 148, 2, "device"),
    ("vkGetImageMemoryRequirements2KHR", 149, 2, "device"),
    ("vkGetImageSparseMemoryRequirements2KHR", 150, 2, "device"),
    ("vkBindBufferMemory2KHR", 151, 4, "device"),
    ("vkBindImageMemory2KHR", 152, 4, "device"),
    ("vkMapMemory2KHR", 153, 8, "device"),
    ("vkUnmapMemory2KHR", 154, 8, "device"),
    ("vkCmdCopyBuffer2KHR", 155, 64, "device"),
    ("vkCmdCopyImage2KHR", 156, 64, "device"),
    ("vkCmdCopyBufferToImage2KHR", 157, 64, "device"),
    ("vkCmdCopyImageToBuffer2KHR", 158, 64, "device"),
    ("vkCmdBlitImage2KHR", 159, 64, "device"),
    ("vkCmdResolveImage2KHR", 160, 64, "device"),
    ("vkGetDescriptorSetLayoutSupportKHR", 161, 128, "device"),
    ("vkCmdPipelineBarrier2KHR", 162, 256, "device"),
    ("vkCmdSetEvent2KHR", 163, 256, "device"),
    ("vkCmdResetEvent2KHR", 164, 256, "device"),
    ("vkCmdWaitEvents2KHR", 165, 256, "device"),
    ("vkCmdWriteTimestamp2KHR", 166, 256, "device"),
    ("vkQueueSubmit2KHR", 167, 256, "device"),
    ("vkGetSemaphoreCounterValueKHR", 168, 512, "device"),
    ("vkSignalSemaphoreKHR", 169, 512, "device"),
    ("vkWaitSemaphoresKHR", 170, 512, "device"),
    ("vkTrimCommandPoolKHR", 171, 1024, "device"),
    ("vkCreateRenderPass2KHR", 172, 8192, "device"),
    ("vkCmdBeginRenderPass2KHR", 173, 8192, "device"),
    ("vkCmdNextSubpass2KHR", 174, 8192, "device"),
    ("vkCmdEndRenderPass2KHR", 175, 8192, "device"),
    ("vkCmdBeginRenderingKHR", 176, 32768, "device"),
    ("vkCmdEndRenderingKHR", 177, 32768, "device"),
    ("vkCreateDescriptorUpdateTemplateKHR", 178, 131072, "device"),
    ("vkDestroyDescriptorUpdateTemplateKHR", 179, 131072, "device"),
    ("vkUpdateDescriptorSetWithTemplateKHR", 180, 131072, "device"),
    ("vkEnumeratePhysicalDeviceGroupsKHR", 181, 262144, "instance"),
    ("vkCmdSetDeviceMaskKHR", 182, 524288, "device"),
    ("vkCmdDispatchBaseKHR", 183, 524288, "device"),
    ("vkGetDeviceGroupPeerMemoryFeaturesKHR", 184, 524288, "device"),
    ("vkGetPhysicalDeviceExternalBufferPropertiesKHR", 185, 1048576, "instance"),
    ("vkGetPhysicalDeviceExternalFencePropertiesKHR", 186, 2097152, "instance"),
    ("vkGetPhysicalDeviceExternalSemaphorePropertiesKHR", 187, 4194304, "instance"),
)
VULKAN_PROMOTED_EXTENSIONS = {name: bit for name, _, bit, _ in VULKAN_PROMOTED_POLICY}

# Reviewed LP64 structures for first promoted batch. Sizes/stypes verified
# against the pinned official headers by the native test; the registry
# retains member declarations (including pNext domain) for further policy.
VULKAN_PROMOTED_STRUCTURES = (
    ("VkPhysicalDeviceProperties2", 1000059001, 840),
    ("VkPhysicalDeviceFeatures2", 1000059000, 240),
    ("VkPhysicalDevice16BitStorageFeatures", 1000083000, 32),
    ("VkFormatProperties2", 1000059002, 32),
    ("VkPhysicalDeviceImageFormatInfo2", 1000059004, 40),
    ("VkImageFormatProperties2", 1000059003, 48),
    ("VkQueueFamilyProperties2", 1000059005, 40),
    ("VkPhysicalDeviceMemoryProperties2", 1000059006, 536),
    ("VkPhysicalDeviceSparseImageFormatInfo2", 1000059008, 40),
    ("VkMemoryRequirements2", 1000146003, 40),
    ("VkMemoryDedicatedRequirements", 1000127000, 24),
    ("VkMemoryDedicatedAllocateInfo", 1000127001, 32),
    ("VkDescriptorUpdateTemplateCreateInfo", 1000085000, 72),
    ("VkPhysicalDeviceGroupProperties", 1000070000, 288),
    ("VkDeviceGroupDeviceCreateInfo", 1000070001, 32),
    ("VkMemoryAllocateFlagsInfo", 1000060000, 24),
    ("VkDeviceGroupRenderPassBeginInfo", 1000060003, 32),
    ("VkDeviceGroupCommandBufferBeginInfo", 1000060004, 24),
    ("VkDeviceGroupSubmitInfo", 1000060005, 64),
    ("VkDeviceQueueInfo2", 1000145003, 32),
    ("VkPhysicalDeviceExternalImageFormatInfo", 1000071000, 24),
    ("VkExternalImageFormatProperties", 1000071001, 32),
    ("VkPhysicalDeviceExternalBufferInfo", 1000071002, 32),
    ("VkExternalBufferProperties", 1000071003, 32),
    ("VkPhysicalDeviceIDProperties", 1000071004, 64),
    ("VkPhysicalDeviceExternalFenceInfo", 1000112000, 24),
    ("VkExternalFenceProperties", 1000112001, 32),
    ("VkPhysicalDeviceExternalSemaphoreInfo", 1000076000, 24),
    ("VkExternalSemaphoreProperties", 1000076001, 32),
    ("VkBindBufferMemoryDeviceGroupInfo", 1000060013, 32),
    ("VkBindImageMemoryDeviceGroupInfo", 1000060014, 48),
    ("VkBufferMemoryRequirementsInfo2", 1000146000, 24),
    ("VkImageMemoryRequirementsInfo2", 1000146001, 24),
    ("VkImageSparseMemoryRequirementsInfo2", 1000146002, 24),
    ("VkMemoryMapInfo", 1000271000, 48),
    ("VkMemoryUnmapInfo", 1000271001, 32),
    ("VkBindBufferMemoryInfo", 1000157000, 40),
    ("VkBindImageMemoryInfo", 1000157001, 40),
    ("VkPhysicalDeviceDriverProperties", 1000196000, 536),
    ("VkCopyBufferInfo2", 1000337000, 48),
    ("VkCopyImageInfo2", 1000337001, 56),
    ("VkCopyBufferToImageInfo2", 1000337002, 48),
    ("VkCopyImageToBufferInfo2", 1000337003, 56),
    ("VkBlitImageInfo2", 1000337004, 64),
    ("VkResolveImageInfo2", 1000337005, 56),
    ("VkBufferCopy2", 1000337006, 40),
    ("VkImageCopy2", 1000337007, 88),
    ("VkImageBlit2", 1000337008, 96),
    ("VkBufferImageCopy2", 1000337009, 72),
    ("VkImageResolve2", 1000337010, 88),
    ("VkPhysicalDeviceMaintenance3Properties", 1000168000, 32),
    ("VkDescriptorSetLayoutSupport", 1000168001, 24),
    ("VkPhysicalDeviceSynchronization2Features", 1000314007, 24),
    ("VkDependencyInfo", 1000314003, 64),
    ("VkMemoryBarrier2", 1000314000, 48),
    ("VkBufferMemoryBarrier2", 1000314001, 80),
    ("VkImageMemoryBarrier2", 1000314002, 96),
    ("VkSubmitInfo2", 1000314004, 64),
    ("VkSemaphoreSubmitInfo", 1000314005, 48),
    ("VkCommandBufferSubmitInfo", 1000314006, 32),
    ("VkPhysicalDeviceTimelineSemaphoreFeatures", 1000207000, 24),
    ("VkPhysicalDeviceTimelineSemaphoreProperties", 1000207001, 24),
    ("VkSemaphoreTypeCreateInfo", 1000207002, 32),
    ("VkTimelineSemaphoreSubmitInfo", 1000207003, 48),
    ("VkSemaphoreWaitInfo", 1000207004, 40),
    ("VkSemaphoreSignalInfo", 1000207005, 32),
    ("VkPhysicalDevicePointClippingProperties", 1000117000, 24),
    ("VkImageViewUsageCreateInfo", 1000117002, 24),
    ("VkRenderPassMultiviewCreateInfo", 1000053000, 64),
    ("VkPhysicalDeviceMultiviewFeatures", 1000053001, 32),
    ("VkPhysicalDeviceMultiviewProperties", 1000053002, 24),
    ("VkAttachmentDescription2", 1000109000, 56),
    ("VkAttachmentReference2", 1000109001, 32),
    ("VkSubpassDescription2", 1000109002, 88),
    ("VkSubpassDependency2", 1000109003, 48),
    ("VkRenderPassCreateInfo2", 1000109004, 80),
    ("VkSubpassBeginInfo", 1000109005, 24),
    ("VkSubpassEndInfo", 1000109006, 16),
    ("VkPhysicalDeviceDepthStencilResolveProperties", 1000199000, 32),
    ("VkSubpassDescriptionDepthStencilResolve", 1000199001, 32),
    ("VkRenderingInfo", 1000044000, 72),
    ("VkRenderingAttachmentInfo", 1000044001, 72),
    ("VkPipelineRenderingCreateInfo", 1000044002, 40),
    ("VkPhysicalDeviceDynamicRenderingFeatures", 1000044003, 24),
)

def vulkan_canonical_name(name):
    return VULKAN_REGISTRY_ALIASES.get(name, name)


def vulkan_argument_locations(name):
    """Scalar AAPCS64 ABI from registry parameters, separate GPR and FP banks.

    Array-form C parameters decay to pointers. Each spilled scalar/handle
    occupies an aligned eight-byte slot in the caller's stack argument area.
    No core command in this inventory passes an aggregate by value.
    """
    integer = floating = stack = 0
    locations = []
    for decl, typ in _ALL_VULKAN_REGISTRY[name][1]:
        if typ in ("float", "double") and "*" not in decl and "[" not in decl:
            if floating < 8:
                locations.append(("s" if typ == "float" else "d", floating))
                floating += 1
                continue
        elif integer < 8:
            locations.append(("x", integer))
            integer += 1
            continue
        locations.append(("stack", stack))
        stack += 8
    return locations


def vulkan_frame_words(argc):
    # Frame keeps the descriptor at word 7; longer frames append arguments.
    assert 0 <= argc <= 60
    return VULKAN_FRAME_WORDS if argc <= 6 else VULKAN_EXTENDED_FRAME_WORDS if argc <= 10 else max(VULKAN_LONG_FRAME_WORDS, (argc + 3) & ~1)


def vulkan_entry(policy):
    name, op, lifetime, scope = policy
    argc = len(vulkan_argument_locations(name))
    vulkan_frame_words(argc)
    return name, op, argc, lifetime, scope


VULKAN = tuple(map(vulkan_entry, _VULKAN_POLICY)) + tuple(
    vulkan_entry((name, opcode, "borrow", scope)) for name, opcode, _, scope in VULKAN_PROMOTED_POLICY)

VULKAN_ANDROID = tuple(map(vulkan_entry, (
    ("vkGetSwapchainGrallocUsageANDROID", 137, "borrow", "device"),
    ("vkGetSwapchainGrallocUsage2ANDROID", 138, "borrow", "device"),
    ("vkAcquireImageANDROID", 139, "borrow", "device"),
    ("vkQueueSignalReleaseImageANDROID", 140, "borrow", "device"),
)))
VULKAN_HAL = VULKAN + VULKAN_ANDROID


# The new ABI is opt-in until the lightweight host dispatcher replaces the
# legacy DirectVulkanDevice. Preserve existing wire IDs, assign new IDs away
# from the HAL control operation range; distinct alias IDs preserve resolver
# spelling/extension gating.
def full_vulkan_entries():
    core = {name for v in VULKAN_INVENTORY["core"].values() for name in v["commands"]}
    extension = {name for ext in VULKAN_INVENTORY["extensions"].values()
                 if not ext["private"] for name in ext["commands"]}
    existing = {e[0]: e for e in VULKAN}
    entries = list(VULKAN)
    for name in sorted((core | extension) - existing.keys() - {"vkGetInstanceProcAddr", "vkGetDeviceProcAddr"}):
        typ = VULKAN_REGISTRY[name][1][0][1]
        scope = "instance" if typ in ("VkInstance", "VkPhysicalDevice") else "device" if typ in (
            "VkDevice", "VkQueue", "VkCommandBuffer") else "global"
        entries.append(vulkan_entry((name, 0x200 + len(entries) - len(VULKAN),
                                     "temporary" if scope == "global" else "borrow", scope)))
    return tuple(entries)


VULKAN_FULL = full_vulkan_entries()
VULKAN_FULL_HAL = VULKAN_FULL + VULKAN_ANDROID


def vulkan_dispatch_kind(entry):
    name, _, _, lifetime, _ = entry
    if lifetime in ("create", "temporary"):
        return "None"
    declaration, type_name = _ALL_VULKAN_REGISTRY[name][1][0]
    assert "*" not in declaration and type_name in (
        "VkInstance", "VkPhysicalDevice", "VkDevice", "VkQueue", "VkCommandBuffer")
    return type_name[2:]


# Additive pointer-return operations. The legacy 135/266 copy-out commands
# remain valid; map/unmap still use their existing GLES opcodes.
GLES_STRING_ADDRESS = 22
GLES_STRING_INDEX_ADDRESS = 23
GLES_WORDS = 11
GLES_IOCTL32 = 0xc0305047
GLES_IOCTL64 = 0xc0605047


def gles_entries(header):
    """(opcode, result type, symbol, argument types) in existing wire order."""
    for op, (result, name, raw) in enumerate(gles_declarations(header), GLES_FIRST):
        params = [] if raw == "void" else raw.split(", ")
        types = [re.fullmatch(r"(.+?\W)(\w+)", param).group(1).strip() for param in params]
        yield op, result.strip(), name, types
