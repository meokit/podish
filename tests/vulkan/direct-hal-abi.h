// Minimal declarations for the Android 13 LP64 HAL ABI. These are checked
// independently against Mesa's Android hardware/hwvulkan.h headers.
#ifndef PODISH_TEST_HAL_ABI_H
#define PODISH_TEST_HAL_ABI_H
#include <stddef.h>
#include <stdint.h>
#include <vulkan/vulkan.h>
struct hal_module;
struct hal_device_common;
struct hal_methods {
    int (*open)(const struct hal_module*, const char*, struct hal_device_common**);
};
struct hal_module {
    uint32_t tag;
    uint16_t module_api_version, hal_api_version;
    const char* id;
    const char* name;
    const char* author;
    struct hal_methods* methods;
    void* dso;
    uint64_t reserved[25];
};
struct hal_device_common {
    uint32_t tag, version;
    struct hal_module* module;
    uint64_t reserved[12];
    int (*close)(struct hal_device_common*);
};
struct hal_device {
    struct hal_device_common common;
    PFN_vkEnumerateInstanceExtensionProperties enumerate;
    PFN_vkCreateInstance create;
    PFN_vkGetInstanceProcAddr get;
};
_Static_assert(sizeof(struct hal_module) == 248, "LP64 HMI");
_Static_assert(offsetof(struct hal_module, methods) == 32, "LP64 methods");
_Static_assert(offsetof(struct hal_module, dso) == 40, "LP64 dso");
_Static_assert(sizeof(struct hal_device_common) == 120, "LP64 hw_device_t");
_Static_assert(offsetof(struct hal_device_common, close) == 112, "LP64 close");
_Static_assert(sizeof(struct hal_device) == 144, "LP64 hwvulkan_device_t");
_Static_assert(offsetof(struct hal_device, enumerate) == 120, "LP64 enumerate");
_Static_assert(offsetof(struct hal_device, create) == 128, "LP64 create");
_Static_assert(offsetof(struct hal_device, get) == 136, "LP64 get");
#define PODISH_HAL_REQUEST 0xc0405057u
#define PODISH_HAL_CLOSE 0x101u
#define PODISH_HAL_DEVICE_FD 144u
#define PODISH_HAL_WRAPPER_FD 16u
#define PODISH_HAL_MAGIC 0x01cdc0deu
#define HAL_WRAPPER_WORDS(p) ((uint64_t*)(uintptr_t)(p))
#define HAL_WRAPPER_FD(p) (*(int*)((unsigned char*)(uintptr_t)(p) + PODISH_HAL_WRAPPER_FD))
#define HAL_DEVICE_FD(p) (*(int*)((unsigned char*)(uintptr_t)(p) + PODISH_HAL_DEVICE_FD))
#endif
