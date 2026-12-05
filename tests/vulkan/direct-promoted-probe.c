// Real guest token and HAL personalities, independent of Android's loader.
#include "direct-hal-abi.h"
#include <stddef.h>
#include <stdint.h>
#include <vulkan/vulkan.h>
extern void* dlopen(const char*, int);
extern void* dlsym(void*, const char*);
extern long write(int, const void*, unsigned long);
static void line(const char* s) {
    size_t n = 0;
    while (s[n])
        ++n;
    write(1, s, n);
    write(1, "\n", 1);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            line("FAIL: " #x);                                                                                         \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
struct lookup {
    PFN_vkGetInstanceProcAddr get;
    VkInstance instance;
};
#define LOAD(name)                                                                                                     \
    PFN_##name name = (PFN_##name)((struct lookup*)loader)->get(((struct lookup*)loader)->instance, #name);            \
    CHECK(name)
#define PODISH_VK_STOCK_PROMOTED
#define PODISH_VK_DIRECT_PROMOTED
#include "android-stock-gpu-probe.h"
#include "promoted-queries-probe.h"
#if defined(PODISH_VK_INFLIGHT_CLOSE) && defined(PODISH_VK_HAL_WRAPPERS)
static int inflight_close(void* loader, VkPhysicalDevice physical, VkInstance instance, VkDevice device) {
    LOAD(vkGetPhysicalDeviceMemoryProperties);
    LOAD(vkCreateBuffer);
    LOAD(vkGetBufferMemoryRequirements);
    LOAD(vkAllocateMemory);
    LOAD(vkMapMemory);
    LOAD(vkBindBufferMemory);
    LOAD(vkCreateCommandPool);
    LOAD(vkAllocateCommandBuffers);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkCmdFillBuffer);
    LOAD(vkCmdCopyBuffer);
    LOAD(vkGetDeviceQueue);
    LOAD(vkCreateSemaphore);
    LOAD(vkQueueSubmit);
    LOAD(vkGetDeviceProcAddr);
    PFN_vkSignalSemaphoreKHR signalHost = (PFN_vkSignalSemaphoreKHR)vkGetDeviceProcAddr(device, "vkSignalSemaphoreKHR");
    CHECK(signalHost);
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(physical, &mp);
    enum { Bytes = 16 * 1024 * 1024 };
    VkBuffer buffers[2];
    VkDeviceMemory memories[2];
    for (unsigned k = 0; k < 2; k++) {
        VkBufferCreateInfo bi = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                                 .size = Bytes,
                                 .usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT};
        CHECK(vkCreateBuffer(device, &bi, NULL, &buffers[k]) == VK_SUCCESS);
        VkMemoryRequirements req;
        vkGetBufferMemoryRequirements(device, buffers[k], &req);
        uint32_t type = 0;
        while (type < mp.memoryTypeCount &&
               (!(req.memoryTypeBits & (1u << type)) ||
                !(mp.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)))
            type++;
        CHECK(type < mp.memoryTypeCount);
        VkMemoryAllocateInfo ai = {
            .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = req.size, .memoryTypeIndex = type};
        CHECK(vkAllocateMemory(device, &ai, NULL, &memories[k]) == VK_SUCCESS);
        CHECK(vkBindBufferMemory(device, buffers[k], memories[k], 0) == VK_SUCCESS);
    }
    VkCommandPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    VkCommandPool pool;
    CHECK(vkCreateCommandPool(device, &pi, NULL, &pool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo ca = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    VkCommandBuffer cmd;
    CHECK(vkAllocateCommandBuffers(device, &ca, &cmd) == VK_SUCCESS);
    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(vkBeginCommandBuffer(cmd, &begin) == VK_SUCCESS);
    vkCmdFillBuffer(cmd, buffers[0], 0, Bytes, 0x4367cd90);
    VkBufferCopy region = {.size = Bytes};
    for (unsigned k = 0; k < 15; k++)
        vkCmdCopyBuffer(cmd, buffers[k & 1], buffers[(k + 1) & 1], 1, &region);
    CHECK(vkEndCommandBuffer(cmd) == VK_SUCCESS);
    VkSemaphoreTypeCreateInfo type = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                      .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE};
    VkSemaphoreCreateInfo si = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &type};
    VkSemaphore sem;
    CHECK(vkCreateSemaphore(device, &si, NULL, &sem) == VK_SUCCESS);
    VkQueue queue;
    vkGetDeviceQueue(device, 0, 0, &queue);
    uint64_t value = 1;
    VkTimelineSemaphoreSubmitInfo ti = {.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                                        .waitSemaphoreValueCount = 1,
                                        .pWaitSemaphoreValues = &value};
    VkPipelineStageFlags stage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                           .pNext = &ti,
                           .waitSemaphoreCount = 1,
                           .pWaitSemaphores = &sem,
                           .pWaitDstStageMask = &stage,
                           .commandBufferCount = 1,
                           .pCommandBuffers = &cmd};
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    // Unrelated mapped staging survives admission but must be detached
    // on the fd-close thread, never by the native retirement timer.
    uint32_t hostType = 0;
    while (hostType < mp.memoryTypeCount &&
           !(mp.memoryTypes[hostType].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT))
        hostType++;
    CHECK(hostType < mp.memoryTypeCount);
    VkMemoryAllocateInfo unrelated = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = 16384, .memoryTypeIndex = hostType};
    VkDeviceMemory staging;
    CHECK(vkAllocateMemory(device, &unrelated, NULL, &staging) == VK_SUCCESS);
    void* mapped = NULL;
    CHECK(vkMapMemory(device, staging, 0, VK_WHOLE_SIZE, 0, &mapped) == VK_SUCCESS && mapped);
