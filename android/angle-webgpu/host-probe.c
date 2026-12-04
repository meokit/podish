#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <EGL/eglext_angle.h>
#include <GLES3/gl3.h>

#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

struct probe_context {
    EGLContext handle;
    GLint color;
};

static EGLDisplay display;
static struct probe_context contexts[2];

static GLuint compile_shader(GLenum type, const char* source) {
    GLuint shader = glCreateShader(type);
    glShaderSource(shader, 1, &source, NULL);
    glCompileShader(shader);
    GLint compiled;
    glGetShaderiv(shader, GL_COMPILE_STATUS, &compiled);
    if (compiled)
        return shader;

    char log[1024];
    glGetShaderInfoLog(shader, sizeof(log), NULL, log);
    fprintf(stderr, "GLES shader compile failed: %s\n", log);
    glDeleteShader(shader);
    return 0;
}

static GLfloat channel(uint32_t rgba, unsigned shift) {
    return (GLfloat)((rgba >> shift) & 255) / 255.f;
}

static bool create_scene(struct probe_context* probe, int es_major) {
    GLuint texture, framebuffer;
    glGenTextures(1, &texture);
    glBindTexture(GL_TEXTURE_2D, texture);
    if (es_major == 3)
        glTexStorage2D(GL_TEXTURE_2D, 1, GL_RGBA8, 16, 16);
    else
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 16, 16, 0, GL_RGBA, GL_UNSIGNED_BYTE, NULL);
    glGenFramebuffers(1, &framebuffer);
    glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);
    if (glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE) {
        fprintf(stderr, "GLES offscreen framebuffer incomplete\n");
        return false;
    }

    const char* vertex = "attribute vec2 xy; void main() { gl_Position = vec4(xy, 0., 1.); }";
    const char* fragment = "precision mediump float; uniform vec4 color; void main() { gl_FragColor = color; }";
    if (es_major == 3) {
        vertex = "#version 300 es\nin vec2 xy; void main() { gl_Position = vec4(xy, 0., 1.); }";
        fragment = "#version 300 es\nprecision mediump float; uniform vec4 color; out vec4 pixel;"
                   "void main() { pixel = color; }";
    }
    GLuint vs = compile_shader(GL_VERTEX_SHADER, vertex);
    GLuint fs = compile_shader(GL_FRAGMENT_SHADER, fragment);
    if (!vs || !fs)
        return false;

    GLuint program = glCreateProgram();
    glAttachShader(program, vs);
    glAttachShader(program, fs);
    glBindAttribLocation(program, 0, "xy");
    glLinkProgram(program);
    GLint linked;
    glGetProgramiv(program, GL_LINK_STATUS, &linked);
    if (!linked) {
        char log[1024];
        glGetProgramInfoLog(program, sizeof(log), NULL, log);
        fprintf(stderr, "GLES program link failed: %s\n", log);
        return false;
    }

    GLfloat vertices[] = {-1.f, -1.f, 1.f, -1.f, 0.f, 1.f};
    GLuint buffer;
    glGenBuffers(1, &buffer);
    glBindBuffer(GL_ARRAY_BUFFER, buffer);
    glBufferData(GL_ARRAY_BUFFER, sizeof(vertices), vertices, GL_STATIC_DRAW);
    glUseProgram(program);
    probe->color = glGetUniformLocation(program, "color");
    if (es_major == 3) {
        GLuint vao;
        glGenVertexArrays(1, &vao);
        glBindVertexArray(vao);
    }
    glEnableVertexAttribArray(0);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, 0);
    glViewport(0, 0, 16, 16);
    return glGetError() == GL_NO_ERROR;
}

