#include "podish_host_zink_bridge.h"

#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <pthread.h>
#include <stdlib.h>
#include <string.h>
#include <vulkan/vulkan.h>

struct pipe_resource;
/* Link to the implementation marker in the Mesa ASTC PBO source patch.
 * Merely compiling a new bridge against an unpatched Mesa cannot qualify it. */
uint32_t podish_mesa_astc_pbo_block_copy_revision(void);

uint32_t podish_zink_astc_pbo_block_copy_revision(void) {
    return podish_mesa_astc_pbo_block_copy_revision();
}

void podish_mesa_zink_set_vk_get_instance_proc_addr(PFN_vkGetInstanceProcAddr get_proc);
void* podish_mesa_zink_export_resource(struct pipe_resource* resource);
struct pipe_resource* podish_mesa_current_texture_resource(uint32_t texture);

static EGLDisplay display;
/* Exclusive process-global native EGL display and injected Vulkan resolver. */
static pthread_mutex_t lifecycle = PTHREAD_MUTEX_INITIALIZER;
static bool direct_owner;
static PFN_vkGetInstanceProcAddr vk_provider;

/* An ICD resolver lacks loader-owned layer enumeration. Match the existing
 * Apple compositor loader shim: direct ICD use has no enabled layers. */
static VKAPI_ATTR VkResult VKAPI_CALL no_instance_layers(uint32_t* count, VkLayerProperties* properties) {
    (void)properties;
    *count = 0;
    return VK_SUCCESS;
}

static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL resolve_vulkan(VkInstance instance, const char* name) {
    if (!strcmp(name, "vkGetInstanceProcAddr"))
        return (PFN_vkVoidFunction)resolve_vulkan;
    if (!vk_provider)
        return NULL;
    PFN_vkVoidFunction proc = vk_provider(instance, name);
    if (!proc && !instance && !strcmp(name, "vkEnumerateInstanceLayerProperties"))
        return (PFN_vkVoidFunction)no_instance_layers;
    return proc;
}

static EGLDisplay open_display(void* resolver) {
    if (!resolver)
        return EGL_NO_DISPLAY;
    vk_provider = (PFN_vkGetInstanceProcAddr)resolver;
    podish_mesa_zink_set_vk_get_instance_proc_addr(resolve_vulkan);
    const EGLAttrib attrs[] = {EGL_NONE};
    EGLDisplay candidate = eglGetPlatformDisplay(EGL_PLATFORM_SURFACELESS_MESA, EGL_DEFAULT_DISPLAY, attrs);
    if (candidate != EGL_NO_DISPLAY && eglInitialize(candidate, NULL, NULL))
        return candidate;
    podish_mesa_zink_set_vk_get_instance_proc_addr(NULL);
    vk_provider = NULL;
    return EGL_NO_DISPLAY;
}

/* No private GL context, surface, or share group is created here. Host code
 * owns all standard EGL objects and selects GLES or desktop GL explicitly. */
void* podish_zink_initialize_direct(void* resolver) {
    pthread_mutex_lock(&lifecycle);
    EGLDisplay result = EGL_NO_DISPLAY;
    if (display == EGL_NO_DISPLAY) {
        result = open_display(resolver);
        if (result != EGL_NO_DISPLAY) {
            display = result;
            direct_owner = true;
        }
    }
    pthread_mutex_unlock(&lifecycle);
    return result;
}

void podish_zink_shutdown_direct(void) {
    pthread_mutex_lock(&lifecycle);
    if (direct_owner) {
        eglTerminate(display);
        display = EGL_NO_DISPLAY;
        direct_owner = false;
        podish_mesa_zink_set_vk_get_instance_proc_addr(NULL);
        vk_provider = NULL;
    }
    pthread_mutex_unlock(&lifecycle);
}

void* podish_zink_export_texture(uint32_t texture) {
    return podish_mesa_zink_export_resource(podish_mesa_current_texture_resource(texture));
}

uint64_t podish_mesa_linear_alignment(EGLDisplay display);
uint32_t podish_mesa_linear_android_format(EGLDisplay display, EGLConfig config);
void* podish_mesa_import_linear(void* pointer, uint64_t size);
int podish_zink_destroy_linear(void* imported);
int podish_mesa_copy_draw_linear(void* imported, uint32_t width, uint32_t height, uint32_t pitch, uint32_t* format,
                                 bool async);
int podish_zink_wait_linear_import(void* imported);
int podish_zink_poll_linear_import(void* imported);

uint64_t podish_zink_linear_alignment(void) {
    return direct_owner && display != EGL_NO_DISPLAY ? podish_mesa_linear_alignment(display) : 0;
}

uint32_t podish_zink_linear_android_format(EGLConfig config) {
    return direct_owner && display != EGL_NO_DISPLAY ? podish_mesa_linear_android_format(display, config) : 0;
}

