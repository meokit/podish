// Real Android AImageReader owns a BufferQueue and an ANativeWindow.
// No fabricated callbacks or interposed loader/HAL services. Optional
// isolated diagnostic, expected to require Android graphics services.
static int stock_real_window(void* loader, VkInstance instance, VkPhysicalDevice physical, VkDevice device,
                             uint32_t family) {
    void* media = dlopen("libmediandk.so", 2);
    if (!media) {
        line("BLOCKED: real libmediandk could not load");
        line(dlerror());
        return 1;
    }
    typedef struct AImageReader AImageReader;
    typedef struct ANativeWindow ANativeWindow;
    int (*newReader)(int32_t, int32_t, int32_t, uint64_t, int32_t, AImageReader**) =
        dlsym(media, "AImageReader_newWithUsage");
    int (*getWindow)(AImageReader*, ANativeWindow**) = dlsym(media, "AImageReader_getWindow");
    void (*deleteReader)(AImageReader*) = dlsym(media, "AImageReader_delete");
    CHECK(newReader && getWindow && deleteReader);
    AImageReader* reader = NULL;
    // AIMAGE_FORMAT_RGBA_8888, AHARDWAREBUFFER_USAGE_GPU_COLOR_OUTPUT
    int status = newReader(32, 32, 1, 0x200, 3, &reader);
    result("actual AImageReader_newWithUsage", status);
    if (status != 0 || !reader)
        return 1;
    ANativeWindow* window = NULL;
    status = getWindow(reader, &window);
    result("actual AImageReader_getWindow", status);
    if (status != 0 || !window) {
        deleteReader(reader);
        return 1;
    }
    LOAD(vkCreateAndroidSurfaceKHR);
    LOAD(vkDestroySurfaceKHR);
    LOAD(vkGetPhysicalDeviceSurfaceSupportKHR);
    LOAD(vkGetPhysicalDeviceSurfaceCapabilitiesKHR);
    LOAD(vkGetPhysicalDeviceSurfaceFormatsKHR);
    LOAD(vkCreateSwapchainKHR);
    LOAD(vkDestroySwapchainKHR);
    VkAndroidSurfaceCreateInfoKHR sci = {.sType = VK_STRUCTURE_TYPE_ANDROID_SURFACE_CREATE_INFO_KHR, .window = window};
    VkSurfaceKHR surface = 0;
    VkResult rc = vkCreateAndroidSurfaceKHR(instance, &sci, NULL, &surface);
    result("stock vkCreateAndroidSurfaceKHR with real ANativeWindow", rc);
    if (rc != VK_SUCCESS) {
        deleteReader(reader);
        return 1;
    }
    VkBool32 supported = 0;
    rc = vkGetPhysicalDeviceSurfaceSupportKHR(physical, family, surface, &supported);
    result("stock actual surface support", rc);
    if (rc != VK_SUCCESS || !supported)
        goto blocked;
    VkSurfaceCapabilitiesKHR cap = {0};
    rc = vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical, surface, &cap);
    result("stock actual surface capabilities", rc);
    if (rc != VK_SUCCESS || !(cap.supportedUsageFlags & VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT))
        goto blocked;
    VkSurfaceFormatKHR formats[64];
    uint32_t count = 64;
    rc = vkGetPhysicalDeviceSurfaceFormatsKHR(physical, surface, &count, formats);
    result("stock actual surface formats", rc);
    if (rc != VK_SUCCESS || count > 64)
        goto blocked;
    uint32_t selected = 0;
    while (selected < count && formats[selected].format != VK_FORMAT_R8G8B8A8_UNORM)
        ++selected;
    if (selected == count)
        goto blocked;
    uint32_t images = cap.minImageCount;
    VkExtent2D extent = cap.currentExtent.width == UINT32_MAX ? (VkExtent2D){32, 32} : cap.currentExtent;
    VkCompositeAlphaFlagBitsKHR alpha = cap.supportedCompositeAlpha & VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR
                                            ? VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR
                                            : VK_COMPOSITE_ALPHA_INHERIT_BIT_KHR;
    VkSwapchainCreateInfoKHR ci = {
        .sType = VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR,
        .surface = surface,
        .minImageCount = images,
        .imageFormat = formats[selected].format,
        .imageColorSpace = formats[selected].colorSpace,
        .imageExtent = extent,
        .imageArrayLayers = 1,
        .imageUsage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT,
        .imageSharingMode = VK_SHARING_MODE_EXCLUSIVE,
        .preTransform = cap.currentTransform,
        .compositeAlpha = alpha,
        .presentMode = VK_PRESENT_MODE_FIFO_KHR,
        .clipped = VK_TRUE,
    };
    VkSwapchainKHR swapchain = 0;
    line("Calling stock vkCreateSwapchainKHR with actual AImageReader BufferQueue");
    rc = vkCreateSwapchainKHR(device, &ci, NULL, &swapchain);
    result("stock actual vkCreateSwapchainKHR", rc);
    if (rc != VK_SUCCESS)
        goto blocked;
    CHECK(swapchain);
    vkDestroySwapchainKHR(device, swapchain, NULL);
    vkDestroySurfaceKHR(instance, surface, NULL);
    deleteReader(reader);
    line("PASS: real ANativeWindow swapchain creation and destruction");
    return 0;
blocked:
    vkDestroySurfaceKHR(instance, surface, NULL);
    deleteReader(reader);
    line("BLOCKED: actual Android BufferQueue/graphics services or surface profile");
    return 1;
}
