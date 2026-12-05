#include <EGL/egl.h>
#include <EGL/eglext.h>
// clang-format off
#include <GLES3/gl3.h>
#include <GLES2/gl2ext.h>
// clang-format on
#include "podish_webgpu_buffer.h"
#include <hardware/gralloc.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <system/window.h>

extern gralloc_module_t HAL_MODULE_INFO_SYM;

enum { width = 96, height = 64 };

struct upload {
    EGLDisplay display;
    EGLContext context;
    EGLImageKHR image;
    EGLSyncKHR fence;
    GLuint texture;
};

static void* upload_bitmap(void* argument) {
    struct upload* upload = argument;
    if (!eglMakeCurrent(upload->display, EGL_NO_SURFACE, EGL_NO_SURFACE, upload->context))
        return NULL;
    PFNGLEGLIMAGETARGETTEXTURE2DOESPROC target =
        (PFNGLEGLIMAGETARGETTEXTURE2DOESPROC)eglGetProcAddress("glEGLImageTargetTexture2DOES");
    PFNEGLCREATESYNCKHRPROC create_fence = (PFNEGLCREATESYNCKHRPROC)eglGetProcAddress("eglCreateSyncKHR");
    if (!target || !create_fence)
        return NULL;
    glGenTextures(1, &upload->texture);
    glBindTexture(GL_TEXTURE_2D, upload->texture);
    target(GL_TEXTURE_2D, upload->image);
    uint32_t pixels[width * height];
    for (int i = 0; i < width * height; i++)
        pixels[i] = 0xff28d010;
    glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    GLenum gl_error = glGetError();
    if (gl_error != GL_NO_ERROR) {
        fprintf(stderr, "Bitmap upload GL error %#x\n", gl_error);
        return NULL;
    }
    upload->fence = create_fence(upload->display, EGL_SYNC_FENCE_KHR, NULL);
    if (upload->fence == EGL_NO_SYNC_KHR)
        fprintf(stderr, "Cannot create EGL upload fence %#x\n", eglGetError());
    eglMakeCurrent(upload->display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    return NULL;
}

int main(void) {
    alloc_device_t* allocator;
    struct ANativeWindowBuffer buffer = {
        .common = {.magic = ANDROID_NATIVE_BUFFER_MAGIC, .version = sizeof(buffer)},
        .width = width,
        .height = height,
        .format = HAL_PIXEL_FORMAT_RGBA_8888,
    };
    if (gralloc_open(&HAL_MODULE_INFO_SYM.common, &allocator) != 0 ||
        allocator->alloc(allocator, width, height, buffer.format, GRALLOC_USAGE_HW_TEXTURE, &buffer.handle,
                         &buffer.stride) != 0)
        return 1;

    struct upload upload = {.display = eglGetDisplay(EGL_DEFAULT_DISPLAY)};
    const EGLint context_attrs[] = {EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE};
    if (!eglInitialize(upload.display, NULL, NULL))
        return 2;
    upload.context = eglCreateContext(upload.display, NULL, EGL_NO_CONTEXT, context_attrs);

    PFNEGLCREATEIMAGEKHRPROC create_image = (PFNEGLCREATEIMAGEKHRPROC)eglGetProcAddress("eglCreateImageKHR");
    PFNEGLDESTROYIMAGEKHRPROC destroy_image = (PFNEGLDESTROYIMAGEKHRPROC)eglGetProcAddress("eglDestroyImageKHR");
    PFNEGLCLIENTWAITSYNCKHRPROC wait_fence = (PFNEGLCLIENTWAITSYNCKHRPROC)eglGetProcAddress("eglClientWaitSyncKHR");
    PFNEGLDESTROYSYNCKHRPROC destroy_fence = (PFNEGLDESTROYSYNCKHRPROC)eglGetProcAddress("eglDestroySyncKHR");
    if (upload.context == EGL_NO_CONTEXT || !create_image || !destroy_image || !wait_fence || !destroy_fence)
        return 3;
    const EGLint image_attrs[] = {EGL_IMAGE_PRESERVED_KHR, EGL_TRUE, EGL_NONE};
    upload.image = create_image(upload.display, EGL_NO_CONTEXT, EGL_NATIVE_BUFFER_ANDROID, &buffer, image_attrs);
    pthread_t worker;
    if (upload.image == EGL_NO_IMAGE_KHR || pthread_create(&worker, NULL, upload_bitmap, &upload) != 0)
        return 4;
    if (pthread_join(worker, NULL) != 0 || upload.fence == EGL_NO_SYNC_KHR ||
        wait_fence(upload.display, upload.fence, 0, 2000000000) != EGL_CONDITION_SATISFIED_KHR ||
        !destroy_fence(upload.display, upload.fence))
        return 5;

    struct podish_webgpu_buffer_request present = {
        .abi = PODISH_WEBGPU_BUFFER_ABI,
        .op = PODISH_WEBGPU_BUFFER_PRESENT,
    };
    if (ioctl(buffer.handle->data[PODISH_WEBGPU_BUFFER_FD], PODISH_WEBGPU_BUFFER_IOCTL, &present) < 0)
        return 6;
    puts("Android EGLImage bitmap uploaded and fenced across threads on WebGPU");
    destroy_image(upload.display, upload.image);
    eglDestroyContext(upload.display, upload.context);
    eglTerminate(upload.display);
    allocator->free(allocator, buffer.handle);
    gralloc_close(allocator);
    return 0;
}
