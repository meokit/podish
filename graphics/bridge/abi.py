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
VULKAN_LONG_FRAME_WORDS = 14
VULKAN_HAL_SONAME = "vulkan.podish-direct.so"
VULKAN_HAL_REQUEST = 0xc0405057
VULKAN_HAL_OPEN = 0x100
VULKAN_HAL_CLOSE = 0x101
VULKAN_RESOLVER_CHECK = 0x102
VULKAN_HAL_FD_OFFSET = 144
VULKAN_WRAPPER_FD_OFFSET = 16

# Registry records signatures for supported and deferred commands alike.
VULKAN_INVENTORY = json.loads(Path(__file__).with_name("vulkan_registry.json").read_text())
VULKAN_REGISTRY = VULKAN_INVENTORY["commands"]
VULKAN_REGISTRY_ALIASES = VULKAN_INVENTORY["aliases"]

# Wire IDs 1..187 were assigned before the full registry was enabled.
# Preserve this active compatibility prefix; signatures, scope, aliases and
# structures all come from the registry. No legacy feature-policy table.
_WIRE_PREFIX = """
vkCreateInstance vkDestroyInstance vkEnumeratePhysicalDevices vkGetPhysicalDeviceProperties
vkGetPhysicalDeviceFeatures vkGetPhysicalDeviceMemoryProperties vkGetPhysicalDeviceQueueFamilyProperties
vkEnumerateInstanceExtensionProperties vkEnumerateInstanceLayerProperties vkEnumerateInstanceVersion
vkEnumerateDeviceExtensionProperties vkCreateDevice vkDestroyDevice vkCreateBuffer vkDestroyBuffer
vkGetBufferMemoryRequirements vkAllocateMemory vkFreeMemory vkBindBufferMemory vkMapMemory vkUnmapMemory
vkFlushMappedMemoryRanges vkInvalidateMappedMemoryRanges vkGetDeviceQueue vkQueueWaitIdle
vkDeviceWaitIdle vkCreateCommandPool vkDestroyCommandPool vkResetCommandPool vkAllocateCommandBuffers
vkFreeCommandBuffers vkBeginCommandBuffer vkEndCommandBuffer vkResetCommandBuffer vkCmdFillBuffer
vkCmdCopyBuffer vkQueueSubmit vkGetPhysicalDeviceFormatProperties
vkGetPhysicalDeviceImageFormatProperties vkCreateImage vkDestroyImage vkGetImageMemoryRequirements
vkBindImageMemory vkCmdPipelineBarrier vkCmdClearColorImage vkCmdCopyImageToBuffer vkCreateImageView
vkDestroyImageView vkCreateShaderModule vkDestroyShaderModule vkCreateRenderPass vkDestroyRenderPass
vkCreateFramebuffer vkDestroyFramebuffer vkCreatePipelineLayout vkDestroyPipelineLayout
vkCreateGraphicsPipelines vkDestroyPipeline vkCmdBeginRenderPass vkCmdEndRenderPass vkCmdBindPipeline
vkCmdDraw vkGetPhysicalDeviceSparseImageFormatProperties vkEnumerateDeviceLayerProperties
vkGetImageSparseMemoryRequirements vkCreateFence vkDestroyFence vkResetFences vkGetFenceStatus
vkWaitForFences vkCreateSemaphore vkDestroySemaphore vkCreateEvent vkDestroyEvent vkGetEventStatus
vkSetEvent vkResetEvent vkCreateQueryPool vkDestroyQueryPool vkGetQueryPoolResults vkCmdResetQueryPool
vkCmdWriteTimestamp vkCreatePipelineCache vkDestroyPipelineCache vkGetPipelineCacheData
vkMergePipelineCaches vkCreateSampler vkDestroySampler vkGetRenderAreaGranularity vkCmdUpdateBuffer
vkCmdCopyBufferToImage vkCmdCopyImage vkCmdBlitImage vkCreateBufferView vkDestroyBufferView
vkGetImageSubresourceLayout vkCreateDescriptorSetLayout vkDestroyDescriptorSetLayout
vkCreateDescriptorPool vkDestroyDescriptorPool vkResetDescriptorPool vkAllocateDescriptorSets
vkFreeDescriptorSets vkUpdateDescriptorSets vkCmdBindDescriptorSets vkCmdBindVertexBuffers
vkCmdBindIndexBuffer vkCmdDrawIndexed vkCmdSetViewport vkCmdSetScissor vkCmdSetLineWidth
vkCreateComputePipelines vkCmdDispatch vkCmdDrawIndirect vkCmdDrawIndexedIndirect vkCmdDispatchIndirect
vkCmdPushConstants vkCmdSetEvent vkCmdResetEvent vkCmdWaitEvents vkCmdBeginQuery vkCmdEndQuery
vkCmdCopyQueryPoolResults vkCmdNextSubpass vkCmdExecuteCommands vkCmdSetBlendConstants
vkCmdClearAttachments vkCmdResolveImage vkCmdClearDepthStencilImage vkCmdSetDepthBias vkCmdSetDepthBounds
vkCmdSetStencilCompareMask vkCmdSetStencilWriteMask vkCmdSetStencilReference vkGetDeviceMemoryCommitment
vkQueueBindSparse vkGetSwapchainGrallocUsageANDROID vkGetSwapchainGrallocUsage2ANDROID
vkAcquireImageANDROID vkQueueSignalReleaseImageANDROID vkGetPhysicalDeviceFeatures2KHR
vkGetPhysicalDeviceProperties2KHR vkGetPhysicalDeviceFormatProperties2KHR
vkGetPhysicalDeviceImageFormatProperties2KHR vkGetPhysicalDeviceQueueFamilyProperties2KHR
vkGetPhysicalDeviceMemoryProperties2KHR vkGetPhysicalDeviceSparseImageFormatProperties2KHR
vkGetBufferMemoryRequirements2KHR vkGetImageMemoryRequirements2KHR vkGetImageSparseMemoryRequirements2KHR
vkBindBufferMemory2KHR vkBindImageMemory2KHR vkMapMemory2KHR vkUnmapMemory2KHR vkCmdCopyBuffer2KHR
vkCmdCopyImage2KHR vkCmdCopyBufferToImage2KHR vkCmdCopyImageToBuffer2KHR vkCmdBlitImage2KHR
vkCmdResolveImage2KHR vkGetDescriptorSetLayoutSupportKHR vkCmdPipelineBarrier2KHR vkCmdSetEvent2KHR
vkCmdResetEvent2KHR vkCmdWaitEvents2KHR vkCmdWriteTimestamp2KHR vkQueueSubmit2KHR
vkGetSemaphoreCounterValueKHR vkSignalSemaphoreKHR vkWaitSemaphoresKHR vkTrimCommandPoolKHR
vkCreateRenderPass2KHR vkCmdBeginRenderPass2KHR vkCmdNextSubpass2KHR vkCmdEndRenderPass2KHR
vkCmdBeginRenderingKHR vkCmdEndRenderingKHR vkCreateDescriptorUpdateTemplateKHR
vkDestroyDescriptorUpdateTemplateKHR vkUpdateDescriptorSetWithTemplateKHR
vkEnumeratePhysicalDeviceGroupsKHR vkCmdSetDeviceMaskKHR vkCmdDispatchBaseKHR
vkGetDeviceGroupPeerMemoryFeaturesKHR vkGetPhysicalDeviceExternalBufferPropertiesKHR
vkGetPhysicalDeviceExternalFencePropertiesKHR vkGetPhysicalDeviceExternalSemaphorePropertiesKHR
""".split()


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
    for decl, typ in VULKAN_REGISTRY[name][1]:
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