static bool draw_triangle(const struct probe_context* probe, int es_major, uint32_t foreground, uint32_t background,
                          uint8_t pixels[8]) {
    glUniform4f(probe->color, channel(foreground, 0), channel(foreground, 8), channel(foreground, 16),
                channel(foreground, 24));
    glClearColor(channel(background, 0), channel(background, 8), channel(background, 16), channel(background, 24));
    glClear(GL_COLOR_BUFFER_BIT);
    if (es_major == 3)
        glDrawArraysInstanced(GL_TRIANGLES, 0, 3, 1);
    else
        glDrawArrays(GL_TRIANGLES, 0, 3);

    memset(pixels, 0, 8);
    glReadPixels(8, 8, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    glReadPixels(0, 15, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels + 4);
    GLenum error = glGetError();
    printf("GLES%d center=%u,%u,%u,%u corner=%u,%u,%u,%u gl_error=0x%x\n", es_major, pixels[0], pixels[1], pixels[2],
           pixels[3], pixels[4], pixels[5], pixels[6], pixels[7], error);
    return error == GL_NO_ERROR;
}

static bool create_display(void) {
    const EGLAttrib attributes[] = {EGL_PLATFORM_ANGLE_TYPE_ANGLE, EGL_PLATFORM_ANGLE_TYPE_WEBGPU_ANGLE, EGL_NONE};
    EGLDisplay candidate = eglGetPlatformDisplay(EGL_PLATFORM_ANGLE_ANGLE, NULL, attributes);
    if (candidate == EGL_NO_DISPLAY || !eglInitialize(candidate, NULL, NULL)) {
        fprintf(stderr, "ANGLE WebGPU display initialization failed: 0x%x\n", eglGetError());
        return false;
    }
    display = candidate;
    return true;
}

static bool create_context(struct probe_context* probe, int es_major) {
    const EGLint config_attributes[] = {
        EGL_SURFACE_TYPE,
        EGL_PBUFFER_BIT,
        EGL_RENDERABLE_TYPE,
        es_major == 3 ? EGL_OPENGL_ES3_BIT : EGL_OPENGL_ES2_BIT,
        EGL_RED_SIZE,
        8,
        EGL_GREEN_SIZE,
        8,
        EGL_BLUE_SIZE,
        8,
        EGL_ALPHA_SIZE,
        8,
        EGL_NONE,
    };
    const EGLint context_attributes[] = {EGL_CONTEXT_CLIENT_VERSION, es_major,
                                         EGL_CONTEXT_OPENGL_BACKWARDS_COMPATIBLE_ANGLE, EGL_FALSE, EGL_NONE};
    EGLConfig config;
    EGLint configs;
    EGLContext context = EGL_NO_CONTEXT;
    if (eglBindAPI(EGL_OPENGL_ES_API) && eglChooseConfig(display, config_attributes, &config, 1, &configs) &&
        configs == 1)
        context = eglCreateContext(display, config, EGL_NO_CONTEXT, context_attributes);
    if (context == EGL_NO_CONTEXT || !eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, context)) {
        fprintf(stderr, "ANGLE WebGPU GLES%d surfaceless context setup failed: 0x%x\n", es_major, eglGetError());
        if (context != EGL_NO_CONTEXT)
            eglDestroyContext(display, context);
        return false;
    }

    const char* renderer = (const char*)glGetString(GL_RENDERER);
    const char* version = (const char*)glGetString(GL_VERSION);
    printf("GL_RENDERER=%s\nGL_VERSION=%s\n", renderer ? renderer : "(unavailable)",
           version ? version : "(unavailable)");
    const char* prefix = es_major == 3 ? "OpenGL ES 3.0" : "OpenGL ES 2.0";
    if (renderer && strstr(renderer, "WebGPU") && version && !strncmp(version, prefix, strlen(prefix)) &&
        create_scene(probe, es_major)) {
        probe->handle = context;
        return true;
    }
    eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    eglDestroyContext(display, context);
    return false;
}

int podish_angle_webgpu_draw(int es_major, uint32_t foreground, uint32_t background, uint8_t pixels[8]) {
    if (es_major != 2 && es_major != 3)
        return 1;
    if (display == EGL_NO_DISPLAY && !create_display())
        return 1;

    struct probe_context* probe = &contexts[es_major - 2];
    if (probe->handle == EGL_NO_CONTEXT ? !create_context(probe, es_major)
                                        : !eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, probe->handle))
        return 2;
    return draw_triangle(probe, es_major, foreground, background, pixels) ? 0 : 2;
}

int main(void) {
    uint8_t pixels[8];
    static const uint8_t first[] = {255, 0, 0, 255, 0, 0, 255, 255};
    static const uint8_t second[] = {12, 168, 64, 255, 219, 32, 112, 255};
    int result = 0;
    for (int version = 2; version <= 3 && result == 0; ++version) {
        if (podish_angle_webgpu_draw(version, 0xff0000ff, 0xffff0000, pixels) || memcmp(pixels, first, sizeof(first)) ||
            podish_angle_webgpu_draw(version, 0xff40a80c, 0xff7020db, pixels) || memcmp(pixels, second, sizeof(second)))
            result = 1;
    }
    if (display != EGL_NO_DISPLAY) {
        eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
        for (size_t i = 0; i < sizeof(contexts) / sizeof(contexts[0]); ++i) {
            if (contexts[i].handle != EGL_NO_CONTEXT)
                eglDestroyContext(display, contexts[i].handle);
            contexts[i].handle = EGL_NO_CONTEXT;
        }
        eglTerminate(display);
        display = EGL_NO_DISPLAY;
    }
    return result;
}
