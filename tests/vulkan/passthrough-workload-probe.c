// Stock Android 13 loader, genuine native Vulkan rendering, no mock driver.
#define VK_NO_PROTOTYPES
#include "android-loader-property-info.h"
#include "direct-hal-abi.h"
#include "shaders/passthrough-workload-spirv.h"
#include "shaders/triangle-spirv.h"
#include <dlfcn.h>
#include <fcntl.h>
#include <pthread.h>
#include <sched.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>
#include <vulkan/vulkan.h>

#ifndef PODISH_EXPECT_API_MINOR
#define PODISH_EXPECT_API_MINOR 4
#endif
#define WIDTH 2560u
#define HEIGHT 64u
#define WORKERS 4
static void say(const char* s) {
    write(1, s, strlen(s));
    write(1, "\n", 1);
}
static void fail(const char* expr, int line, int rc) {
    char s[256];
    snprintf(s, sizeof(s), "FAIL line %d: %s (rc=%d)", line, expr, rc);
    say(s);
    _exit(1);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x))                                                                                                      \
            fail(#x, __LINE__, 0);                                                                                     \
    } while (0)
#define VK(x)                                                                                                          \
    do {                                                                                                               \
        VkResult rc = (x);                                                                                             \
        if (rc != VK_SUCCESS)                                                                                          \
            fail(#x, __LINE__, rc);                                                                                    \
    } while (0)

static void configure_property(void) {
    (void)mkdir("/dev/__properties__", 0711);
    int fd = open("/dev/__properties__/property_info", O_WRONLY | O_CREAT | O_TRUNC, 0444);
    CHECK(fd >= 0 && write(fd, property_info, sizeof(property_info)) == (long)sizeof(property_info));
    close(fd);
    void* libc = dlopen("libc.so", RTLD_NOW);
    CHECK(libc);
    int (*init)(void) = dlsym(libc, "__system_property_area_init");
    int (*add)(const char*, unsigned, const char*, unsigned) = dlsym(libc, "__system_property_add");
    CHECK(init && add);
    (void)init();
    CHECK(add("ro.hardware.vulkan", 18, "podish-direct", 13) == 0);
}
typedef struct {
    void* base;
    size_t size;
} alloc_header;
static void* VKAPI_PTR host_alloc(void* u, size_t n, size_t a, VkSystemAllocationScope scope) {
    (void)u;
    (void)scope;
    if (!n)
        return NULL;
    if (a < 8)
        a = 8;
    void* b = malloc(n + a + sizeof(alloc_header));
    if (!b)
        return NULL;
    uintptr_t p = ((uintptr_t)b + sizeof(alloc_header) + a - 1) & ~(a - 1);
    alloc_header* h = (alloc_header*)p - 1;
    h->base = b;
    h->size = n;
    return (void*)p;
}
static void VKAPI_PTR host_free(void* u, void* p) {
    (void)u;
    if (p)
        free(((alloc_header*)p - 1)->base);
}
static void* VKAPI_PTR host_realloc(void* u, void* old, size_t n, size_t a, VkSystemAllocationScope scope) {
    if (!old)
        return host_alloc(u, n, a, scope);
    if (!n) {
        host_free(u, old);
        return NULL;
    }
    void* p = host_alloc(u, n, a, scope);
    if (p) {
        size_t old_n = ((alloc_header*)old - 1)->size;
        memcpy(p, old, old_n < n ? old_n : n);
        host_free(u, old);
    }
    return p;
}
static const VkAllocationCallbacks allocator = {
    .pfnAllocation = host_alloc, .pfnReallocation = host_realloc, .pfnFree = host_free};

#define INSTANCE_FUNCTIONS(X)                                                                                          \
    X(vkDestroyInstance)                                                                                               \
    X(vkEnumeratePhysicalDevices) X(vkGetPhysicalDeviceProperties) X(vkGetPhysicalDeviceFeatures2)                     \
        X(vkGetPhysicalDeviceMemoryProperties) X(vkGetPhysicalDeviceQueueFamilyProperties)                             \
            X(vkEnumerateDeviceExtensionProperties) X(vkCreateDevice) X(vkGetDeviceProcAddr)
#define DEVICE_FUNCTIONS(X)                                                                                            \
    X(vkDestroyDevice)                                                                                                 \
    X(vkGetDeviceQueue) X(vkCreateBuffer) X(vkDestroyBuffer) X(vkGetBufferMemoryRequirements) X(vkAllocateMemory)      \
        X(vkFreeMemory) X(vkBindBufferMemory) X(vkMapMemory) X(vkUnmapMemory) X(vkCreateImage) X(vkDestroyImage)       \
            X(vkGetImageMemoryRequirements) X(vkBindImageMemory) X(vkCreateImageView) X(vkDestroyImageView)            \
                X(vkCreateDescriptorSetLayout) X(vkDestroyDescriptorSetLayout) X(vkCreateDescriptorPool)               \
                    X(vkDestroyDescriptorPool) X(vkAllocateDescriptorSets) X(vkCreateDescriptorUpdateTemplate)         \
                        X(vkDestroyDescriptorUpdateTemplate) X(vkUpdateDescriptorSetWithTemplate)                      \
                            X(vkCreatePipelineLayout) X(vkDestroyPipelineLayout) X(vkCreateShaderModule)               \
                                X(vkDestroyShaderModule) X(vkCreateGraphicsPipelines) X(vkDestroyPipeline)             \
                                    X(vkCreateCommandPool) X(vkDestroyCommandPool) X(vkAllocateCommandBuffers)         \
                                        X(vkFreeCommandBuffers) X(vkBeginCommandBuffer) X(vkEndCommandBuffer)          \
                                            X(vkResetCommandPool) X(vkCmdBindPipeline) X(vkCmdBindDescriptorSets)      \
                                                X(vkCmdPushConstants) X(vkCmdDraw) X(vkCmdCopyImageToBuffer)           \
                                                    X(vkCreateSemaphore) X(vkDestroySemaphore) X(vkWaitSemaphores)     \
                                                        X(vkSignalSemaphore) X(vkGetSemaphoreCounterValue)             \
                                                            X(vkDeviceWaitIdle)
#define DECL(name) static PFN_##name name;
INSTANCE_FUNCTIONS(DECL)
DEVICE_FUNCTIONS(DECL)
static PFN_vkCmdBeginRenderingKHR beginRendering;
static PFN_vkCmdEndRenderingKHR endRendering;
static PFN_vkCmdPipelineBarrier2KHR barrier2;
static PFN_vkQueueSubmit2KHR submit2;
static VkDevice device;
static VkQueue queue;
static VkPhysicalDeviceMemoryProperties memoryProps;
static VkPipeline pipeline;
static VkPipelineLayout pipelineLayout;
static VkDescriptorSetLayout setLayout;
static VkDescriptorPool descriptorPool;
static VkDescriptorUpdateTemplate descriptorTemplate;
static VkSemaphore timeline;
static uint32_t family;
static VkDeviceSize mapAlignment;
static uint64_t nextValue;
static int ready;
typedef struct {
    VkImage image;
    VkDeviceMemory imageMemory;
    VkImageView view;
    VkBuffer uniform, readback;
    VkDeviceMemory uniformMemory, readbackMemory;
    float* color;
    uint32_t* pixels;
    VkDescriptorSet set;
    VkCommandPool pool;
    VkCommandBuffer cmd;
} Worker;
static Worker workers[WORKERS];

static uint32_t mem_type(uint32_t bits, uint32_t flags) {
    for (uint32_t i = 0; i < memoryProps.memoryTypeCount; ++i)
        if ((bits & (1u << i)) && (memoryProps.memoryTypes[i].propertyFlags & flags) == flags)
            return i;
    fail("memory type", __LINE__, 0);
    return 0;
}
static VkDeviceMemory allocate(VkMemoryRequirements req, uint32_t flags) {
    VkMemoryAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                               .allocationSize = req.size,
                               .memoryTypeIndex = mem_type(req.memoryTypeBits, flags)};
    VkDeviceMemory m = VK_NULL_HANDLE;
    VK(vkAllocateMemory(device, &ai, &allocator, &m));
    CHECK(m);
    return m;
}
static void make_buffer(VkDeviceSize size, VkBufferUsageFlags usage, VkBuffer* buffer, VkDeviceMemory* mem,
                        void** mapped) {
    VkBufferCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                             .size = size,
                             .usage = usage,
                             .sharingMode = VK_SHARING_MODE_EXCLUSIVE};
    VK(vkCreateBuffer(device, &ci, &allocator, buffer));
    VkMemoryRequirements req;
    vkGetBufferMemoryRequirements(device, *buffer, &req);
    *mem = allocate(req, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    VK(vkBindBufferMemory(device, *buffer, *mem, 0));
    VK(vkMapMemory(device, *mem, 0, VK_WHOLE_SIZE, 0, mapped));
    CHECK(*mapped && (uintptr_t)*mapped % mapAlignment == 0);
}
static void make_worker(Worker* w) {
    VkImageCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                            .imageType = VK_IMAGE_TYPE_2D,
                            .format = VK_FORMAT_R8G8B8A8_UNORM,
                            .extent = {WIDTH, HEIGHT, 1},
                            .mipLevels = 1,
                            .arrayLayers = 1,
                            .samples = VK_SAMPLE_COUNT_1_BIT,
                            .tiling = VK_IMAGE_TILING_OPTIMAL,
                            .usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT,
                            .sharingMode = VK_SHARING_MODE_EXCLUSIVE,
                            .initialLayout = VK_IMAGE_LAYOUT_UNDEFINED};
    VK(vkCreateImage(device, &ci, &allocator, &w->image));
    VkMemoryRequirements req;
    vkGetImageMemoryRequirements(device, w->image, &req);
    w->imageMemory = allocate(req, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    VK(vkBindImageMemory(device, w->image, w->imageMemory, 0));
    VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                .image = w->image,
                                .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                .format = ci.format,
                                .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    VK(vkCreateImageView(device, &vi, &allocator, &w->view));
    make_buffer(16, VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT, &w->uniform, &w->uniformMemory, (void**)&w->color);
    make_buffer(WIDTH * HEIGHT * 4, VK_BUFFER_USAGE_TRANSFER_DST_BIT, &w->readback, &w->readbackMemory,
                (void**)&w->pixels);
    VkDescriptorSetAllocateInfo dai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                       .descriptorPool = descriptorPool,
                                       .descriptorSetCount = 1,
                                       .pSetLayouts = &setLayout};
    VK(vkAllocateDescriptorSets(device, &dai, &w->set));
    VkDescriptorBufferInfo data = {.buffer = w->uniform, .offset = 0, .range = 16};
    vkUpdateDescriptorSetWithTemplate(device, w->set, descriptorTemplate, &data);
    VkCommandPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
    VK(vkCreateCommandPool(device, &pi, &allocator, &w->pool));
    VkCommandBufferAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                      .commandPool = w->pool,
                                      .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                      .commandBufferCount = 1};
    VK(vkAllocateCommandBuffers(device, &ai, &w->cmd));
}
static void destroy_worker(Worker* w) {
    vkDestroyCommandPool(device, w->pool, &allocator);
    vkUnmapMemory(device, w->uniformMemory);
    vkUnmapMemory(device, w->readbackMemory);
    vkDestroyBuffer(device, w->uniform, &allocator);
    vkDestroyBuffer(device, w->readback, &allocator);
    vkFreeMemory(device, w->uniformMemory, &allocator);
    vkFreeMemory(device, w->readbackMemory, &allocator);
    vkDestroyImageView(device, w->view, &allocator);
    vkDestroyImage(device, w->image, &allocator);
    vkFreeMemory(device, w->imageMemory, &allocator);
}
static void image_barrier(VkCommandBuffer cmd, VkImage image, VkImageLayout old, VkImageLayout next,
                          VkPipelineStageFlags2 src, VkAccessFlags2 sa, VkPipelineStageFlags2 dst, VkAccessFlags2 da) {
    VkImageMemoryBarrier2 b = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                               .srcStageMask = src,
                               .srcAccessMask = sa,
                               .dstStageMask = dst,
                               .dstAccessMask = da,
                               .oldLayout = old,
                               .newLayout = next,
                               .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                               .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                               .image = image,
                               .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    VkDependencyInfo dep = {
        .sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO, .imageMemoryBarrierCount = 1, .pImageMemoryBarriers = &b};
    barrier2(cmd, &dep);
}
static void* record(void* arg) {
    Worker* w = arg;
    __atomic_fetch_add(&ready, 1, __ATOMIC_SEQ_CST);
    while (__atomic_load_n(&ready, __ATOMIC_SEQ_CST) < WORKERS)
        sched_yield();
    VK(vkResetCommandPool(device, w->pool, 0));
    VkCommandBufferBeginInfo bi = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VK(vkBeginCommandBuffer(w->cmd, &bi));
    image_barrier(w->cmd, w->image, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                  VK_PIPELINE_STAGE_2_NONE, 0, VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,
                  VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
    VkRenderingAttachmentInfo att = {.sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                                     .imageView = w->view,
                                     .imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                     .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                     .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                     .clearValue.color = {{0, 0, 0, 1}}};
    VkRenderingInfo info = {.sType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                            .renderArea = {{0, 0}, {WIDTH, HEIGHT}},
                            .layerCount = 1,
                            .colorAttachmentCount = 1,
                            .pColorAttachments = &att};
    beginRendering(w->cmd, &info);
    vkCmdBindPipeline(w->cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
    vkCmdBindDescriptorSets(w->cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipelineLayout, 0, 1, &w->set, 0, NULL);
    float push[4] = {1, 1, 1, 1};
    vkCmdPushConstants(w->cmd, pipelineLayout, VK_SHADER_STAGE_FRAGMENT_BIT, 0, 16, push);
    vkCmdDraw(w->cmd, 3, 1, 0, 0);
    endRendering(w->cmd);
    image_barrier(w->cmd, w->image, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                  VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT, VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,
                  VK_PIPELINE_STAGE_2_COPY_BIT, VK_ACCESS_2_TRANSFER_READ_BIT);
    VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                              .imageExtent = {WIDTH, HEIGHT, 1}};
    vkCmdCopyImageToBuffer(w->cmd, w->image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, w->readback, 1, &copy);
    VkBufferMemoryBarrier2 b = {.sType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2,
                                .srcStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                                .srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                                .dstStageMask = VK_PIPELINE_STAGE_2_HOST_BIT,
                                .dstAccessMask = VK_ACCESS_2_HOST_READ_BIT,
                                .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                .buffer = w->readback,
                                .offset = 0,
                                .size = VK_WHOLE_SIZE};
    VkDependencyInfo dep = {
        .sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO, .bufferMemoryBarrierCount = 1, .pBufferMemoryBarriers = &b};
    barrier2(w->cmd, &dep);
    VK(vkEndCommandBuffer(w->cmd));
    return NULL;
}
static VkResult wait_value(uint64_t value, uint64_t timeout) {
    VkSemaphoreWaitInfo wi = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO,
                              .semaphoreCount = 1,
                              .pSemaphores = &timeline,
                              .pValues = &value};
    return vkWaitSemaphores(device, &wi, timeout);
}
static void* waiter(void* ignored) {
    (void)ignored;
    VK(wait_value(1, UINT64_MAX));
    return NULL;
}
static void make_pipeline(void) {
    VkDescriptorSetLayoutBinding b = {.binding = 0,
                                      .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                      .descriptorCount = 1,
                                      .stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT};
    VkDescriptorSetLayoutCreateInfo si = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &b};
    VK(vkCreateDescriptorSetLayout(device, &si, &allocator, &setLayout));
    VkDescriptorPoolSize ps = {VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, WORKERS};
    VkDescriptorPoolCreateInfo pi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                     .maxSets = WORKERS,
                                     .poolSizeCount = 1,
                                     .pPoolSizes = &ps};
    VK(vkCreateDescriptorPool(device, &pi, &allocator, &descriptorPool));
    VkDescriptorUpdateTemplateEntry entry = {.dstBinding = 0,
                                             .descriptorCount = 1,
                                             .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                             .stride = sizeof(VkDescriptorBufferInfo)};
    VkDescriptorUpdateTemplateCreateInfo ti = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_UPDATE_TEMPLATE_CREATE_INFO,
                                               .descriptorUpdateEntryCount = 1,
                                               .pDescriptorUpdateEntries = &entry,
                                               .templateType = VK_DESCRIPTOR_UPDATE_TEMPLATE_TYPE_DESCRIPTOR_SET,
                                               .descriptorSetLayout = setLayout};
    VK(vkCreateDescriptorUpdateTemplate(device, &ti, &allocator, &descriptorTemplate));
    VkPushConstantRange range = {VK_SHADER_STAGE_FRAGMENT_BIT, 0, 16};
    VkPipelineLayoutCreateInfo li = {.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
                                     .setLayoutCount = 1,
                                     .pSetLayouts = &setLayout,
                                     .pushConstantRangeCount = 1,
                                     .pPushConstantRanges = &range};
    VK(vkCreatePipelineLayout(device, &li, &allocator, &pipelineLayout));
    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = sizeof(triangle_vert),
                                   .pCode = triangle_vert};
    VkShaderModule vs, fs;
    VK(vkCreateShaderModule(device, &sm, &allocator, &vs));
    sm.codeSize = sizeof(workload_frag);
    sm.pCode = workload_frag;
    VK(vkCreateShaderModule(device, &sm, &allocator, &fs));
    VkPipelineShaderStageCreateInfo stages[] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                 .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                 .module = vs,
                                                 .pName = "main"},
                                                {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                 .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                 .module = fs,
                                                 .pName = "main"}};
    VkPipelineVertexInputStateCreateInfo vin = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo ia = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                 .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport vp[] = {{0, 0, WIDTH, HEIGHT, 0, 1}, {0, 0, WIDTH, HEIGHT, 0, 1}};
    VkRect2D sc[] = {{{0, 0}, {WIDTH, HEIGHT}}, {{0, 0}, {WIDTH, HEIGHT}}};
    VkPipelineViewportStateCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                            .viewportCount = 2,
                                            .pViewports = vp,
                                            .scissorCount = 2,
                                            .pScissors = sc};
    VkPipelineRasterizationStateCreateInfo rs = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                                                 .polygonMode = VK_POLYGON_MODE_FILL,
                                                 .cullMode = VK_CULL_MODE_NONE,
                                                 .frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE,
                                                 .lineWidth = 1};
    VkPipelineMultisampleStateCreateInfo ms = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                               .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
    VkPipelineColorBlendAttachmentState ca = {.colorWriteMask = 15};
    VkPipelineColorBlendStateCreateInfo cb = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, .attachmentCount = 1, .pAttachments = &ca};
    VkFormat format = VK_FORMAT_R8G8B8A8_UNORM;
    VkPipelineRenderingCreateInfo ri = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO,
                                        .colorAttachmentCount = 1,
                                        .pColorAttachmentFormats = &format};
    VkGraphicsPipelineCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                                       .pNext = &ri,
                                       .stageCount = 2,
                                       .pStages = stages,
                                       .pVertexInputState = &vin,
                                       .pInputAssemblyState = &ia,
                                       .pViewportState = &vi,
                                       .pRasterizationState = &rs,
                                       .pMultisampleState = &ms,
                                       .pColorBlendState = &cb,
                                       .layout = pipelineLayout};
    VK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &ci, &allocator, &pipeline));
    vkDestroyShaderModule(device, vs, &allocator);
    vkDestroyShaderModule(device, fs, &allocator);
}

