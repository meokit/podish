/* API 33 Bionic smoke using the Android producer hooks and real Podish ioctls. */
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <GLES3/gl3.h>
#include <errno.h>
#include <hardware/gralloc.h>
#include <poll.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>
#include <sys/ioctl.h>
#include <system/window.h>
#include <unistd.h>

#include "podish_webgpu_buffer.h"

extern gralloc_module_t HAL_MODULE_INFO_SYM;

enum { Width = 96, Height = 64 };
static struct ANativeWindowBuffer buffers[2];
static unsigned next_buffer;
static unsigned submitted;
static struct ANativeWindowBuffer* acquired;
static int retire[2] = {-1, -1};

static bool wait_fence(int fd) {
    struct pollfd p = {.fd = fd, .events = POLLIN};
    return fd >= 0 && poll(&p, 1, 3000) == 1 && (p.revents & POLLIN) && !(p.revents & (POLLERR | POLLNVAL));
}

static void noop_ref(struct android_native_base_t* object) {
    (void)object;
}

static int query(const struct ANativeWindow* window, int name, int* value) {
    (void)window;
    if (name == NATIVE_WINDOW_WIDTH)
        *value = Width;
    else if (name == NATIVE_WINDOW_HEIGHT)
        *value = Height;
    else
        return -EINVAL;
    return 0;
}

static int perform(struct ANativeWindow* window, int op, ...) {
    (void)window;
    return op == NATIVE_WINDOW_SET_USAGE ? 0 : -EINVAL;
}

static int set_interval(struct ANativeWindow* window, int interval) {
    (void)window;
    return interval < 0 ? -EINVAL : 0;
}

static int dequeue(struct ANativeWindow* window, struct ANativeWindowBuffer** buffer, int* fence) {
    (void)window;
    if (acquired)
        return -EBUSY;
    unsigned slot = next_buffer++ % 2;
    acquired = &buffers[slot];
    *buffer = acquired;
    *fence = retire[slot];
    retire[slot] = -1;
    return 0;
}

static int cancel(struct ANativeWindow* window, struct ANativeWindowBuffer* buffer, int fence) {
    (void)window;
    if (buffer != acquired || fence != -1)
        return -EINVAL;
    acquired = NULL;
    return 0;
}

static int queue(struct ANativeWindow* window, struct ANativeWindowBuffer* buffer, int fence) {
    if (fence < 0 || !wait_fence(fence))
        return -EIO;
    close(fence);
    int result = cancel(window, buffer, -1);
    if (result < 0)
        return result;
    unsigned slot = (unsigned)(buffer - buffers);
    struct podish_webgpu_buffer_request request = {.abi = PODISH_WEBGPU_BUFFER_ABI,
                                                   .op = PODISH_WEBGPU_BUFFER_PRESENT_ASYNC};
    if (ioctl(buffer->handle->data[PODISH_WEBGPU_BUFFER_FD], PODISH_WEBGPU_BUFFER_IOCTL, &request) < 0) {
        perror("Present buffer");
        return -errno;
    }
    retire[slot] = (int)request.buffer;
    if (retire[slot] < 0)
        return -EIO;
    ++submitted;
    return 0;
}

static GLuint shader(GLenum type, const char* source) {
    const GLuint shader = glCreateShader(type);
    glShaderSource(shader, 1, &source, NULL);
    glCompileShader(shader);
    GLint status = GL_FALSE;
    glGetShaderiv(shader, GL_COMPILE_STATUS, &status);
    if (status != GL_TRUE) {
        char log[512] = {0};
        glGetShaderInfoLog(shader, sizeof(log), NULL, log);
        fprintf(stderr, "Shader compile failed: %s\n", log);
        return 0;
    }
    return shader;
}

