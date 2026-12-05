/* Real stock ANGLE/SwiftShader EGL fence probe. No Podish GPU ioctls. */
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <GLES2/gl2.h>
#include <android/log.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stdio.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

/* The prepared image filters its forwarded logcat tags. Preserve this
 * fixture's own measured lines directly in the diagnostic guest kmsg. */
static void log_probe(const char* fmt, ...) {
    char message[512];
    va_list args;
    va_start(args, fmt);
    vsnprintf(message, sizeof(message), fmt, args);
    va_end(args);
    __android_log_print(ANDROID_LOG_INFO, "PodishEglFence", "%s", message);
    int fd = open("/dev/kmsg", O_WRONLY | O_CLOEXEC);
    if (fd >= 0) {
        dprintf(fd, "<6>PodishEglFence: %s\n", message);
        close(fd);
    }
}
#define LOG(...) log_probe(__VA_ARGS__)
#define REQUIRE(x)                                                                                                     \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            LOG("FAIL line=%d egl=%#x gl=%#x", __LINE__, eglGetError(), glGetError());                                 \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)

static double ms(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (double)t.tv_sec * 1000 + (double)t.tv_nsec / 1000000;
}

static GLuint shader(GLenum type, const char* source) {
    GLuint s = glCreateShader(type);
    glShaderSource(s, 1, &source, NULL);
    glCompileShader(s);
    GLint ok = 0;
    glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
    return ok ? s : 0;
}