int main(void) {
    configure_property();
    void* loader = dlopen("/system/lib64/libvulkan.so", RTLD_NOW);
    CHECK(loader);
    PFN_vkGetInstanceProcAddr gipa = dlsym(loader, "vkGetInstanceProcAddr");
    CHECK(gipa);
    PFN_vkCreateInstance create = dlsym(loader, "vkCreateInstance");
    CHECK(create);
    PFN_vkEnumerateInstanceVersion version = dlsym(loader, "vkEnumerateInstanceVersion");
    CHECK(version);
    uint32_t loaderVersion = 0;
    VK(version(&loaderVersion));
    // The HAL must report its exact ICD version (the stock loader may report
    // its own higher version per the Vulkan loader contract).
    void* module = dlopen("/vendor/lib64/hw/vulkan.podish-direct.so", RTLD_NOW);
    CHECK(module);
    struct hal_module* hmi = dlsym(module, "HMI");
    CHECK(hmi);
    struct hal_device* hal = NULL;
    CHECK(hmi->methods->open(hmi, "vk0", (struct hal_device_common**)&hal) == 0);
    PFN_vkEnumerateInstanceVersion halVersion =
        (PFN_vkEnumerateInstanceVersion)hal->get(NULL, "vkEnumerateInstanceVersion");
    CHECK(halVersion);
    uint32_t api = 0;
    VK(halVersion(&api));
    CHECK(hal->common.close(&hal->common) == 0);
    uint32_t expectedInstance = PODISH_EXPECT_API_MINOR < 3 ? PODISH_EXPECT_API_MINOR : 3;
    CHECK(VK_API_VERSION_MAJOR(api) == 1 && VK_API_VERSION_MINOR(api) == expectedInstance);
    char msg[256];
    snprintf(msg, sizeof(msg), "PASS: stock loader instance %u.%u.%u, HAL/ICD instance %u.%u.%u",
             VK_API_VERSION_MAJOR(loaderVersion), VK_API_VERSION_MINOR(loaderVersion),
             VK_API_VERSION_PATCH(loaderVersion), VK_API_VERSION_MAJOR(api), VK_API_VERSION_MINOR(api),
             VK_API_VERSION_PATCH(api));
    say(msg);
    PFN_vkEnumerateInstanceExtensionProperties enumerateExt = dlsym(loader, "vkEnumerateInstanceExtensionProperties");
    CHECK(enumerateExt);
    uint32_t n = 0;
    VK(enumerateExt(NULL, &n, NULL));
    CHECK(n > 1);
    VkExtensionProperties single;
    uint32_t one = 1;
    CHECK(enumerateExt(NULL, &one, &single) == VK_INCOMPLETE && one == 1);
    VkApplicationInfo app = {
        .sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .pApplicationName = "passthrough workload", .apiVersion = api};
    VkInstanceCreateInfo ci = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app};
    VkInstance instance;
    VK(create(&ci, &allocator, &instance));