#ifdef PODISH_VK_CARDINALITY_CLOSE
    // Keep 256 guest allocations alive at fd close; only
    // three allocations are needed by the existing GPU/staging probe.
    // Additional small native allocations total less than 4 MiB.
    LOAD(vkGetPhysicalDeviceProperties);
    VkPhysicalDeviceProperties props;
    vkGetPhysicalDeviceProperties(physical, &props);
    CHECK(props.limits.maxMemoryAllocationCount >= 256);
    for (uint32_t i = 3; i < 256; i++) {
        VkDeviceMemory small;
        CHECK(vkAllocateMemory(device, &unrelated, NULL, &small) == VK_SUCCESS && small);
    }
#endif
    VkSemaphoreSignalInfo signalInfo = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO, .semaphore = sem, .value = 1};
    CHECK(signalHost(device, &signalInfo) == VK_SUCCESS);
    extern int close(int);
    CHECK(close(HAL_WRAPPER_FD(instance)) == 0);
    usleep(100000);
    line("PASS: real 256MiB GPU transfer submitted then instance fd closed");
    return 0;
}
#endif
static int run_promoted(void) {
#ifdef PODISH_VK_HAL_WRAPPERS
    void* lib = dlopen("/run/podish-vulkan-direct/vulkan.podish-direct.so", 2);
    CHECK(lib);
    struct hal_module* module = dlsym(lib, "HMI");
    struct hal_device* hal = NULL;
    CHECK(module && !module->methods->open(module, "vk0", (struct hal_device_common**)&hal));
    PFN_vkGetInstanceProcAddr get = hal->get;
#else
    void* lib = dlopen("/run/podish-vulkan-direct/libvulkan-podish.so", 2);
    CHECK(lib);
    PFN_vkGetInstanceProcAddr get = (PFN_vkGetInstanceProcAddr)dlsym(lib, "vkGetInstanceProcAddr");
#endif
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)get(NULL, "vkCreateInstance");
    const char* name[] = {"VK_KHR_get_physical_device_properties2", "VK_KHR_device_group_creation",
                          "VK_KHR_external_memory_capabilities", "VK_KHR_external_fence_capabilities",
                          "VK_KHR_external_semaphore_capabilities"};
    VkInstanceCreateInfo ci = {
        .sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .enabledExtensionCount = 5, .ppEnabledExtensionNames = name};
    VkInstance instance = NULL;
    VkInstanceCreateInfo externalOnly = ci;
    externalOnly.enabledExtensionCount = 1;
    externalOnly.ppEnabledExtensionNames = &name[2];
    CHECK(create(&externalOnly, NULL, &instance) == VK_ERROR_EXTENSION_NOT_PRESENT && !instance);
    CHECK(create(&ci, NULL, &instance) == VK_SUCCESS);
    CHECK(!get(instance, "vkGetPhysicalDeviceFeatures2"));
    struct lookup lookup = {get, instance};
    void* loader = &lookup;
    LOAD(vkEnumeratePhysicalDevices);
    LOAD(vkDestroyInstance);
    LOAD(vkCreateDevice);
    LOAD(vkDestroyDevice);
    LOAD(vkGetDeviceProcAddr);
    PFN_vkEnumeratePhysicalDeviceGroupsKHR groups =
        (PFN_vkEnumeratePhysicalDeviceGroupsKHR)get(instance, "vkEnumeratePhysicalDeviceGroupsKHR");
    CHECK(groups && !get(instance, "vkEnumeratePhysicalDeviceGroups"));
    uint32_t groupCount = 0;
    CHECK(groups(instance, &groupCount, NULL) == VK_SUCCESS && groupCount == 1);
    VkPhysicalDeviceGroupProperties group = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_GROUP_PROPERTIES};
    groupCount = 0;
    CHECK(groups(instance, &groupCount, &group) == VK_INCOMPLETE && !groupCount);
    groupCount = 1;
    group.pNext = &group;
    CHECK(groups(instance, &groupCount, &group) != VK_SUCCESS);
    group.pNext = NULL;
    CHECK(groups(instance, &groupCount, &group) == VK_SUCCESS && groupCount == 1 && group.physicalDeviceCount == 1);
    uint32_t count = 1;
    VkPhysicalDevice physical = NULL;
    CHECK(vkEnumeratePhysicalDevices(instance, &count, &physical) == VK_SUCCESS && physical);
    CHECK(group.physicalDevices[0] == physical);
    CHECK(promoted_queries(get, instance, physical) == 0);
    float priority = 1;
    VkDeviceQueueCreateInfo qci = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, .queueCount = 1, .pQueuePriorities = &priority};
    const char* exts[] = {"VK_KHR_get_memory_requirements2",
                          "VK_KHR_bind_memory2",
                          "VK_KHR_map_memory2",
                          "VK_KHR_driver_properties",
                          "VK_KHR_copy_commands2",
                          "VK_KHR_maintenance3",
                          "VK_KHR_synchronization2",
                          "VK_KHR_timeline_semaphore",
                          "VK_KHR_maintenance1",
                          "VK_KHR_maintenance2",
                          "VK_KHR_multiview",
                          "VK_KHR_create_renderpass2",
                          "VK_KHR_depth_stencil_resolve",
                          "VK_KHR_dynamic_rendering",
                          "VK_KHR_dedicated_allocation",
                          "VK_KHR_descriptor_update_template",
                          "VK_KHR_device_group",
                          "VK_KHR_storage_buffer_storage_class",
                          "VK_KHR_16bit_storage",
                          "VK_KHR_relaxed_block_layout",
                          "VK_KHR_shader_draw_parameters",
                          "VK_EXT_shader_viewport_index_layer"};
    VkPhysicalDeviceFeatures2 features = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2};
    VkDeviceCreateInfo dci = {.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                              .queueCreateInfoCount = 1,
                              .pQueueCreateInfos = &qci,
                              .enabledExtensionCount = 22,
                              .ppEnabledExtensionNames = exts,
                              .pNext = &features};
    VkDevice device = NULL;
    const char* rp2Only = "VK_KHR_create_renderpass2";
    VkDeviceCreateInfo missingDeps = dci;
    missingDeps.enabledExtensionCount = 1;
    missingDeps.ppEnabledExtensionNames = &rp2Only;
    missingDeps.pNext = NULL;
    CHECK(vkCreateDevice(physical, &missingDeps, NULL, &device) == VK_ERROR_EXTENSION_NOT_PRESENT && !device);
    const char* dedicatedOnly = "VK_KHR_dedicated_allocation";
    missingDeps.ppEnabledExtensionNames = &dedicatedOnly;
    CHECK(vkCreateDevice(physical, &missingDeps, NULL, &device) == VK_ERROR_EXTENSION_NOT_PRESENT && !device);
    const char* storageOnly = "VK_KHR_16bit_storage";
    missingDeps.ppEnabledExtensionNames = &storageOnly;
    CHECK(vkCreateDevice(physical, &missingDeps, NULL, &device) == VK_ERROR_EXTENSION_NOT_PRESENT && !device);
    const char* dynamicOnly = "VK_KHR_dynamic_rendering";
    missingDeps.ppEnabledExtensionNames = &dynamicOnly;
    CHECK(vkCreateDevice(physical, &missingDeps, NULL, &device) == VK_ERROR_EXTENSION_NOT_PRESENT && !device);
    features.features.geometryShader = VK_TRUE;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    features.features.geometryShader = VK_FALSE;
    // The actual host supports these families, but the bridge still
    // exposes a restricted individual-format operation domain.
    features.features.textureCompressionETC2 = VK_TRUE;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    features.features.textureCompressionETC2 = VK_FALSE;
    features.features.textureCompressionASTC_LDR = VK_TRUE;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    features.features.textureCompressionASTC_LDR = VK_FALSE;
    features.features.robustBufferAccess = 2;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    features.features.robustBufferAccess = VK_FALSE;
    features.pNext = &features;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    VkPhysicalDevice16BitStorageFeatures storage16 = {.sType =
                                                          VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_16BIT_STORAGE_FEATURES};
    VkPhysicalDeviceDynamicRenderingFeatures dynamicRendering = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES,
        .pNext = &storage16,
        .dynamicRendering = VK_TRUE};
    VkPhysicalDeviceMultiviewFeatures multiview = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MULTIVIEW_FEATURES,
                                                   .pNext = &dynamicRendering,
                                                   .multiview = VK_TRUE};
    VkPhysicalDeviceTimelineSemaphoreFeatures timeline = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES,
        .pNext = &multiview,
        .timelineSemaphore = VK_TRUE};
    VkPhysicalDeviceSynchronization2Features sync2 = {.sType =
                                                          VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES,
                                                      .pNext = &timeline,
                                                      .synchronization2 = VK_TRUE};
    features.pNext = &sync2;
    storage16.uniformAndStorageBuffer16BitAccess = VK_TRUE;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    storage16.uniformAndStorageBuffer16BitAccess = VK_FALSE;
    dci.enabledExtensionCount = 6;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    dci.enabledExtensionCount = 22;
    dci.enabledExtensionCount = 13;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    dci.enabledExtensionCount = 22;
    dynamicRendering.dynamicRendering = 2;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    dynamicRendering.dynamicRendering = VK_TRUE;
    multiview.multiviewGeometryShader = VK_TRUE;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    multiview.multiviewGeometryShader = VK_FALSE;
    sync2.synchronization2 = 2;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    // An extension can be enabled without enabling its optional device bit.
    // The thunk is resolvable, but no native sync2 call may run in that device.
    sync2.synchronization2 = VK_FALSE;
    timeline.timelineSemaphore = VK_FALSE;
    timeline.pNext = NULL;
    dci.enabledExtensionCount = 8; // maintenance1 not enabled
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_SUCCESS && device);
    PFN_vkGetDeviceQueue getQueue = (PFN_vkGetDeviceQueue)vkGetDeviceProcAddr(device, "vkGetDeviceQueue");
    PFN_vkQueueSubmit2KHR submit2 = (PFN_vkQueueSubmit2KHR)vkGetDeviceProcAddr(device, "vkQueueSubmit2KHR");
    CHECK(!vkGetDeviceProcAddr(device, "vkTrimCommandPoolKHR"));
    CHECK(!vkGetDeviceProcAddr(device, "vkCreateRenderPass2KHR"));
    CHECK(!vkGetDeviceProcAddr(device, "vkCmdBeginRenderingKHR"));
    CHECK(!vkGetDeviceProcAddr(device, "vkCreateDescriptorUpdateTemplateKHR"));
    CHECK(!vkGetDeviceProcAddr(device, "vkCmdDispatchBaseKHR"));
    PFN_vkCreateShaderModule groupShader =
        (PFN_vkCreateShaderModule)vkGetDeviceProcAddr(device, "vkCreateShaderModule");
    VkShaderModuleCreateInfo groupSm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                        .codeSize = sizeof(device_group_compute),
                                        .pCode = device_group_compute};
    VkShaderModule noGroup = VK_NULL_HANDLE;
    VkShaderModuleCreateInfo noRelaxed = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                          .codeSize = sizeof(relaxed_compute),
                                          .pCode = relaxed_compute};
    CHECK(groupShader && groupShader(device, &noRelaxed, NULL, &noGroup) == VK_ERROR_INITIALIZATION_FAILED && !noGroup);
    VkShaderModuleCreateInfo noClassSm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                          .codeSize = sizeof(storage_class_compute),
                                          .pCode = storage_class_compute};
    CHECK(groupShader && groupShader(device, &noClassSm, NULL, &noGroup) == VK_ERROR_FEATURE_NOT_PRESENT && !noGroup);
    CHECK(groupShader && groupShader(device, &groupSm, NULL, &noGroup) == VK_ERROR_FEATURE_NOT_PRESENT && !noGroup);
    VkQueue disabledQueue = NULL;
    CHECK(getQueue && submit2);
    getQueue(device, 0, 0, &disabledQueue);
    CHECK(disabledQueue && submit2(disabledQueue, 0, NULL, VK_NULL_HANDLE) == VK_ERROR_FEATURE_NOT_PRESENT);
    PFN_vkCreateSemaphore createSem = (PFN_vkCreateSemaphore)vkGetDeviceProcAddr(device, "vkCreateSemaphore");
    VkSemaphoreTypeCreateInfo semType = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                         .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE};
    VkSemaphoreCreateInfo semInfo = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &semType};
    VkSemaphore disabledSemaphore = VK_NULL_HANDLE;
    CHECK(createSem && createSem(device, &semInfo, NULL, &disabledSemaphore) == VK_ERROR_FEATURE_NOT_PRESENT);
    vkDestroyDevice(device, NULL);
    device = NULL;
    dci.enabledExtensionCount = 22;
    timeline.pNext = &multiview;
    multiview.multiview = VK_FALSE;
    dynamicRendering.dynamicRendering = VK_FALSE;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_SUCCESS && device);
    PFN_vkCreateShaderModule disabledShader =
        (PFN_vkCreateShaderModule)vkGetDeviceProcAddr(device, "vkCreateShaderModule");
    VkShaderModuleCreateInfo disabledInfo = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                             .codeSize = sizeof(multiview_vert),
                                             .pCode = multiview_vert};
    VkShaderModule rejectedShader = VK_NULL_HANDLE;
    VkShaderModuleCreateInfo disabled16 = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                           .codeSize = sizeof(storage16_compute),
                                           .pCode = storage16_compute};
    CHECK(disabledShader &&
          disabledShader(device, &disabled16, NULL, &rejectedShader) == VK_ERROR_FEATURE_NOT_PRESENT &&
          !rejectedShader);
    CHECK(disabledShader &&
          disabledShader(device, &disabledInfo, NULL, &rejectedShader) == VK_ERROR_FEATURE_NOT_PRESENT);
    PFN_vkCmdBeginRenderingKHR disabledRender =
        (PFN_vkCmdBeginRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdBeginRenderingKHR");
    PFN_vkCreateCommandPool createPool = (PFN_vkCreateCommandPool)vkGetDeviceProcAddr(device, "vkCreateCommandPool");
    PFN_vkAllocateCommandBuffers allocateCmd =
        (PFN_vkAllocateCommandBuffers)vkGetDeviceProcAddr(device, "vkAllocateCommandBuffers");
    PFN_vkBeginCommandBuffer beginCmd = (PFN_vkBeginCommandBuffer)vkGetDeviceProcAddr(device, "vkBeginCommandBuffer");
    PFN_vkEndCommandBuffer endCmd = (PFN_vkEndCommandBuffer)vkGetDeviceProcAddr(device, "vkEndCommandBuffer");
    PFN_vkDestroyCommandPool destroyPool =
        (PFN_vkDestroyCommandPool)vkGetDeviceProcAddr(device, "vkDestroyCommandPool");
    CHECK(disabledRender && createPool && allocateCmd && beginCmd && endCmd && destroyPool);
    VkCommandPool pool = VK_NULL_HANDLE;
    VkCommandPoolCreateInfo poolInfo = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    CHECK(createPool(device, &poolInfo, NULL, &pool) == VK_SUCCESS);
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    VkCommandBufferAllocateInfo ca = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = pool, .commandBufferCount = 1};
    CHECK(allocateCmd(device, &ca, &cmd) == VK_SUCCESS);
    VkCommandBufferBeginInfo bi = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    CHECK(beginCmd(cmd, &bi) == VK_SUCCESS);
    VkRenderingInfo disabledInfo2 = {.sType = VK_STRUCTURE_TYPE_RENDERING_INFO};
    disabledRender(cmd, &disabledInfo2);
    CHECK(endCmd(cmd) != VK_SUCCESS);
    destroyPool(device, pool, NULL);
    vkDestroyDevice(device, NULL);
    device = NULL;
    dynamicRendering.dynamicRendering = VK_TRUE;
    multiview.multiview = VK_TRUE;
    sync2.synchronization2 = VK_TRUE;
    timeline.timelineSemaphore = VK_TRUE;
    timeline.pNext = &multiview;
    dci.enabledExtensionCount = 22;
    VkPhysicalDevice wrongPhysical[2] = {(VkPhysicalDevice)(uintptr_t)0x1234, physical};
    VkDeviceGroupDeviceCreateInfo groupCreate = {.sType = VK_STRUCTURE_TYPE_DEVICE_GROUP_DEVICE_CREATE_INFO,
                                                 .pNext = &features,
                                                 .physicalDeviceCount = 1,
                                                 .pPhysicalDevices = wrongPhysical};
    dci.pNext = &groupCreate;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    groupCreate.physicalDeviceCount = 2;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_ERROR_FEATURE_NOT_PRESENT && !device);
    groupCreate.physicalDeviceCount = 1;
    groupCreate.pPhysicalDevices = &physical;
    features.features.robustBufferAccess = VK_TRUE;
    features.features.independentBlend = VK_TRUE;
    // Use the legacy base feature pointer with the same extension chain.
    // The stock loader fixture exercises the Features2 root instead.
    groupCreate.pNext = features.pNext;
    dci.pEnabledFeatures = &features.features;
    storage16.storageBuffer16BitAccess = VK_TRUE;
    CHECK(vkCreateDevice(physical, &dci, NULL, &device) == VK_SUCCESS && device);
    line("PASS: actual singleton native device group enumeration and translated physical wrapper device creation");
    CHECK(!vkGetDeviceProcAddr(device, "vkBindBufferMemory2"));
    CHECK(!vkGetDeviceProcAddr(device, "vkGetDeviceQueue2"));
    CHECK(vkGetDeviceProcAddr(device, "vkCmdBeginRenderingKHR"));
