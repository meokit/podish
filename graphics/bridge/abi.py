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
VULKAN_HAL_SONAME = "vulkan.podish-direct.so"
VULKAN_HAL_REQUEST = 0xc0405057
VULKAN_HAL_EXTENDED_REQUEST = 0xc0605057
VULKAN_HAL_OPEN = 0x100
VULKAN_HAL_CLOSE = 0x101
VULKAN_HAL_DEVICE_SIZE = 144
VULKAN_HAL_FD_OFFSET = 144
VULKAN_WRAPPER_FD_OFFSET = 16

# Registry records signatures for supported and deferred commands alike.
VULKAN_REGISTRY = json.loads(Path(__file__).with_name("vulkan_registry.json").read_text())["commands"]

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
)

# Current thunk supports integer/pointer AAPCS64 arguments only. Refuse to
# accidentally export floating-point or wider signatures with an incorrect ABI.
def vulkan_entry(policy):
    name, op, lifetime, scope = policy
    params = VULKAN_REGISTRY[name][1]
    assert len(params) <= 10 and all(t not in ("float", "double") or "*" in decl
                                     for decl, t in params), name
    return name, op, len(params), lifetime, scope


VULKAN = tuple(map(vulkan_entry, _VULKAN_POLICY))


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
GLES_WORDS = 11
GLES_IOCTL32 = 0xc0305047
GLES_IOCTL64 = 0xc0605047


def gles_entries(header):
    """(opcode, result type, symbol, argument types) in existing wire order."""
    for op, (result, name, raw) in enumerate(gles_declarations(header), GLES_FIRST):
        params = [] if raw == "void" else raw.split(", ")
        types = [re.fullmatch(r"(.+?\W)(\w+)", param).group(1).strip() for param in params]
        yield op, result.strip(), name, types
