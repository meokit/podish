/* Shared native Host ANGLE / Host Zink generated GLES smoke.
 * Readback is a diagnostic assertion, not a presentation path. */
#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#if defined(__aarch64__)
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdbool.h>
#include <stdint.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <unistd.h>
#endif

#define CHECK(condition)                                                                                               \
    do {                                                                                                               \
        if (!(condition)) {                                                                                            \
            fprintf(stderr, "%s:%d: %s (EGL 0x%x, GL 0x%x)\n", __FILE__, __LINE__, #condition, eglGetError(),          \
                    glGetError());                                                                                     \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)

#if defined(__aarch64__)
#ifndef MAP_FIXED_NOREPLACE
#define MAP_FIXED_NOREPLACE 0x100000
#endif
static struct wide_page {
    uint64_t frame[12];
    GLint renderable, surfaces, conformant, presentation;
    char text[1024];
    const char* strings[2];
    GLint lengths[2];
    GLfloat triangle[6];
    GLushort indices[3];
    GLuint buffer;
    GLint query;
    void* pointer;
    GLubyte pixel[4];
}* wide;
struct thread_probe {
    EGLDisplay display;
    EGLContext context;
    EGLSurface surface;
    GLuint vbo, program;
    bool ok;
};

static void* share_thread(void* opaque) {
    struct thread_probe* probe = opaque;
    if (!eglMakeCurrent(probe->display, probe->surface, probe->surface, probe->context))
        return NULL;
    GLubyte pixel[4] = {0};
    glClearColor(0, 1, 0, 1);
    glClear(GL_COLOR_BUFFER_BIT);
    glReadPixels(8, 8, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    probe->ok = glIsBuffer(probe->vbo) && glIsProgram(probe->program) && pixel[1] == 255 &&
                glGetError() == GL_NO_ERROR && eglReleaseThread();
    return NULL;
}
#endif

static GLuint shader(GLenum type, const char* src) {
    GLuint id = glCreateShader(type);
#if defined(__aarch64__)
    // Actual AAPCS64 nested pointer and length arrays above 4 GiB.
    size_t length = strlen(src);
    if (length >= sizeof(wide->text))
        return 0;
    memcpy(wide->text, src, length + 1);
    wide->strings[0] = wide->text;
    wide->strings[1] = wide->text + length / 2;
    wide->lengths[0] = (GLint)(length / 2);
    wide->lengths[1] = (GLint)(length - length / 2);
    glShaderSource(id, 2, wide->strings, wide->lengths);
#else
    glShaderSource(id, 1, &src, NULL);
#endif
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
#if defined(__ANDROID__) && defined(__aarch64__)
    void* gles = dlopen("/vendor/lib64/egl/libGLES_podish_thunks.so", RTLD_NOW);
#else
    void* gles = dlopen("libGLESv2.so.2", RTLD_NOW);
#endif
    CHECK(gles && dlsym(gles, "glCreateShader") == (void*)glCreateShader);
#if defined(__aarch64__)
    void* hint = (void*)(uintptr_t)UINT64_C(0x100020000);
    wide = mmap(hint, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    CHECK((void*)wide == hint);
    int fd = open("/dev/podish-gles", O_RDWR | O_CLOEXEC);
    CHECK(fd >= 0);
    wide->frame[0] = 1; // PG_INIT
    wide->frame[1] = 2;
    wide->frame[2] = (uintptr_t)&wide->renderable;
    wide->frame[3] = (uintptr_t)&wide->surfaces;
    wide->frame[4] = (uintptr_t)&wide->conformant;
    wide->frame[5] = (uintptr_t)&wide->presentation;
    CHECK(ioctl(fd, 0xc0605047ul, wide->frame) == 0 && wide->frame[1] == 2);
    CHECK(wide->renderable & EGL_OPENGL_ES2_BIT);
    // Reject the narrow request and a non-zero upper word of an opcode.
    errno = 0;
    CHECK(ioctl(fd, 0xc0305047ul, wide->frame) < 0 && errno == ENOTTY);
    wide->frame[0] = UINT64_C(0x100000001);
    errno = 0;
    CHECK(ioctl(fd, 0xc0605047ul, wide->frame) < 0 && errno == ENOTTY);
    close(fd);
#endif
    CHECK(eglGetProcAddress("glCreateShader") == (__eglMustCastToProperFunctionPointerType)glCreateShader);
    EGLDisplay d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(d != EGL_NO_DISPLAY && eglInitialize(d, NULL, NULL));
    EGLConfig cfg;
    EGLint n, renderable;
    const EGLint config[] = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_NONE};
    CHECK(eglChooseConfig(d, config, &cfg, 1, &n) && n == 1);
    CHECK(eglGetConfigAttrib(d, cfg, EGL_RENDERABLE_TYPE, &renderable));
    // The EGL alpha-size filter is a minimum, not exact equality. An
    // application that requires opaque RGB888 must inspect the returned
    // config's actual alpha size (as Mindustry's chooser does).
    const EGLint rgb888_es3[] = {EGL_RED_SIZE,
                                 8,
                                 EGL_GREEN_SIZE,
                                 8,
                                 EGL_BLUE_SIZE,
                                 8,
                                 EGL_ALPHA_SIZE,
                                 0,
                                 EGL_DEPTH_SIZE,
                                 16,
                                 EGL_RENDERABLE_TYPE,
                                 EGL_OPENGL_ES3_BIT,
                                 EGL_SURFACE_TYPE,
                                 EGL_PBUFFER_BIT,
                                 EGL_NONE};
    EGLConfig candidate = NULL;
    EGLint count = -1;
    CHECK(eglChooseConfig(d, rgb888_es3, &candidate, 1, &count));
    if (renderable & EGL_OPENGL_ES3_BIT) {
        EGLint alpha;
        CHECK(count == 1 && eglGetConfigAttrib(d, candidate, EGL_ALPHA_SIZE, &alpha));
        CHECK(alpha == 8);
        printf("RGB888 alpha>=0 ES3: reported alpha=%d (not exact opaque RGB888)\n", alpha);
    } else {
        CHECK(count == 0);
        printf("RGB888 alpha>=0 ES3: no config (ES3 not advertised)\n");
    }
    if (getenv("PODISH_EXPECT_PBUFFER_ONLY")) {
#if defined(__ANDROID__) && defined(__aarch64__)
        const char* extensions = eglQueryString(d, EGL_EXTENSIONS);
        CHECK(extensions && !strstr(extensions, "EGL_ANDROID_image_native_buffer"));
#endif
        EGLint bits, conformant;
        CHECK(eglGetConfigAttrib(d, cfg, EGL_SURFACE_TYPE, &bits) && bits == EGL_PBUFFER_BIT);
        CHECK(eglGetConfigAttrib(d, cfg, EGL_CONFORMANT, &conformant));
        if (getenv("PODISH_EXPECT_ES2_ONLY") || getenv("PODISH_EXPECT_ES3"))
            CHECK(conformant == 0);
        CHECK(eglCreateWindowSurface(d, cfg, 0, NULL) == EGL_NO_SURFACE && eglGetError() == EGL_BAD_MATCH);
    }
    if (getenv("PODISH_EXPECT_ES3"))
        CHECK(renderable & EGL_OPENGL_ES3_BIT);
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
#if defined(__aarch64__)
    memcpy(wide->triangle, triangle, sizeof(triangle));
    glGenBuffers(1, &wide->buffer);
    vbo = wide->buffer;
    glBindBuffer(GL_ARRAY_BUFFER, vbo);
    glBufferData(GL_ARRAY_BUFFER, sizeof(triangle), wide->triangle, GL_STATIC_DRAW);
    glGetBufferParameteriv(GL_ARRAY_BUFFER, GL_BUFFER_SIZE, &wide->query);
    CHECK(wide->query == sizeof(triangle));
    glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)UINT64_C(0x100000008), NULL, GL_STATIC_DRAW);
    CHECK(glGetError() == GL_OUT_OF_MEMORY);
    glGetBufferParameteriv(GL_ARRAY_BUFFER, GL_BUFFER_SIZE, &wide->query);
    CHECK(wide->query == sizeof(triangle));
    glBufferSubData(GL_ARRAY_BUFFER, (GLintptr)UINT64_C(0x100000004), 4, wide->triangle);
    CHECK(glGetError() == GL_INVALID_VALUE);
    glBufferSubData(GL_ARRAY_BUFFER, 0, (GLsizeiptr)UINT64_C(0x100000004), wide->triangle);
    CHECK(glGetError() == GL_OUT_OF_MEMORY);
    glBufferSubData(GL_ARRAY_BUFFER, 0, sizeof(triangle), wide->triangle);
#else
    glGenBuffers(1, &vbo);
    glBindBuffer(GL_ARRAY_BUFFER, vbo);
    glBufferData(GL_ARRAY_BUFFER, sizeof(triangle), triangle, GL_STATIC_DRAW);
#endif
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
#if defined(__aarch64__)
    // Client vertices above 4 GiB, including a pointer output at a high
    // address. The draw must marshal them; no guest pointer reaches GL.
    glBindBuffer(GL_ARRAY_BUFFER, 0);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, wide->triangle);
    wide->pointer = (void*)(uintptr_t)UINT64_C(0xaaaaaaaaaaaaaaaa);
    glGetVertexAttribPointerv(0, GL_VERTEX_ATTRIB_ARRAY_POINTER, &wide->pointer);
    CHECK(wide->pointer == wide->triangle);
    glClear(GL_COLOR_BUFFER_BIT);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    glReadPixels(8, 8, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, wide->pixel);
    GLenum client_error = glGetError();
    if (client_error != GL_NO_ERROR || wide->pixel[0] != 255 || wide->pixel[1] != 0)
        fprintf(stderr, "Client array draw: error=0x%x pixel=%u,%u,%u,%u\n", client_error, wide->pixel[0],
                wide->pixel[1], wide->pixel[2], wide->pixel[3]);
    CHECK(client_error == GL_NO_ERROR && wide->pixel[0] == 255 && wide->pixel[1] == 0);
    wide->indices[0] = 0;
    wide->indices[1] = 1;
    wide->indices[2] = 2;
    glClear(GL_COLOR_BUFFER_BIT);
    glDrawElements(GL_TRIANGLES, 3, GL_UNSIGNED_SHORT, wide->indices);
    glReadPixels(8, 8, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, wide->pixel);
    CHECK(glGetError() == GL_NO_ERROR && wide->pixel[0] == 255 && wide->pixel[1] == 0);
    typedef int (*call_type)(uint32_t, const uint64_t*);
    call_type call = (call_type)dlsym(gles, "pg_call");
    CHECK(call);
    wide->pointer = (void*)(uintptr_t)UINT64_C(0xaaaaaaaaaaaaaaaa);
    uint64_t args[11] = {GL_RENDERER, 0, (uintptr_t)&wide->pointer};
    CHECK(call(22, args) == 0 && wide->pointer == renderer); // generated string address
    puts("PASS: AArch64 high-address frame/arrays/client vertices/string pointer and wide-size rejection");