#define LOAD_I(name)                                                                                                   \
    name = (PFN_##name)gipa(instance, #name);                                                                          \
    CHECK(name);
    INSTANCE_FUNCTIONS(LOAD_I)
    CHECK(gipa(instance, "vkCmdBeginRenderingKHR") != NULL); // before logical device creation
    CHECK(hmi->methods->open(hmi, "vk0", (struct hal_device_common**)&hal) == 0);
    CHECK(hal->get(instance, "vkCmdBeginRenderingKHR") && !hal->get(instance, "vkCreateMetalSurfaceEXT"));
    PFN_vkGetDeviceProcAddr rawGdpa = (PFN_vkGetDeviceProcAddr)hal->get(instance, "vkGetDeviceProcAddr");
    CHECK(rawGdpa && hal->common.close(&hal->common) == 0);
    n = 1;
    VkPhysicalDevice physical;
    VK(vkEnumeratePhysicalDevices(instance, &n, &physical));
    CHECK(n == 1);
    VkPhysicalDevice again;
    VK(vkEnumeratePhysicalDevices(instance, &n, &again));
    CHECK(again == physical);
    n = 0;
    VK(vkEnumerateDeviceExtensionProperties(physical, NULL, &n, NULL));
    CHECK(n > 1);
    one = 1;
    CHECK(vkEnumerateDeviceExtensionProperties(physical, NULL, &one, &single) == VK_INCOMPLETE && one == 1);
    VkPhysicalDeviceProperties props;
    vkGetPhysicalDeviceProperties(physical, &props);
    CHECK(VK_API_VERSION_MINOR(props.apiVersion) == PODISH_EXPECT_API_MINOR);
    mapAlignment = props.limits.minMemoryMapAlignment;
    CHECK(mapAlignment);
    CHECK(props.limits.maxImageDimension2D > 2048 && props.limits.maxViewports > 1 &&
          props.limits.maxMemoryAllocationCount > 64);
    snprintf(msg, sizeof(msg), "PASS: physical API %u.%u.%u, max2D=%u, viewports=%u, allocations=%u",
             VK_API_VERSION_MAJOR(props.apiVersion), VK_API_VERSION_MINOR(props.apiVersion),
             VK_API_VERSION_PATCH(props.apiVersion), props.limits.maxImageDimension2D, props.limits.maxViewports,
             props.limits.maxMemoryAllocationCount);
    say(msg);
    VkPhysicalDeviceDynamicRenderingFeatures dyn = {.sType =
                                                        VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES};
    VkPhysicalDeviceSynchronization2Features sync = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES, .pNext = &dyn};
    VkPhysicalDeviceTimelineSemaphoreFeatures tl = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES, .pNext = &sync};
    struct unknown {
        VkStructureType sType;
        void* pNext;
        uint64_t sentinel;
    } unknown = {0x7fff0000, &tl, 0x1122334455667788ull};
    VkPhysicalDeviceFeatures2 f = {.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, .pNext = &unknown};
    vkGetPhysicalDeviceFeatures2(physical, &f);
    CHECK(f.pNext == &unknown && unknown.pNext == &tl && unknown.sentinel == 0x1122334455667788ull &&
          dyn.dynamicRendering && sync.synchronization2 && tl.timelineSemaphore && f.features.multiViewport &&
          !f.features.sparseBinding);
    say("PASS: unknown output pNext preserved, later features filled; allocation callbacks and VK_INCOMPLETE");
    vkGetPhysicalDeviceMemoryProperties(physical, &memoryProps);
    VkQueueFamilyProperties qp[32];
    n = 32;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &n, qp);
    for (family = 0; family < n; family++)
        if (qp[family].queueFlags & VK_QUEUE_GRAPHICS_BIT)
            break;
    CHECK(family < n);
    float priority = 1;
    VkDeviceQueueCreateInfo qi = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                  .queueFamilyIndex = family,
                                  .queueCount = 1,
                                  .pQueuePriorities = &priority};
    const char* extensions[] = {"VK_KHR_dynamic_rendering", "VK_KHR_synchronization2"};
    VkPhysicalDeviceFeatures requested = {.multiViewport = VK_TRUE};
    VkDeviceCreateInfo di = {.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                             .pNext = &tl,
                             .queueCreateInfoCount = 1,
                             .pQueueCreateInfos = &qi,
                             .pEnabledFeatures = &requested,
                             .enabledExtensionCount = 2,
                             .ppEnabledExtensionNames = extensions};
    VkPhysicalDeviceFeatures unsupported = {.sparseBinding = VK_TRUE};
    VkDeviceCreateInfo bad = di;
    bad.pNext = NULL;
    bad.pEnabledFeatures = &unsupported;
    VkDevice denied = VK_NULL_HANDLE;
    CHECK(vkCreateDevice(physical, &bad, &allocator, &denied) == VK_ERROR_FEATURE_NOT_PRESENT && !denied);
    bad.pEnabledFeatures = NULL;
    bad.pNext = &unknown;
    CHECK(vkCreateDevice(physical, &bad, &allocator, &denied) != VK_SUCCESS && !denied);
    VK(vkCreateDevice(physical, &di, &allocator, &device));
    CHECK(rawGdpa(device, "vkCmdBeginRenderingKHR") && !rawGdpa(device, "vkGetPhysicalDeviceProperties") &&
          !rawGdpa(device, "vkCmdSetRasterizerDiscardEnableEXT"));
    say("PASS: precise HAL resolver before/after device, feature-mask rejection and input pNext fail-closed");