#if defined(PODISH_VK_INFLIGHT_CLOSE) && defined(PODISH_VK_HAL_WRAPPERS)
    CHECK(inflight_close(loader, physical, instance, device) == 0);
    CHECK(hal->common.close((struct hal_device_common*)hal) == 0);
    return 0;
#endif
    CHECK(stock_gpu(loader, physical, device, 0, -1) == 0);
    // Deliberate lifetime cancellation: close the native device while
    // another guest thread is suspended; no native wait has been retained.
    createSem = (PFN_vkCreateSemaphore)vkGetDeviceProcAddr(device, "vkCreateSemaphore");
    PFN_vkWaitSemaphoresKHR waitTimeline = (PFN_vkWaitSemaphoresKHR)vkGetDeviceProcAddr(device, "vkWaitSemaphoresKHR");
    VkSemaphore abandoning = VK_NULL_HANDLE;
    CHECK(createSem(device, &semInfo, NULL, &abandoning) == VK_SUCCESS);
    struct timeline_wait_probe abandoned = {.wait = waitTimeline,
                                            .device = device,
                                            .semaphores = {abandoning, VK_NULL_HANDLE},
                                            .values = {1, 0},
                                            .count = 1,
                                            .timeout = UINT64_C(10000000000)};
    long waiter;
    CHECK(!start_timeline_wait(&abandoned, &waiter));