void* podish_zink_import_draw_linear(void* pointer, uint64_t size) {
    if (!direct_owner || eglGetCurrentContext() == EGL_NO_CONTEXT)
        return NULL;
    return podish_mesa_import_linear(pointer, size);
}

int podish_zink_destroy_draw_linear(void* imported) {
    return podish_zink_destroy_linear(imported);
}

int podish_zink_copy_draw_linear(void* imported, uint32_t width, uint32_t height, uint32_t pitch, uint32_t* format) {
    if (!direct_owner || eglGetCurrentContext() == EGL_NO_CONTEXT)
        return -1;
    return podish_mesa_copy_draw_linear(imported, width, height, pitch, format, false);
}

void* podish_mesa_import_read_linear(void* pointer, uint64_t size);
int podish_mesa_copy_linear_to_texture(void* opaque, uint32_t texture, uint32_t width, uint32_t height, uint32_t pitch,
                                       uint32_t format, bool async);

void* podish_zink_import_read_linear(void* pointer, uint64_t size) {
    if (!direct_owner || eglGetCurrentContext() == EGL_NO_CONTEXT)
        return NULL;
    return podish_mesa_import_read_linear(pointer, size);
}

int podish_zink_copy_linear_to_texture(void* opaque, uint32_t texture, uint32_t width, uint32_t height, uint32_t pitch,
                                       uint32_t format) {
    if (!direct_owner || eglGetCurrentContext() == EGL_NO_CONTEXT)
        return -1;
    return podish_mesa_copy_linear_to_texture(opaque, texture, width, height, pitch, format, false);
}

int podish_zink_submit_linear_to_texture(void* opaque, uint32_t texture, uint32_t width, uint32_t height,
                                         uint32_t pitch, uint32_t format) {
    if (!direct_owner || eglGetCurrentContext() == EGL_NO_CONTEXT)
        return -1;
    return podish_mesa_copy_linear_to_texture(opaque, texture, width, height, pitch, format, true);
}

uint32_t podish_mesa_linear_read_formats(EGLDisplay dpy);
uint32_t podish_zink_linear_read_formats(void) {
    return direct_owner && display != EGL_NO_DISPLAY ? podish_mesa_linear_read_formats(display) : 0;
}

void* podish_mesa_capture_write_texture(uint32_t texture, uint32_t width, uint32_t height);
void podish_mesa_destroy_write_texture(void* opaque);
int podish_mesa_copy_write_linear(void* import, void* source, uint32_t width, uint32_t height, uint32_t pitch,
                                  uint32_t* format, bool async);

void* podish_zink_capture_write_texture(uint32_t texture, uint32_t width, uint32_t height) {
    return direct_owner && eglGetCurrentContext() != EGL_NO_CONTEXT
               ? podish_mesa_capture_write_texture(texture, width, height)
               : NULL;
}
void podish_zink_destroy_write_texture(void* source) {
    podish_mesa_destroy_write_texture(source);
}
int podish_zink_copy_write_linear(void* import, void* source, uint32_t width, uint32_t height, uint32_t pitch,
                                  uint32_t* format) {
    return direct_owner && eglGetCurrentContext() != EGL_NO_CONTEXT
               ? podish_mesa_copy_write_linear(import, source, width, height, pitch, format, false)
               : -1;
}

int podish_mesa_finish_linear(void);
int podish_zink_finish_read_linear(void) {
    return direct_owner && eglGetCurrentContext() != EGL_NO_CONTEXT ? podish_mesa_finish_linear() : -1;
}

int podish_zink_submit_draw_linear(void* imported, uint32_t width, uint32_t height, uint32_t pitch, uint32_t* format) {
    return direct_owner && eglGetCurrentContext() != EGL_NO_CONTEXT
               ? podish_mesa_copy_draw_linear(imported, width, height, pitch, format, true)
               : -1;
}
int podish_zink_submit_write_linear(void* imported, void* source, uint32_t width, uint32_t height, uint32_t pitch,
                                    uint32_t* format) {
    return direct_owner && eglGetCurrentContext() != EGL_NO_CONTEXT
               ? podish_mesa_copy_write_linear(imported, source, width, height, pitch, format, true)
               : -1;
}
int podish_zink_wait_linear(void* imported) {
    return podish_zink_wait_linear_import(imported);
}

void* podish_mesa_submit_fence(void);
int podish_zink_wait_fence_pipe(void* opaque);
int podish_zink_poll_fence_pipe(void* opaque);
void* podish_zink_submit_fence(void) {
    return direct_owner && eglGetCurrentContext() != EGL_NO_CONTEXT ? podish_mesa_submit_fence() : NULL;
}
int podish_zink_wait_fence(void* opaque) {
    return podish_zink_wait_fence_pipe(opaque);
}

int podish_zink_poll_linear(void* imported) {
    return podish_zink_poll_linear_import(imported);
}
int podish_zink_poll_fence(void* opaque) {
    return podish_zink_poll_fence_pipe(opaque);
}
