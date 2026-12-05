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
)