#define LOAD_D(name)                                                                                                   \
    name = (PFN_##name)vkGetDeviceProcAddr(device, #name);                                                             \
    CHECK(name);
    DEVICE_FUNCTIONS(LOAD_D)
    beginRendering = (PFN_vkCmdBeginRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdBeginRenderingKHR");
    endRendering = (PFN_vkCmdEndRenderingKHR)vkGetDeviceProcAddr(device, "vkCmdEndRenderingKHR");
    barrier2 = (PFN_vkCmdPipelineBarrier2KHR)vkGetDeviceProcAddr(device, "vkCmdPipelineBarrier2KHR");
    submit2 = (PFN_vkQueueSubmit2KHR)vkGetDeviceProcAddr(device, "vkQueueSubmit2KHR");
    CHECK(beginRendering && endRendering && barrier2 && submit2);
    vkGetDeviceQueue(device, family, 0, &queue);
    CHECK(queue);
    VkQueue queueAgain;
    vkGetDeviceQueue(device, family, 0, &queueAgain);
    CHECK(queueAgain == queue);
#ifdef PODISH_ARENA_STRESS
    VkCommandPoolCreateInfo cp = {.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = family};
    VkCommandPool arenaPool;
    VK(vkCreateCommandPool(device, &cp, &allocator, &arenaPool));
    enum { ARENA_COUNT = 8300 };
    VkCommandBuffer* many = malloc(ARENA_COUNT * sizeof(*many));
    CHECK(many);
    VkCommandBufferAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                                      .commandPool = arenaPool,
                                      .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                                      .commandBufferCount = ARENA_COUNT};
    VK(vkAllocateCommandBuffers(device, &ai, many));
    for (unsigned i = 0; i < ARENA_COUNT; i++)
        CHECK(many[i] && HAL_WRAPPER_WORDS(many[i])[0] != PODISH_HAL_MAGIC);
    vkFreeCommandBuffers(device, arenaPool, ARENA_COUNT, many);
    ai.commandBufferCount = 1;
    VkCommandBuffer recycled;
    VK(vkAllocateCommandBuffers(device, &ai, &recycled));
    int reused = 0;
    for (unsigned i = 0; i < ARENA_COUNT; i++)
        if (recycled == many[i])
            reused = 1;
    CHECK(reused);
    vkDestroyCommandPool(device, arenaPool, &allocator);
    free(many);
    say("PASS: 8300 dispatch wrappers crossed arena segment; freed command buffer slot reused");
#endif
    VkSemaphoreTypeCreateInfo type = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
                                      .semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE,
                                      .initialValue = 0};
    VkSemaphoreCreateInfo sem = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, .pNext = &type};
    VK(vkCreateSemaphore(device, &sem, &allocator, &timeline));
    CHECK(wait_value(1, 0) == VK_TIMEOUT && wait_value(1, 1000000) == VK_TIMEOUT);
    pthread_t thread;
    CHECK(!pthread_create(&thread, NULL, waiter, NULL));
    usleep(10000);
    VkSemaphoreSignalInfo sig = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO, .semaphore = timeline, .value = 1};
    VK(vkSignalSemaphore(device, &sig));
    CHECK(!pthread_join(thread, NULL));
    nextValue = 1;
    say("PASS: native timeline zero/finite timeout and cross-thread signal/wait");
    make_pipeline();
    for (int i = 0; i < WORKERS; i++)
        make_worker(&workers[i]);
    for (int frame = 0; frame < 3; frame++) {
        ready = 0;
        pthread_t threads[WORKERS];
        uint32_t expected[WORKERS];
        for (int i = 0; i < WORKERS; i++) {
            Worker* w = &workers[i];
            int channel = (frame + i) % 3;
            for (int c = 0; c < 3; c++)
                w->color[c] = (c == channel) ? 1 : 0;
            w->color[3] = 1;
            expected[i] = 0xff000000u | (0xffu << (channel * 8));
            CHECK(!pthread_create(&threads[i], NULL, record, w));
        }
        for (int i = 0; i < WORKERS; i++)
            CHECK(!pthread_join(threads[i], NULL));
        for (int i = 0; i < WORKERS; i++) {
            VkCommandBufferSubmitInfo cb = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO,
                                            .commandBuffer = workers[i].cmd};
            VkSemaphoreSubmitInfo signal = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                                            .semaphore = timeline,
                                            .value = ++nextValue,
                                            .stageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT};
            VkSubmitInfo2 submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2,
                                    .commandBufferInfoCount = 1,
                                    .pCommandBufferInfos = &cb,
                                    .signalSemaphoreInfoCount = 1,
                                    .pSignalSemaphoreInfos = &signal};
            VK(submit2(queue, 1, &submit, VK_NULL_HANDLE));
        }