#endif
    CHECK(eglSwapBuffers(d, s));
    EGLContext shared = eglCreateContext(d, cfg, c, es2);
    CHECK(shared != EGL_NO_CONTEXT);
#if defined(__aarch64__)
    EGLSurface second = eglCreatePbufferSurface(d, cfg, size);
    CHECK(second != EGL_NO_SURFACE);
    struct thread_probe worker = {d, shared, second, vbo, program, false};
    pthread_t thread;
    CHECK(pthread_create(&thread, NULL, share_thread, &worker) == 0);
    CHECK(pthread_join(thread, NULL) == 0 && worker.ok);
    CHECK(eglGetCurrentContext() == c && eglGetCurrentSurface(EGL_DRAW) == s);
    glReadPixels(8, 8, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    CHECK(glGetError() == GL_NO_ERROR && pixel[0] == 255 && pixel[1] == 0);
    CHECK(eglDestroySurface(d, second));
    puts("PASS: AArch64 Bionic guest threads, separate contexts/surfaces and shared objects");
#endif
    CHECK(eglMakeCurrent(d, s, s, shared));
    CHECK(glIsBuffer(vbo) && glIsProgram(program) && glGetError() == GL_NO_ERROR);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroyContext(d, shared) && eglDestroyContext(d, c) && eglDestroySurface(d, s) && eglTerminate(d));
#if defined(__aarch64__)
    CHECK(munmap(wide, 4096) == 0);
#endif
    dlclose(gles);
    puts("PASS: shared direct host GLES loader, draw, error and share-group");
    return 0;
}
