// Standard Vulkan structures sent through the direct AArch64 device ABI.
#include <vulkan/vulkan_core.h>

enum {
    vk_create_instance = 1,
    vk_destroy_instance = 2,
    vk_enumerate_physical_devices = 3,
    vk_get_queue_families = 7,
    vk_create_device = 12,
    vk_destroy_device = 13,
    vk_get_queue = 24,
    vk_queue_wait_idle = 25,
    vk_device_wait_idle = 26
};

struct vulkan_session {
    long fd;
    VkInstance instance;
    VkDevice device;
    VkQueue queue;
};

static long vulkan_call(long fd, word operation, word a, word b, word c, word d) {
    word frame[] = {operation, a, b, c, d, 0, 0, (word)fd};
    long result = SYS(nr_ioctl, fd, 0xc0405056U, frame);
    return result < 0 ? result : (long)frame[0];
}

static void open_vulkan(struct vulkan_session* session) {
    session->fd = OPEN("/dev/podish-vulkan-direct", 2);
    if (session->fd < 0)
        finish(60);
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_1};
    VkInstanceCreateInfo instance_info = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app};
    session->instance = VK_NULL_HANDLE;
    if (vulkan_call(session->fd, vk_create_instance, (word)&instance_info, 0, (word)&session->instance, 0) !=
            VK_SUCCESS ||
        session->instance == VK_NULL_HANDLE)
        finish(61);

    uint32_t physical_count = 4;
    VkPhysicalDevice physical[4];
    if (vulkan_call(session->fd, vk_enumerate_physical_devices, (word)session->instance, (word)&physical_count,
                    (word)physical, 0) != VK_SUCCESS ||
        physical_count == 0)
        finish(62);

    uint32_t queue_count = 16;
    VkQueueFamilyProperties families[16];
    if (vulkan_call(session->fd, vk_get_queue_families, (word)physical[0], (word)&queue_count, (word)families, 0) !=
            VK_SUCCESS ||
        queue_count == 0)
        finish(63);
    uint32_t family = 0;
    while (family < queue_count && !(families[family].queueFlags & VK_QUEUE_GRAPHICS_BIT))
        family++;
    if (family >= queue_count)
        finish(64);

    float priority = 1.0f;
    VkDeviceQueueCreateInfo queue_info = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                          .queueFamilyIndex = family,
                                          .queueCount = 1,
                                          .pQueuePriorities = &priority};
    VkDeviceCreateInfo device_info = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, .queueCreateInfoCount = 1, .pQueueCreateInfos = &queue_info};
    session->device = VK_NULL_HANDLE;
    session->queue = VK_NULL_HANDLE;
    if (vulkan_call(session->fd, vk_create_device, (word)physical[0], (word)&device_info, 0, (word)&session->device) !=
            VK_SUCCESS ||
        session->device == VK_NULL_HANDLE)
        finish(65);
    if (vulkan_call(session->fd, vk_get_queue, (word)session->device, family, 0, (word)&session->queue) != VK_SUCCESS ||
        session->queue == VK_NULL_HANDLE ||
        vulkan_call(session->fd, vk_device_wait_idle, (word)session->device, 0, 0, 0) != VK_SUCCESS)
        finish(66);
}

static void close_vulkan(const struct vulkan_session* session) {
    if (vulkan_call(session->fd, vk_destroy_device, (word)session->device, 0, 0, 0) != VK_SUCCESS ||
        vulkan_call(session->fd, vk_destroy_instance, (word)session->instance, 0, 0, 0) != VK_SUCCESS ||
        SYS(nr_close, session->fd, 0, 0) != 0)
        finish(67);
}

static void verify_vulkan_restore(const struct vulkan_session* old) {
    if (vulkan_call(old->fd, vk_queue_wait_idle, (word)old->queue, 0, 0, 0) != VK_ERROR_DEVICE_LOST ||
        vulkan_call(old->fd, vk_device_wait_idle, (word)old->device, 0, 0, 0) != VK_ERROR_DEVICE_LOST)
        finish(68);
    close_vulkan(old);

    struct vulkan_session fresh;
    open_vulkan(&fresh);
    if (fresh.device == old->device || fresh.queue == old->queue ||
        vulkan_call(fresh.fd, vk_queue_wait_idle, (word)fresh.queue, 0, 0, 0) != VK_SUCCESS)
        finish(69);
    close_vulkan(&fresh);
}