#ifdef PODISH_ABNORMAL_EXIT
#ifdef PODISH_ABNORMAL_BLOCKED
        VkSemaphoreSubmitInfo blocked = {.sType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                                         .semaphore = timeline,
                                         .value = nextValue + 100,
                                         .stageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT};
        VkSubmitInfo2 blockedSubmit = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2, .waitSemaphoreInfoCount = 1, .pWaitSemaphoreInfos = &blocked};
        VK(submit2(queue, 1, &blockedSubmit, VK_NULL_HANDLE));
        say("PASS: exiting with unresolved native timeline dependency");
#else
        uint64_t observed;
        VK(vkGetSemaphoreCounterValue(device, timeline, &observed));
        snprintf(msg, sizeof(msg), "PASS: exiting with submitted native work and live mappings (timeline %llu/%llu)",
                 (unsigned long long)observed, (unsigned long long)nextValue);
        say(msg);
#endif
        return 0;
#endif
        VK(wait_value(nextValue, UINT64_MAX));
        uint64_t value;
        VK(vkGetSemaphoreCounterValue(device, timeline, &value));
        CHECK(value >= nextValue);
        for (int i = 0; i < WORKERS; i++) {
            CHECK(workers[i].pixels[(HEIGHT / 2) * WIDTH + WIDTH / 2] == expected[i]);
            CHECK(workers[i].pixels[0] == 0xff000000u);
        }
    }
    say("PASS: 4 parallel command pools, 12 dynamic-rendering/Sync2 submissions, persistent coherent UBO/readback "
        "pixels, descriptor template and push constants");
    VK(vkDeviceWaitIdle(device));
    vkDestroyDescriptorPool(device, descriptorPool, &allocator);
    for (int i = 0; i < WORKERS; i++)
        destroy_worker(&workers[i]);
    vkDestroyDescriptorUpdateTemplate(device, descriptorTemplate, &allocator);
    vkDestroyPipeline(device, pipeline, &allocator);
    vkDestroyPipelineLayout(device, pipelineLayout, &allocator);
    vkDestroyDescriptorSetLayout(device, setLayout, &allocator);
    vkDestroySemaphore(device, timeline, &allocator);
    vkDestroyDevice(device, &allocator);
    vkDestroyInstance(instance, &allocator);
    say("PASS: passthrough workload complete");
    return 0;
}
