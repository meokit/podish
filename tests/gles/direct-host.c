/* Shared native Host ANGLE / Host Zink generated GLES smoke.
 * Readback is a diagnostic assertion, not a presentation path. */
#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define CHECK(condition)                                                                                               \
    do {                                                                                                               \
        if (!(condition)) {                                                                                            \
            fprintf(stderr, "%s:%d: %s (EGL 0x%x, GL 0x%x)\n", __FILE__, __LINE__, #condition, eglGetError(),          \
                    glGetError());                                                                                     \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)

static GLuint shader(GLenum type, const char* src) {
    GLuint id = glCreateShader(type);
    glShaderSource(id, 1, &src, NULL);
    glCompileShader(id);
    GLint ok = 0;
    glGetShaderiv(id, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        char log[1024];
        glGetShaderInfoLog(id, sizeof(log), NULL, log);
        fprintf(stderr, "shader: %s\n", log);
        return 0;
    }
    return id;
}

int main(void) {
    void* gles = dlopen("libGLESv2.so.2", RTLD_NOW);
    CHECK(gles && dlsym(gles, "glCreateShader") == (void*)glCreateShader);
    CHECK(eglGetProcAddress("glCreateShader") == (__eglMustCastToProperFunctionPointerType)glCreateShader);
    EGLDisplay d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(d != EGL_NO_DISPLAY && eglInitialize(d, NULL, NULL));
    EGLConfig cfg;
    EGLint n, renderable;
    const EGLint config[] = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_NONE};
    CHECK(eglChooseConfig(d, config, &cfg, 1, &n) && n == 1);
    CHECK(eglGetConfigAttrib(d, cfg, EGL_RENDERABLE_TYPE, &renderable));
    if (getenv("PODISH_EXPECT_PBUFFER_ONLY")) {
        EGLint bits, conformant;
        CHECK(eglGetConfigAttrib(d, cfg, EGL_SURFACE_TYPE, &bits) && bits == EGL_PBUFFER_BIT);
        CHECK(eglGetConfigAttrib(d, cfg, EGL_CONFORMANT, &conformant) && conformant == 0);
        CHECK(eglCreateWindowSurface(d, cfg, 0, NULL) == EGL_NO_SURFACE && eglGetError() == EGL_BAD_MATCH);
    }
    if (getenv("PODISH_EXPECT_ES2_ONLY")) {
        CHECK(renderable == EGL_OPENGL_ES2_BIT);
        const EGLint es3[] = {EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE};
        CHECK(eglCreateContext(d, cfg, EGL_NO_CONTEXT, es3) == EGL_NO_CONTEXT && eglGetError() == EGL_BAD_MATCH);
    }
    const EGLint es2[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
    const EGLint size[] = {EGL_WIDTH, 16, EGL_HEIGHT, 16, EGL_NONE};
    EGLContext c = eglCreateContext(d, cfg, EGL_NO_CONTEXT, es2);
    EGLSurface s = eglCreatePbufferSurface(d, cfg, size);
    CHECK(c != EGL_NO_CONTEXT && s != EGL_NO_SURFACE && eglMakeCurrent(d, s, s, c));
    GLenum initial_error = glGetError();
    if (initial_error != GL_NO_ERROR)
        fprintf(stderr, "Initial GL context error: 0x%x\n", initial_error);
    CHECK(initial_error == GL_NO_ERROR);
    const char* renderer = (const char*)glGetString(GL_RENDERER);
    const char* version = (const char*)glGetString(GL_VERSION);
    CHECK(renderer && version && renderer == (const char*)glGetString(GL_RENDERER));
    const char* expected = getenv("PODISH_EXPECT_RENDERER");
    CHECK(!expected || strstr(renderer, expected));
    printf("Renderer: %s; version: %s; EGL renderable: 0x%x\n", renderer, version, renderable);
    CHECK(strstr(version, "OpenGL ES 2.0"));
    CHECK(glGetString(0xffffffff) == NULL && glGetError() == GL_INVALID_ENUM);
    CHECK(glGetError() == GL_NO_ERROR);
    GLuint vs = shader(GL_VERTEX_SHADER, "attribute vec2 xy; void main(){gl_Position=vec4(xy,0.,1.);}");
    GLuint fs = shader(GL_FRAGMENT_SHADER, "precision mediump float; void main(){gl_FragColor=vec4(1.,0.,0.,1.);}");
    CHECK(vs && fs);
    GLuint program = glCreateProgram();
    glAttachShader(program, vs);
    glAttachShader(program, fs);
    glBindAttribLocation(program, 0, "xy");
    glLinkProgram(program);
    GLint linked = 0;
    glGetProgramiv(program, GL_LINK_STATUS, &linked);
    CHECK(linked);
    GLuint vbo;
    static const GLfloat triangle[] = {-1, -1, 3, -1, -1, 3};
    glGenBuffers(1, &vbo);
    glBindBuffer(GL_ARRAY_BUFFER, vbo);
    glBufferData(GL_ARRAY_BUFFER, sizeof(triangle), triangle, GL_STATIC_DRAW);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, 0);
    glEnableVertexAttribArray(0);
    glUseProgram(program);
    glViewport(0, 0, 16, 16);
    glClearColor(0, 0, 1, 1);
    glClear(GL_COLOR_BUFFER_BIT);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    const char* repeat = getenv("PODISH_TEST_DRAW_COUNT");
    if (repeat) {
        const int iterations = atoi(repeat);
        CHECK(iterations > 0 && iterations <= 1000000);
        struct timespec start, stop;
        glFinish(); // warm pipeline and exclude initial compilation
        CHECK(clock_gettime(CLOCK_MONOTONIC, &start) == 0);
        for (int i = 0; i < iterations; ++i)
            glDrawArrays(GL_TRIANGLES, 0, 3);
        glFinish();
        CHECK(clock_gettime(CLOCK_MONOTONIC, &stop) == 0);
        double elapsed_ms = (stop.tv_sec - start.tv_sec) * 1000.0 + (stop.tv_nsec - start.tv_nsec) / 1000000.0;
        printf("%d completed draws: %.3f ms\n", iterations, elapsed_ms);
    }
    GLubyte pixel[4] = {0};
    glReadPixels(8, 8, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    CHECK(glGetError() == GL_NO_ERROR && pixel[0] == 255 && pixel[1] == 0 && pixel[2] == 0);
    CHECK(eglSwapBuffers(d, s));
    EGLContext shared = eglCreateContext(d, cfg, c, es2);
    CHECK(shared != EGL_NO_CONTEXT && eglMakeCurrent(d, s, s, shared));
    CHECK(glIsBuffer(vbo) && glIsProgram(program) && glGetError() == GL_NO_ERROR);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroyContext(d, shared) && eglDestroyContext(d, c) && eglDestroySurface(d, s) && eglTerminate(d));
    dlclose(gles);
    puts("PASS: shared direct host GLES loader, draw, error and share-group");
    return 0;
}
