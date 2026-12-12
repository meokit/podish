// Real Android EGL loader and Vulkan HAL client spanning a process checkpoint.
#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <GLES2/gl2ext.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stdio.h>
#include <string.h>
#include <time.h>
#include <unistd.h>
#include <vulkan/vulkan.h>
#ifdef PODISH_ISOLATED
#include "../../vulkan/android-loader-property-info.h"
#include <dlfcn.h>
#include <sys/stat.h>
static int configure_properties(void) {
    (void)mkdir("/dev/__properties__", 0711);
    int fd = open("/dev/__properties__/property_info", O_WRONLY | O_CREAT | O_TRUNC, 0444);
    if (fd < 0 || write(fd, property_info, sizeof(property_info)) != (ssize_t)sizeof(property_info) || close(fd))
        return 0;
    void* libc = dlopen("libc.so", RTLD_NOW);
    if (!libc)
        return 0;
    int (*init)(void) = (int (*)(void))dlsym(libc, "__system_property_area_init");
    int (*add)(const char*, unsigned, const char*, unsigned) =
        (int (*)(const char*, unsigned, const char*, unsigned))dlsym(libc, "__system_property_add");
    if (!init || !add)
        return 0;
    (void)init();
    return add("ro.hardware.vulkan", 18, "podish-direct", 13) == 0 &&
           add("ro.hardware.egl", 15, "podish_host", 11) == 0;
}
#endif

static void report(const char* fmt, ...) {
    char message[512];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(message, sizeof(message), fmt, ap);
    va_end(ap);
#ifdef PODISH_ISOLATED
    dprintf(STDOUT_FILENO, "PODISH_GRAPHICS_PROBE %s\n", message);
#endif
    int fd = open("/dev/kmsg", O_WRONLY | O_CLOEXEC);
    if (fd >= 0 && n > 0) {
        dprintf(fd, "<6>PODISH_GRAPHICS_PROBE %s", message);
        close(fd);
    }
}
#define REQUIRE(x)                                                                                                     \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            report("FAIL line=%d egl=%#x", __LINE__, eglGetError());                                                   \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
struct egl_session {
    EGLDisplay display;
    EGLContext context;
    EGLSurface surface;
};
struct vk_session {
    VkInstance instance;
    VkDevice device;
    VkQueue queue;
};