int main(void) {
    LOG("START stock software EGL fixture");
    EGLDisplay display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    REQUIRE(display != EGL_NO_DISPLAY && eglInitialize(display, NULL, NULL));
    EGLConfig config;
    EGLint count;
    const EGLint config_attrs[] = {EGL_SURFACE_TYPE,
                                   EGL_PBUFFER_BIT,
                                   EGL_RENDERABLE_TYPE,
                                   EGL_OPENGL_ES2_BIT,
                                   EGL_RED_SIZE,
                                   8,
                                   EGL_GREEN_SIZE,
                                   8,
                                   EGL_BLUE_SIZE,
                                   8,
                                   EGL_ALPHA_SIZE,
                                   8,
                                   EGL_NONE};
    REQUIRE(eglChooseConfig(display, config_attrs, &config, 1, &count) && count == 1);
    const EGLint ctx_attrs[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
    const EGLint surface_attrs[] = {EGL_WIDTH, 540, EGL_HEIGHT, 320, EGL_NONE};
    EGLContext context = eglCreateContext(display, config, EGL_NO_CONTEXT, ctx_attrs);
    EGLSurface surface = eglCreatePbufferSurface(display, config, surface_attrs);
    REQUIRE(context != EGL_NO_CONTEXT && surface != EGL_NO_SURFACE &&
            eglMakeCurrent(display, surface, surface, context));
    const char* renderer = (const char*)glGetString(GL_RENDERER);
    LOG("renderer=%s", renderer ? renderer : "(null)");
    REQUIRE(renderer && strstr(renderer, "ANGLE") && strstr(renderer, "SwiftShader"));
    PFNEGLCREATESYNCKHRPROC create = (PFNEGLCREATESYNCKHRPROC)eglGetProcAddress("eglCreateSyncKHR");
    PFNEGLCLIENTWAITSYNCKHRPROC wait = (PFNEGLCLIENTWAITSYNCKHRPROC)eglGetProcAddress("eglClientWaitSyncKHR");
    PFNEGLGETSYNCATTRIBKHRPROC attrib = (PFNEGLGETSYNCATTRIBKHRPROC)eglGetProcAddress("eglGetSyncAttribKHR");
    PFNEGLDESTROYSYNCKHRPROC destroy = (PFNEGLDESTROYSYNCKHRPROC)eglGetProcAddress("eglDestroySyncKHR");
    REQUIRE(create && wait && attrib && destroy);
    GLuint vertex = shader(GL_VERTEX_SHADER, "attribute vec2 xy; void main(){gl_Position=vec4(xy,0.,1.);}");
    GLuint fragment =
        shader(GL_FRAGMENT_SHADER, "precision mediump float; void main(){gl_FragColor=vec4(1.,0.,0.,1.);}");
    REQUIRE(vertex && fragment);
    GLuint program = glCreateProgram();
    glAttachShader(program, vertex);
    glAttachShader(program, fragment);
    glBindAttribLocation(program, 0, "xy");
    glLinkProgram(program);
    GLint linked = 0;
    glGetProgramiv(program, GL_LINK_STATUS, &linked);
    REQUIRE(linked);
    glUseProgram(program);
    const GLfloat triangle[] = {-1.f, -1.f, 3.f, -1.f, -1.f, 3.f};
    glEnableVertexAttribArray(0);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, triangle);
    glViewport(0, 0, 540, 320);

    int missed_deadline = 0;
    const int passes[] = {1, 4, 16};
    for (unsigned i = 0; i < sizeof(passes) / sizeof(passes[0]); ++i) {
        glClearColor(0, 0, 1, 1);
        glClear(GL_COLOR_BUFFER_BIT);
        double draw_start = ms();
        for (int j = 0; j < passes[i]; ++j)
            glDrawArrays(GL_TRIANGLES, 0, 3);
        double draw_ms = ms() - draw_start;
        REQUIRE(glGetError() == GL_NO_ERROR);
        EGLSyncKHR fence = create(display, EGL_SYNC_FENCE_KHR, NULL);
        REQUIRE(fence != EGL_NO_SYNC_KHR);
        EGLint before = -1, after = -1;
        REQUIRE(attrib(display, fence, EGL_SYNC_STATUS_KHR, &before));
        double start = ms();
        EGLint rc = wait(display, fence, EGL_SYNC_FLUSH_COMMANDS_BIT_KHR, 2000000000ULL);
        double elapsed = ms() - start;
        REQUIRE(attrib(display, fence, EGL_SYNC_STATUS_KHR, &after));
        LOG("passes=%d draw_ms=%.2f before=%#x wait=%#x elapsed_ms=%.2f after=%#x", passes[i], draw_ms, before, rc,
            elapsed, after);
        if (rc == EGL_TIMEOUT_EXPIRED_KHR) {
            missed_deadline = 1;
            start = ms();
            rc = wait(display, fence, 0, 2000000000ULL);
            elapsed = ms() - start;
            REQUIRE(attrib(display, fence, EGL_SYNC_STATUS_KHR, &after));
            LOG("passes=%d second_wait=%#x elapsed_ms=%.2f after=%#x", passes[i], rc, elapsed, after);
        }
        // Diagnostic-only follow-through: never change RenderEngine's 2s
        // deadline or report it as passed. Observe whether the same fence
        // eventually signals, then verify actual rendered pixels.
        if (rc == EGL_TIMEOUT_EXPIRED_KHR) {
            start = ms();
            rc = wait(display, fence, 0, 8000000000ULL);
            elapsed = ms() - start;
            REQUIRE(attrib(display, fence, EGL_SYNC_STATUS_KHR, &after));
            LOG("passes=%d followthrough_wait=%#x elapsed_ms=%.2f after=%#x", passes[i], rc, elapsed, after);
        }
        REQUIRE(rc == EGL_CONDITION_SATISFIED_KHR && after == EGL_SIGNALED_KHR);
        REQUIRE(destroy(display, fence));
        unsigned char pixel[4] = {0};
        glReadPixels(270, 160, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
        LOG("passes=%d pixel=%u,%u,%u,%u", passes[i], pixel[0], pixel[1], pixel[2], pixel[3]);
        REQUIRE(glGetError() == GL_NO_ERROR && pixel[0] == 255 && pixel[1] == 0 && pixel[2] == 0 && pixel[3] == 255);
    }
    REQUIRE(eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    eglDestroySurface(display, surface);
    eglDestroyContext(display, context);
    eglTerminate(display);
    if (missed_deadline) {
        LOG("FAIL 2s deadline; eventual fence completion and pixel probe verified");
        return 2;
    }
    LOG("PASS stock software EGL fence and pixel probe");
    return 0;
}