def _entry_for(name, opcode):
    typ = VULKAN_REGISTRY[name][1][0][1]
    scope = "instance" if typ in ("VkInstance", "VkPhysicalDevice") else "device" if typ in (
        "VkDevice", "VkQueue", "VkCommandBuffer") else "global"
    lifetime = ("create" if name == "vkCreateInstance" else
                "destroy" if name == "vkDestroyInstance" else
                "temporary" if scope == "global" else "borrow")
    return vulkan_entry((name, opcode, lifetime, scope))


def full_vulkan_entries():
    core = {name for v in VULKAN_INVENTORY["core"].values() for name in v["commands"]}
    extension = {name for ext in VULKAN_INVENTORY["extensions"].values()
                 if not ext["private"] for name in ext["commands"]}
    private = {name for ext in VULKAN_INVENTORY["extensions"].values()
               if ext["private"] for name in ext["commands"]}
    public = (core | extension) - {"vkGetInstanceProcAddr", "vkGetDeviceProcAddr"}
    prefix = {name: i for i, name in enumerate(_WIRE_PREFIX, 1)}
    assert prefix.keys() <= public | private and private <= prefix.keys()
    entries = [_entry_for(name, op) for name, op in prefix.items() if name in public]
    entries.extend(_entry_for(name, 0x200 + i)
                   for i, name in enumerate(sorted(public - prefix.keys())))
    android = tuple(_entry_for(name, op) for name, op in prefix.items() if name in private)
    return tuple(entries), android


VULKAN_FULL, VULKAN_ANDROID = full_vulkan_entries()
VULKAN_FULL_HAL = VULKAN_FULL + VULKAN_ANDROID


def vulkan_dispatch_kind(entry):
    name, _, _, lifetime, _ = entry
    if lifetime in ("create", "temporary"):
        return "None"
    declaration, type_name = VULKAN_REGISTRY[name][1][0]
    assert "*" not in declaration and type_name in (
        "VkInstance", "VkPhysicalDevice", "VkDevice", "VkQueue", "VkCommandBuffer")
    return type_name[2:]


# Additive pointer-return operations. The legacy 135/266 copy-out commands
# remain valid; map/unmap still use their existing GLES opcodes.
GLES_STRING_ADDRESS = 22
GLES_STRING_INDEX_ADDRESS = 23
# EGL adapter commands use the same device opcode space.
GLES_CREATE_GPU_FENCE = 24
GLES_VALIDATE_GPU_FENCE = 25
GLES_ASYNC_FENCE_ABI = 1  # PG_INIT appended capability negotiation word
GLES_WORDS = 11
GLES_IOCTL32 = 0xc0305047
GLES_IOCTL64 = 0xc0605047


def gles_entries(header):
    """(opcode, result type, symbol, argument types) in existing wire order."""
    for op, (result, name, raw) in enumerate(gles_declarations(header), GLES_FIRST):
        params = [] if raw == "void" else raw.split(", ")
        types = [re.fullmatch(r"(.+?\W)(\w+)", param).group(1).strip() for param in params]
        yield op, result.strip(), name, types
