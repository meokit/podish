#include <hardware/hwvulkan.h>
#include <stddef.h>
#include <stdio.h>
_Static_assert(sizeof(hwvulkan_module_t) == 248, "module");
_Static_assert(offsetof(hw_module_t, methods) == 32, "methods");
_Static_assert(offsetof(hw_module_t, dso) == 40, "dso");
_Static_assert(sizeof(hw_device_t) == 120, "hw device");
_Static_assert(offsetof(hw_device_t, close) == 112, "close");
_Static_assert(sizeof(hwvulkan_device_t) == 144, "vulkan device");
_Static_assert(offsetof(hwvulkan_device_t, EnumerateInstanceExtensionProperties) == 120, "enum");
_Static_assert(offsetof(hwvulkan_device_t, CreateInstance) == 128, "create");
_Static_assert(offsetof(hwvulkan_device_t, GetInstanceProcAddr) == 136, "get");
_Static_assert(HARDWARE_MODULE_TAG == 0x48574d54 && HARDWARE_DEVICE_TAG == 0x48574454, "tags");
_Static_assert(HWVULKAN_MODULE_API_VERSION_0_1 == 1 && HWVULKAN_DEVICE_API_VERSION_0_1 == 0x10000, "versions");
int main() {
    puts("PASS: actual Mesa Android hardware/hwvulkan LP64 ABI");
}
