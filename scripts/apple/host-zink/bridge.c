#include "podish_host_zink_bridge.h"

#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <pthread.h>
#include <stdlib.h>
#include <string.h>
#include <vulkan/vulkan.h>

struct pipe_resource;
void podish_mesa_zink_set_vk_get_instance_proc_addr(PFN_vkGetInstanceProcAddr get_proc);
void* podish_mesa_zink_export_resource(struct pipe_resource* resource);
struct pipe_resource* podish_mesa_current_texture_resource(uint32_t texture);

struct podish_zink_context {
    EGLContext context;
    EGLSurface surface;
};

static EGLDisplay display;
static EGLConfig config;
static struct podish_zink_context* primary;
/* The injected Vulkan resolver and Mesa EGL display are process-global.
 * Direct EGL and the legacy VirGL worker must not own them simultaneously. */
static pthread_mutex_t lifecycle = PTHREAD_MUTEX_INITIALIZER;
static bool direct_owner;
static PFN_vkGetInstanceProcAddr vk_provider;

/* An ICD resolver lacks loader-owned layer enumeration. Match the existing
 * Apple Venus loader shim: direct ICD use has no enabled layers. */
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

int podish_zink_initialize(void* vk_get_instance_proc_addr) {
    pthread_mutex_lock(&lifecycle);
    if (display != EGL_NO_DISPLAY) {
        int result = direct_owner ? -1 : 0;
        pthread_mutex_unlock(&lifecycle);
        return result;
    }
    EGLDisplay candidate = open_display(vk_get_instance_proc_addr);
    if (candidate == EGL_NO_DISPLAY) {
        pthread_mutex_unlock(&lifecycle);
        return -1;
    }

    const EGLint visual[] = {EGL_SURFACE_TYPE,
                             EGL_PBUFFER_BIT,
                             EGL_RENDERABLE_TYPE,
                             EGL_OPENGL_BIT,
                             EGL_RED_SIZE,
                             8,
                             EGL_GREEN_SIZE,
                             8,
                             EGL_BLUE_SIZE,
                             8,
                             EGL_NONE};
    EGLint count = 0;
    if (!eglBindAPI(EGL_OPENGL_API) || !eglChooseConfig(candidate, visual, &config, 1, &count) || count != 1) {
        eglTerminate(candidate);
        podish_mesa_zink_set_vk_get_instance_proc_addr(NULL);
        vk_provider = NULL;
        pthread_mutex_unlock(&lifecycle);
        return -1;
    }
    display = candidate;
    pthread_mutex_unlock(&lifecycle);
    return 0;
}

void podish_zink_shutdown(void) {
    pthread_mutex_lock(&lifecycle);
    if (display == EGL_NO_DISPLAY || direct_owner) {
        pthread_mutex_unlock(&lifecycle);
        return;
    }
    eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    eglTerminate(display);
    display = EGL_NO_DISPLAY;
    config = NULL;
    primary = NULL;
    podish_mesa_zink_set_vk_get_instance_proc_addr(NULL);
    vk_provider = NULL;
    pthread_mutex_unlock(&lifecycle);
}

void* podish_zink_create_context(bool shared, int major, int minor, bool compatibility) {
    if (display == EGL_NO_DISPLAY || !eglBindAPI(EGL_OPENGL_API))
        return NULL;
    EGLint attributes[] = {EGL_CONTEXT_MAJOR_VERSION,
                           major,
                           EGL_CONTEXT_MINOR_VERSION,
                           minor,
                           EGL_CONTEXT_OPENGL_PROFILE_MASK,
                           compatibility ? EGL_CONTEXT_OPENGL_COMPATIBILITY_PROFILE_BIT
                                         : EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT,
                           EGL_NONE};
    if (major < 3 || (major == 3 && minor < 2))
        attributes[4] = EGL_NONE;

    struct podish_zink_context* context = calloc(1, sizeof(*context));
    if (!context)
        return NULL;
    EGLContext share = shared && primary ? primary->context : EGL_NO_CONTEXT;
    context->context = eglCreateContext(display, config, share, attributes);
    if (context->context != EGL_NO_CONTEXT) {
        EGLint pbuffer[] = {EGL_WIDTH, 1, EGL_HEIGHT, 1, EGL_NONE};
        context->surface = eglCreatePbufferSurface(display, config, pbuffer);
        if (context->surface != EGL_NO_SURFACE) {
            if (!primary)
                primary = context;
            return context;
        }
        eglDestroyContext(display, context->context);
    }
    free(context);
    return NULL;
}

void podish_zink_destroy_context(void* opaque) {
    struct podish_zink_context* context = opaque;
    if (!context)
        return;
    if (primary == context)
        primary = NULL;
    if (eglGetCurrentContext() == context->context)
        eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    eglDestroySurface(display, context->surface);
    eglDestroyContext(display, context->context);
    free(context);
}

int podish_zink_make_current(void* opaque) {
    struct podish_zink_context* context = opaque;
    EGLContext egl_context = context ? context->context : EGL_NO_CONTEXT;
    EGLSurface surface = context ? context->surface : EGL_NO_SURFACE;
    return eglMakeCurrent(display, surface, surface, egl_context) ? 0 : -1;
}

void* podish_zink_get_proc_address(const char* name) {
    return name ? (void*)eglGetProcAddress(name) : NULL;
}

void* podish_zink_get_egl_display(void) {
    return display;
}

void* podish_zink_export_texture(uint32_t texture) {
    return podish_mesa_zink_export_resource(podish_mesa_current_texture_resource(texture));
}

uint64_t podish_mesa_linear_alignment(EGLDisplay display);
void* podish_mesa_import_linear(void* pointer, uint64_t size);
int podish_zink_destroy_linear(void* imported);
int podish_mesa_copy_draw_linear(void* imported, uint32_t width, uint32_t height, uint32_t pitch, uint32_t* format);

uint64_t podish_zink_linear_alignment(void) {
    return direct_owner && display != EGL_NO_DISPLAY ? podish_mesa_linear_alignment(display) : 0;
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
    return podish_mesa_copy_draw_linear(imported, width, height, pitch, format);
}
