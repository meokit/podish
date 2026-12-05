#include <EGL/egl.h>
#include <EGL/eglext.h>
// clang-format off
#include <GLES3/gl3.h>
#include <GLES2/gl2ext.h>
// clang-format on
#include "podish_webgpu_buffer.h"
#include <hardware/gralloc.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <system/window.h>

extern gralloc_module_t HAL_MODULE_INFO_SYM;

enum { width = 96, band_height = 32, mask_width = 3 };

static GLuint shader(GLenum type, const char* src) {
    GLuint id = glCreateShader(type);
    glShaderSource(id, 1, &src, NULL);
    glCompileShader(id);
    GLint success = 0;
    glGetShaderiv(id, GL_COMPILE_STATUS, &success);
    if (!success) {
        char log[512] = {0};
        glGetShaderInfoLog(id, sizeof(log), NULL, log);
        fprintf(stderr, "Glyph shader failed: %s\n", log);
        return 0;
    }
    return id;
}

static int draw(EGLDisplay display, EGLImageKHR image, int version) {
    const EGLint attrs[] = {EGL_CONTEXT_CLIENT_VERSION, version, EGL_NONE};
    EGLContext context = eglCreateContext(display, NULL, EGL_NO_CONTEXT, attrs);
    if (context == EGL_NO_CONTEXT || !eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, context))
        return 1;
    PFNGLEGLIMAGETARGETTEXTURE2DOESPROC bind_image =
        (PFNGLEGLIMAGETARGETTEXTURE2DOESPROC)eglGetProcAddress("glEGLImageTargetTexture2DOES");
    GLuint target;
    glGenTextures(1, &target);
    glBindTexture(GL_TEXTURE_2D, target);
    bind_image(GL_TEXTURE_2D, image);
    GLuint framebuffer;
    glGenFramebuffers(1, &framebuffer);
    glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, target, 0);
    if (glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE)
        return 2;

    const char* vs = "attribute vec2 position; varying vec2 uv; void main() {"
                     "uv = (position + 1.0) * 0.5; gl_Position = vec4(position, 0.0, 1.0); }";
    const char* fs = "precision mediump float; varying vec2 uv; uniform sampler2D glyph;"
                     "void main() { float coverage = texture2D(glyph, uv).a;"
                     "gl_FragColor = vec4(coverage,coverage,coverage,1.0); }";
    GLuint v = shader(GL_VERTEX_SHADER, vs), f = shader(GL_FRAGMENT_SHADER, fs);
    if (!v || !f)
        return 3;
    GLuint program = glCreateProgram();
    glAttachShader(program, v);
    glAttachShader(program, f);
    glBindAttribLocation(program, 0, "position");
    glLinkProgram(program);
    GLint linked = 0;
    glGetProgramiv(program, GL_LINK_STATUS, &linked);
    if (!linked)
        return 4;
    glUseProgram(program);

    const GLfloat vertices[] = {-1, -1, 3, -1, -1, 3};
    GLuint vbo;
    glGenBuffers(1, &vbo);
    glBindBuffer(GL_ARRAY_BUFFER, vbo);
    glBufferData(GL_ARRAY_BUFFER, sizeof(vertices), vertices, GL_STATIC_DRAW);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, 0);
    glEnableVertexAttribArray(0);

    GLuint glyph;
    glGenTextures(1, &glyph);
    glBindTexture(GL_TEXTURE_2D, glyph);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
    const GLenum format = version == 2 ? GL_ALPHA : GL_RED;
    if (version == 3) {
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_SWIZZLE_A, GL_RED);
        glTexStorage2D(GL_TEXTURE_2D, 1, GL_R8, mask_width, 1);
    } else {
        glTexImage2D(GL_TEXTURE_2D, 0, GL_ALPHA, mask_width, 1, 0, format, GL_UNSIGNED_BYTE, NULL);
    }
    const GLubyte mask[mask_width] = {0, 128, 255};
    glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, mask_width, 1, format, GL_UNSIGNED_BYTE, mask);
    glViewport(0, (version - 2) * band_height, width, band_height);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    if (version == 3) {
        // Changing the swizzle must also invalidate an existing sampler binding.
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_SWIZZLE_A, GL_ZERO);
        glViewport(0, 2 * band_height - 8, width, 8);
        glDrawArrays(GL_TRIANGLES, 0, 3);
    }
    glFinish();
    GLenum error = glGetError();
    printf("GLES%d glyph alpha status %#x\n", version, error);
    eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    eglDestroyContext(display, context);
    return error != GL_NO_ERROR;
}

int main(void) {
    alloc_device_t* allocator;
    struct ANativeWindowBuffer buffer = {
        .common = {.magic = ANDROID_NATIVE_BUFFER_MAGIC, .version = sizeof(buffer)},
        .width = width,
        .height = 2 * band_height,
        .format = HAL_PIXEL_FORMAT_RGBA_8888,
    };
    if (gralloc_open(&HAL_MODULE_INFO_SYM.common, &allocator) != 0 ||
        allocator->alloc(allocator, buffer.width, buffer.height, buffer.format,
                         GRALLOC_USAGE_HW_TEXTURE | GRALLOC_USAGE_HW_RENDER, &buffer.handle, &buffer.stride) != 0)
        return 1;
    EGLDisplay display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    if (!eglInitialize(display, NULL, NULL))
        return 2;
    PFNEGLCREATEIMAGEKHRPROC create_image = (PFNEGLCREATEIMAGEKHRPROC)eglGetProcAddress("eglCreateImageKHR");
    const EGLint attrs[] = {EGL_IMAGE_PRESERVED_KHR, EGL_TRUE, EGL_NONE};
    EGLImageKHR image = create_image(display, EGL_NO_CONTEXT, EGL_NATIVE_BUFFER_ANDROID, &buffer, attrs);
    if (image == EGL_NO_IMAGE_KHR)
        return 3;
    if (draw(display, image, 2) || draw(display, image, 3))
        return 4;
    struct podish_webgpu_buffer_request present = {.abi = PODISH_WEBGPU_BUFFER_ABI, .op = PODISH_WEBGPU_BUFFER_PRESENT};
    if (ioctl(buffer.handle->data[PODISH_WEBGPU_BUFFER_FD], PODISH_WEBGPU_BUFFER_IOCTL, &present) < 0)
        return 5;
    puts("Android GLES2 and GLES3 glyph alpha bands presented");
    return 0;
}
