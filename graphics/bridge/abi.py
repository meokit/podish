"""Reviewed graphics symbol inventories shared by guest and host generators."""
import re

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

# name, wire opcode, argument count (AAPCS64 integer registers),
# descriptor lifetime, resolver scope.
VULKAN = (
    ("vkCreateInstance", 1, 3, "create", "global"),
    ("vkDestroyInstance", 2, 2, "destroy", "instance"),
    ("vkEnumeratePhysicalDevices", 3, 3, "borrow", "instance"),
    ("vkGetPhysicalDeviceProperties", 4, 2, "borrow", "instance"),
    ("vkGetPhysicalDeviceFeatures", 5, 2, "borrow", "instance"),
    ("vkGetPhysicalDeviceMemoryProperties", 6, 2, "borrow", "instance"),
    ("vkGetPhysicalDeviceQueueFamilyProperties", 7, 3, "borrow", "instance"),
    ("vkEnumerateInstanceExtensionProperties", 8, 3, "temporary", "global"),
    ("vkEnumerateInstanceLayerProperties", 9, 2, "temporary", "global"),
    ("vkEnumerateInstanceVersion", 10, 1, "temporary", "global"),
    ("vkEnumerateDeviceExtensionProperties", 11, 4, "borrow", "instance"),
    ("vkCreateDevice", 12, 4, "borrow", "instance"),
    ("vkDestroyDevice", 13, 2, "borrow", "device"),
    ("vkCreateBuffer", 14, 4, "borrow", "device"),
    ("vkDestroyBuffer", 15, 3, "borrow", "device"),
    ("vkGetBufferMemoryRequirements", 16, 3, "borrow", "device"),
    ("vkAllocateMemory", 17, 4, "borrow", "device"),
    ("vkFreeMemory", 18, 3, "borrow", "device"),
    ("vkBindBufferMemory", 19, 4, "borrow", "device"),
    ("vkMapMemory", 20, 6, "borrow", "device"),
    ("vkUnmapMemory", 21, 2, "borrow", "device"),
    ("vkFlushMappedMemoryRanges", 22, 3, "borrow", "device"),
    ("vkInvalidateMappedMemoryRanges", 23, 3, "borrow", "device"),
    ("vkGetDeviceQueue", 24, 4, "borrow", "device"),
    ("vkQueueWaitIdle", 25, 1, "borrow", "device"),
    ("vkDeviceWaitIdle", 26, 1, "borrow", "device"),
    ("vkCreateCommandPool", 27, 4, "borrow", "device"),
    ("vkDestroyCommandPool", 28, 3, "borrow", "device"),
    ("vkResetCommandPool", 29, 3, "borrow", "device"),
    ("vkAllocateCommandBuffers", 30, 3, "borrow", "device"),
    ("vkFreeCommandBuffers", 31, 4, "borrow", "device"),
    ("vkBeginCommandBuffer", 32, 2, "borrow", "device"),
    ("vkEndCommandBuffer", 33, 1, "borrow", "device"),
    ("vkResetCommandBuffer", 34, 2, "borrow", "device"),
    ("vkCmdFillBuffer", 35, 5, "borrow", "device"),
    ("vkCmdCopyBuffer", 36, 5, "borrow", "device"),
    ("vkQueueSubmit", 37, 4, "borrow", "device"),
    ("vkGetPhysicalDeviceFormatProperties", 38, 3, "borrow", "instance"),
    ("vkGetPhysicalDeviceImageFormatProperties", 39, 7, "borrow", "instance"),
    ("vkCreateImage", 40, 4, "borrow", "device"),
    ("vkDestroyImage", 41, 3, "borrow", "device"),
    ("vkGetImageMemoryRequirements", 42, 3, "borrow", "device"),
    ("vkBindImageMemory", 43, 4, "borrow", "device"),
    ("vkCmdPipelineBarrier", 44, 10, "borrow", "device"),
    ("vkCmdClearColorImage", 45, 6, "borrow", "device"),
    ("vkCmdCopyImageToBuffer", 46, 6, "borrow", "device"),
    ("vkCreateImageView", 47, 4, "borrow", "device"),
    ("vkDestroyImageView", 48, 3, "borrow", "device"),
    ("vkCreateShaderModule", 49, 4, "borrow", "device"),
    ("vkDestroyShaderModule", 50, 3, "borrow", "device"),
    ("vkCreateRenderPass", 51, 4, "borrow", "device"),
    ("vkDestroyRenderPass", 52, 3, "borrow", "device"),
    ("vkCreateFramebuffer", 53, 4, "borrow", "device"),
    ("vkDestroyFramebuffer", 54, 3, "borrow", "device"),
    ("vkCreatePipelineLayout", 55, 4, "borrow", "device"),
    ("vkDestroyPipelineLayout", 56, 3, "borrow", "device"),
    ("vkCreateGraphicsPipelines", 57, 6, "borrow", "device"),
    ("vkDestroyPipeline", 58, 3, "borrow", "device"),
    ("vkCmdBeginRenderPass", 59, 3, "borrow", "device"),
    ("vkCmdEndRenderPass", 60, 1, "borrow", "device"),
    ("vkCmdBindPipeline", 61, 3, "borrow", "device"),
    ("vkCmdDraw", 62, 5, "borrow", "device"),
    ("vkGetPhysicalDeviceSparseImageFormatProperties", 63, 8, "borrow", "instance"),
    ("vkEnumerateDeviceLayerProperties", 64, 3, "borrow", "instance"),
    ("vkGetImageSparseMemoryRequirements", 65, 4, "borrow", "device"),
)

# First dispatchable parameter kind, used by the HAL host personality.
# Global operations have no dispatchable first argument; all remaining
# signatures route through a wrapper and are resolved by C#.
def vulkan_dispatch_kind(entry):
    name, _, _, lifetime, scope = entry
    if lifetime in ("create", "temporary"):
        return "None"
    if name in ("vkDestroyInstance", "vkEnumeratePhysicalDevices"):
        return "Instance"
    if scope == "instance":
        return "PhysicalDevice"
    if name.startswith("vkQueue"):
        return "Queue"
    if name.startswith("vkCmd") or name in ("vkBeginCommandBuffer", "vkEndCommandBuffer", "vkResetCommandBuffer"):
        return "CommandBuffer"
    assert scope == "device"
    return "Device"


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