static int open_egl(struct egl_session* s) {
    EGLint count;
    EGLConfig config;
    const EGLint attrs[] = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_NONE};
    const EGLint ctx[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
    const EGLint size[] = {EGL_WIDTH, 16, EGL_HEIGHT, 16, EGL_NONE};
    s->display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    if (s->display == EGL_NO_DISPLAY || !eglInitialize(s->display, NULL, NULL) ||
        !eglChooseConfig(s->display, attrs, &config, 1, &count) || count != 1)
        return 0;
    s->context = eglCreateContext(s->display, config, EGL_NO_CONTEXT, ctx);
    s->surface = eglCreatePbufferSurface(s->display, config, size);
    return s->context != EGL_NO_CONTEXT && s->surface != EGL_NO_SURFACE &&
           eglMakeCurrent(s->display, s->surface, s->surface, s->context) && eglSwapBuffers(s->display, s->surface);
}
static int close_egl(struct egl_session* s) {
    return eglMakeCurrent(s->display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT) &&
           eglDestroyContext(s->display, s->context) && eglDestroySurface(s->display, s->surface) &&
           eglTerminate(s->display);
}
static int draw_egl(struct egl_session* s) {
    unsigned char pixel[4] = {0};
    glClearColor(1, 0, 0, 1);
    glClear(GL_COLOR_BUFFER_BIT);
    glReadPixels(0, 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    return glGetError() == GL_NO_ERROR && pixel[0] == 255 && pixel[1] == 0 && pixel[2] == 0 &&
           eglSwapBuffers(s->display, s->surface);
}
static int open_vk(struct vk_session* s) {
    VkApplicationInfo app = {.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_0};
    VkInstanceCreateInfo ii = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app};
    if (vkCreateInstance(&ii, NULL, &s->instance) != VK_SUCCESS)
        return 0;
    uint32_t count = 1;
    VkPhysicalDevice physical;
    if (vkEnumeratePhysicalDevices(s->instance, &count, &physical) != VK_SUCCESS || count != 1)
        return 0;
    VkQueueFamilyProperties families[32];
    count = 32;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &count, families);
    uint32_t family = 0;
    while (family < count && !(families[family].queueFlags & VK_QUEUE_GRAPHICS_BIT))
        family++;
    if (family == count)
        return 0;
    float priority = 1;
    VkDeviceQueueCreateInfo qi = {.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                                  .queueFamilyIndex = family,
                                  .queueCount = 1,
                                  .pQueuePriorities = &priority};
    VkDeviceCreateInfo di = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, .queueCreateInfoCount = 1, .pQueueCreateInfos = &qi};
    if (vkCreateDevice(physical, &di, NULL, &s->device) != VK_SUCCESS)
        return 0;
    vkGetDeviceQueue(s->device, family, 0, &s->queue);
    return s->queue != VK_NULL_HANDLE && vkDeviceWaitIdle(s->device) == VK_SUCCESS;
}
static void close_vk(struct vk_session* s) {
    vkDestroyDevice(s->device, NULL);
    vkDestroyInstance(s->instance, NULL);
}
static int submit_vk(struct vk_session* s) {
    VkFenceCreateInfo create = {.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fence;
    if (vkCreateFence(s->device, &create, NULL, &fence) != VK_SUCCESS)
        return 0;
    VkSubmitInfo submit = {.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO};
    VkResult result = vkQueueSubmit(s->queue, 1, &submit, fence);
    if (result == VK_SUCCESS)
        result = vkWaitForFences(s->device, 1, &fence, VK_TRUE, 1000000000);
    vkDestroyFence(s->device, fence, NULL);
    return result == VK_SUCCESS;
}
int main(int argc, char** argv) {
#ifdef PODISH_ISOLATED
    REQUIRE(configure_properties());
#endif
    struct egl_session egl = {0};
    struct vk_session vk = {0};
    REQUIRE(open_egl(&egl) && draw_egl(&egl));
    report("EGL_READY renderer=%s", glGetString(GL_RENDERER));
    REQUIRE(open_vk(&vk) && submit_vk(&vk));
    report("READY egl_context=%p vk_device=%p", egl.context, (void*)vk.device);
    if (argc > 1 && !strcmp(argv[1], "--baseline")) {
        close_vk(&vk);
        REQUIRE(close_egl(&egl));
        report("BASELINE_PASS");
        return 0;
    }
    int fd = open("/sys/podish/checkpoint", O_RDWR | O_CLOEXEC);
    REQUIRE(fd >= 0 && write(fd, "1\n", 2) == 2);
    for (;;) {
        char state[16] = {0};
        REQUIRE(lseek(fd, 0, SEEK_SET) == 0);
        ssize_t n = read(fd, state, sizeof(state));
        if (n == 5 && !memcmp(state, "idle\n", 5))
            break;
        if (!(n == 8 && !memcmp(state, "pending\n", 8))) {
            report("CHECKPOINT_STATUS n=%zd state=%s", n, state);
            return 1;
        }
        struct timespec delay = {.tv_nsec = 10000000};
        nanosleep(&delay, NULL);
    }
    close(fd);
    GLenum lost = glGetError();
    GLenum drained = glGetError();
    glClear(GL_COLOR_BUFFER_BIT);
    GLenum rearmed = glGetError();
    GLenum drained_again = glGetError();
    report("GL_LOSS_DRAIN first=%#x drained=%#x rearmed=%#x drained_again=%#x", lost, drained, rearmed, drained_again);
    REQUIRE(lost == GL_CONTEXT_LOST_KHR && drained == GL_NO_ERROR && rearmed == GL_CONTEXT_LOST_KHR &&
            drained_again == GL_NO_ERROR);
    EGLBoolean swap = eglSwapBuffers(egl.display, egl.surface);
    EGLint e = eglGetError();
    VkResult device = vkDeviceWaitIdle(vk.device);
    VkResult queue = vkQueueWaitIdle(vk.queue);
    report("RESTORED swap=%d egl=%#x device=%d queue=%d", swap, e, device, queue);
    REQUIRE(!swap && e == EGL_CONTEXT_LOST && device == VK_ERROR_DEVICE_LOST && queue == VK_ERROR_DEVICE_LOST);
    close_vk(&vk);
    REQUIRE(close_egl(&egl));
    struct egl_session fresh_egl = {0};
    struct vk_session fresh_vk = {0};
    REQUIRE(open_egl(&fresh_egl) && draw_egl(&fresh_egl));
    REQUIRE(open_vk(&fresh_vk) && submit_vk(&fresh_vk));
    close_vk(&fresh_vk);
    REQUIRE(close_egl(&fresh_egl));
    report("PASS");
    return 0;
}