#ifdef PODISH_VK_HAL_WRAPPERS
    // The actual descriptor close cancels unsubmitted future work; the
    // native driver never receives the unsatisfied dependency.
    PFN_vkQueueSubmit queueSubmit = (PFN_vkQueueSubmit)vkGetDeviceProcAddr(device, "vkQueueSubmit");
    PFN_vkQueueWaitIdle queueWait = (PFN_vkQueueWaitIdle)vkGetDeviceProcAddr(device, "vkQueueWaitIdle");
    VkQueue retireQueue = NULL;
    getQueue(device, 0, 0, &retireQueue);
    uint64_t futureValue = 999;
    VkTimelineSemaphoreSubmitInfo ti = {.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                                        .waitSemaphoreValueCount = 1,
                                        .pWaitSemaphoreValues = &futureValue};
    VkPipelineStageFlags stage = VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                           .pNext = &ti,
                           .waitSemaphoreCount = 1,
                           .pWaitSemaphores = &abandoning,
                           .pWaitDstStageMask = &stage};
    CHECK(queueSubmit(retireQueue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    struct deferred_idle_probe idle = {.queueWait = queueWait, .queue = retireQueue};
    long idleThread;
    CHECK(!pthread_create(&idleThread, NULL, deferred_idle_worker, &idle));
    while (!__atomic_load_n(&idle.started, __ATOMIC_ACQUIRE))
        sched_yield();
    usleep(20000);
    CHECK(!__atomic_load_n(&idle.done, __ATOMIC_ACQUIRE));
    extern int close(int);
    CHECK(close(HAL_WRAPPER_FD(instance)) == 0);
    CHECK(!pthread_join(idleThread, NULL) && idle.result != VK_SUCCESS);
    line("PASS: descriptor close cancels unsubmitted future wait and pending queue idle");

    CHECK(!pthread_join(waiter, NULL) && abandoned.result != VK_SUCCESS);
    line("PASS: pending timeline wait canceled on actual instance descriptor close");
#else
    vkDestroyDevice(device, NULL);
    CHECK(!pthread_join(waiter, NULL) && abandoned.result != VK_SUCCESS);
    line("PASS: pending timeline wait canceled on actual device destruction");
    vkDestroyInstance(instance, NULL);
#endif
#ifdef PODISH_VK_HAL_WRAPPERS
    CHECK(hal->common.close((struct hal_device_common*)hal) == 0);
#endif
    line("PASS: direct promoted extension dispatch and invalid feature rejection");
    return 0;
}

#ifdef PODISH_VK_SMP
extern int pthread_create(long*, const void*, void* (*)(void*), void*);
extern int pthread_join(long, void**);
static void* worker(void* unused) {
    (void)unused;
    return (void*)(uintptr_t)run_promoted();
}
#endif
int main(void) {
#ifdef PODISH_VK_SMP
    long threads[4];
    for (unsigned i = 0; i < 4; ++i)
        CHECK(pthread_create(&threads[i], NULL, worker, NULL) == 0);
    for (unsigned i = 0; i < 4; ++i) {
        void* result = (void*)1;
        CHECK(pthread_join(threads[i], &result) == 0 && !result);
    }
    line("PASS: four concurrent promoted instance/device/GPU lifetimes");
    return 0;
#else
    return run_promoted();
#endif
}