int main(void) {
    alloc_device_t* gralloc;
    if (gralloc_open(&HAL_MODULE_INFO_SYM.common, &gralloc) != 0)
        return 1;
    for (unsigned i = 0; i < 2; ++i) {
        struct ANativeWindowBuffer* buffer = &buffers[i];
        buffer->common.magic = ANDROID_NATIVE_BUFFER_MAGIC;
        buffer->common.version = sizeof(*buffer);
        buffer->width = Width;
        buffer->height = Height;
        buffer->format = HAL_PIXEL_FORMAT_RGBA_8888;
        if (gralloc->alloc(gralloc, Width, Height, buffer->format, GRALLOC_USAGE_HW_RENDER | GRALLOC_USAGE_HW_TEXTURE,
                           &buffer->handle, &buffer->stride) != 0) {
            fputs("Could not allocate WebGPU gralloc buffers\n", stderr);
            return 1;
        }
    }

    struct ANativeWindow window = {
        .common = {.magic = ANDROID_NATIVE_WINDOW_MAGIC,
                   .version = sizeof(window),
                   .incRef = noop_ref,
                   .decRef = noop_ref},
        .query = query,
        .perform = perform,
        .setSwapInterval = set_interval,
        .dequeueBuffer = dequeue,
        .queueBuffer = queue,
        .cancelBuffer = cancel,
    };
    const EGLDisplay display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    EGLint configs;
    EGLConfig config;
    const EGLint config_attrs[] = {EGL_SURFACE_TYPE, EGL_WINDOW_BIT, EGL_RENDERABLE_TYPE, 0x40, EGL_NONE};
    const EGLint attribs[] = {EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE};
    if (display == EGL_NO_DISPLAY || !eglInitialize(display, NULL, NULL) ||
        !eglChooseConfig(display, config_attrs, &config, 1, &configs) || configs != 1) {
        fprintf(stderr, "Initialize/choose config: 0x%x\n", eglGetError());
        return 1;
    }
    const EGLContext context = eglCreateContext(display, config, EGL_NO_CONTEXT, attribs);
    const EGLSurface surface = eglCreateWindowSurface(display, config, &window, NULL);
    if (context == EGL_NO_CONTEXT || surface == EGL_NO_SURFACE || !eglMakeCurrent(display, surface, surface, context)) {
        fprintf(stderr, "Create EGL window context: 0x%x\n", eglGetError());
        return 1;
    }

    const char* extensions = eglQueryString(display, EGL_EXTENSIONS);
    PFNEGLCREATESYNCKHRPROC create_sync = (PFNEGLCREATESYNCKHRPROC)eglGetProcAddress("eglCreateSyncKHR");
    PFNEGLDESTROYSYNCKHRPROC destroy_sync = (PFNEGLDESTROYSYNCKHRPROC)eglGetProcAddress("eglDestroySyncKHR");
    PFNEGLDUPNATIVEFENCEFDANDROIDPROC dup_sync =
        (PFNEGLDUPNATIVEFENCEFDANDROIDPROC)eglGetProcAddress("eglDupNativeFenceFDANDROID");
    if (!extensions || !strstr(extensions, "EGL_ANDROID_native_fence_sync") || !create_sync || !destroy_sync ||
        !dup_sync) {
        fputs("FAIL: negotiated native fence EGL extension missing\n", stderr);
        return 1;
    }

    const GLuint vertex = shader(
        GL_VERTEX_SHADER, "#version 300 es\nvoid main(){vec2 p[3]=vec2[3](vec2(-1.,-1.),vec2(1.,-1.),vec2(0.,1.));"
                          "gl_Position=vec4(p[gl_VertexID],0.,1.);}");
    const GLuint fragment =
        shader(GL_FRAGMENT_SHADER,
               "#version 300 es\nprecision mediump float; out vec4 pixel; void main(){pixel=vec4(1.,0.,0.,1.);}");
    if (!vertex || !fragment)
        return 1;
    const GLuint program = glCreateProgram();
    glAttachShader(program, vertex);
    glAttachShader(program, fragment);
    glLinkProgram(program);
    GLint linked = GL_FALSE;
    glGetProgramiv(program, GL_LINK_STATUS, &linked);
    if (linked != GL_TRUE)
        return 1;
    glUseProgram(program);

    for (unsigned frame = 0; frame < 4; ++frame) {
        glViewport(0, 0, Width, Height);
        glClearColor(0.f, frame == 0 ? 1.f : 0.f, 1.f, 1.f);
        glClear(GL_COLOR_BUFFER_BIT);
        glDrawArrays(GL_TRIANGLES, 0, 3);
        EGLSyncKHR sync = create_sync(display, EGL_SYNC_NATIVE_FENCE_ANDROID, NULL);
        int queue_fence = sync ? dup_sync(display, sync) : -1;
        if (queue_fence < 0 || !destroy_sync(display, sync) || !wait_fence(queue_fence)) {
            fputs("FAIL: actual EGL native fence\n", stderr);
            return 1;
        }
        close(queue_fence);
        const GLenum error = glGetError();
        if (error != GL_NO_ERROR || !eglSwapBuffers(display, surface)) {
            fprintf(stderr, "Draw/swap failed: GL 0x%x EGL 0x%x\n", error, eglGetError());
            return 1;
        }
    }

    if (!eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT) ||
        !eglDestroySurface(display, surface) || !eglDestroyContext(display, context) || !eglTerminate(display))
        return 1;
    for (unsigned i = 0; i < 2; ++i) {
        if (retire[i] >= 0) {
            if (!wait_fence(retire[i]))
                return 1;
            close(retire[i]);
        }
        gralloc->free(gralloc, buffers[i].handle);
    }
    gralloc_close(gralloc);
    printf("PASS: Android GLES3 EGL window submitted %u asynchronous GPU-only frames\n", submitted);
    return submitted == 4 ? 0 : 1;
}
