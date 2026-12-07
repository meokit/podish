// Exact native RGB888 EGL config: alpha must be absent from the actual
// default framebuffer, not simply hidden in EGL's advertised attributes.
#include <EGL/egl.h>
#include <GLES3/gl3.h>
#include <stdio.h>
#include <stdlib.h>

#define CHECK(c)                                                                                                       \
    do {                                                                                                               \
        if (!(c)) {                                                                                                    \
            fprintf(stderr, "line %d: %s (EGL=%#x GL=%#x)\n", __LINE__, #c, eglGetError(), glGetError());              \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)

static int attr(EGLDisplay d, EGLConfig c, EGLint attribute) {
    EGLint result;
    if (!eglGetConfigAttrib(d, c, attribute, &result))
        exit(2);
    return result;
}

static GLuint shader(GLenum type, const char* source) {
    GLuint s = glCreateShader(type);
    glShaderSource(s, 1, &source, NULL);
    glCompileShader(s);
    GLint ok;
    glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
    if (!ok)
        exit(3);
    return s;
}

static int test_config(EGLDisplay d, EGLConfig c, int alpha) {
    const EGLint pb[] = {EGL_WIDTH, 8, EGL_HEIGHT, 8, EGL_NONE};
    const EGLint ctx[] = {EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE};
    EGLSurface s = eglCreatePbufferSurface(d, c, pb);
    EGLContext e = eglCreateContext(d, c, EGL_NO_CONTEXT, ctx);
    CHECK(s && e && eglMakeCurrent(d, s, s, e));
    EGLint id;
    CHECK(eglQuerySurface(d, s, EGL_CONFIG_ID, &id) && id == attr(d, c, EGL_CONFIG_ID));
    CHECK(eglQueryContext(d, e, EGL_CONFIG_ID, &id) && id == attr(d, c, EGL_CONFIG_ID));
    GLint bits;
    glGetIntegerv(GL_ALPHA_BITS, &bits);
    CHECK(bits == alpha);
    glClearColor(.25f, .5f, .75f, .125f);
    glClear(GL_COLOR_BUFFER_BIT);
    GLubyte px[4];
    glReadPixels(0, 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, px);
    printf("config=%d alpha=%d clear RGBA=%u,%u,%u,%u\n", id, alpha, px[0], px[1], px[2], px[3]);
    CHECK(abs(px[0] - 64) <= 1 && abs(px[1] - 128) <= 1 && abs(px[2] - 191) <= 1 && px[3] == (alpha ? 32 : 255));

    // Destination-alpha blending detects an RGBA surface even if readback
    // alpha is artificially clamped to 255 by a bridge.
    GLuint p = glCreateProgram();
    glAttachShader(
        p,
        shader(
            GL_VERTEX_SHADER,
            "#version 300 es\nvoid main(){"
            "const vec2 pos[3]=vec2[3](vec2(-1,-1),vec2(3,-1),vec2(-1,3));gl_Position=vec4(pos[gl_VertexID],0,1);}"));
    glAttachShader(p, shader(GL_FRAGMENT_SHADER, "#version 300 es\nprecision mediump float;out vec4 c;"
                                                 "void main(){c=vec4(1,0,0,0);}"));
    glLinkProgram(p);
    GLint linked;
    glGetProgramiv(p, GL_LINK_STATUS, &linked);
    CHECK(linked);
    glUseProgram(p);
    glViewport(0, 0, 8, 8);
    glEnable(GL_BLEND);
    glBlendFunc(GL_DST_ALPHA, GL_ZERO);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    glReadPixels(1, 1, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, px);
    printf("destination alpha blend red=%u alpha=%u\n", px[0], px[3]);
    CHECK(abs(px[0] - (alpha ? 32 : 255)) <= 1 && px[3] == (alpha ? 0 : 255));
    CHECK(glGetError() == GL_NO_ERROR);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroyContext(d, e) && eglDestroySurface(d, s));
    return 0;
}

int main(void) {
    EGLDisplay d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(eglInitialize(d, NULL, NULL));
    EGLConfig cfg[8], opaque = NULL, rgba = NULL;
    EGLint n;
    const EGLint attrs[] = {EGL_SURFACE_TYPE,
                            EGL_PBUFFER_BIT,
                            EGL_RENDERABLE_TYPE,
                            EGL_OPENGL_ES3_BIT,
                            EGL_RED_SIZE,
                            8,
                            EGL_GREEN_SIZE,
                            8,
                            EGL_BLUE_SIZE,
                            8,
                            EGL_ALPHA_SIZE,
                            0,
                            EGL_DEPTH_SIZE,
                            16,
                            EGL_NONE};
    CHECK(eglChooseConfig(d, attrs, cfg, 8, &n));
    for (int i = 0; i < n; i++) {
        CHECK(attr(d, cfg[i], EGL_RED_SIZE) == 8 && attr(d, cfg[i], EGL_GREEN_SIZE) == 8 &&
              attr(d, cfg[i], EGL_BLUE_SIZE) == 8);
        int a = attr(d, cfg[i], EGL_ALPHA_SIZE);
        if (a == 0)
            opaque = cfg[i];
        else if (a == 8)
            rgba = cfg[i];
        else
            CHECK(0);
    }
    CHECK(rgba);
    CHECK(test_config(d, rgba, 8) == 0);
    const char* expect = getenv("PODISH_EXPECT_OPAQUE_PBUFFER");
    printf("opaque RGB888 pbuffer enumerated=%d\n", opaque != NULL);
    CHECK((opaque != NULL) == (expect && *expect == '1'));
    if (opaque) {
        CHECK(opaque != rgba && attr(d, opaque, EGL_BUFFER_SIZE) == 24);
        CHECK(attr(d, opaque, EGL_SURFACE_TYPE) == EGL_PBUFFER_BIT);
        CHECK(eglCreateWindowSurface(d, opaque, 0, NULL) == EGL_NO_SURFACE && eglGetError() == EGL_BAD_MATCH);
        const EGLint exact_id[] = {EGL_CONFIG_ID, attr(d, opaque, EGL_CONFIG_ID), EGL_NONE};
        CHECK(eglChooseConfig(d, exact_id, cfg, 8, &n) && n == 1 && cfg[0] == opaque);
        CHECK(test_config(d, opaque, 0) == 0);
        // Contexts/surfaces of different native framebuffer classes
        // must not silently bind, even if both have the same RGB sizes.
        const EGLint es3[] = {EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE};
        EGLContext octx = eglCreateContext(d, opaque, EGL_NO_CONTEXT, es3);
        EGLSurface rs = eglCreatePbufferSurface(d, rgba, NULL);
        CHECK(octx && rs);
        CHECK(!eglMakeCurrent(d, rs, rs, octx) && eglGetError() == EGL_BAD_MATCH);
        CHECK(eglDestroyContext(d, octx) && eglDestroySurface(d, rs));
    }
    const EGLint alpha8[] = {EGL_ALPHA_SIZE, 8, EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_NONE};
    CHECK(eglChooseConfig(d, alpha8, cfg, 8, &n) && n == 1 && cfg[0] == rgba);
    const EGLint window[] = {EGL_SURFACE_TYPE, EGL_WINDOW_BIT, EGL_ALPHA_SIZE, 0, EGL_NONE};
    CHECK(eglChooseConfig(d, window, cfg, 8, &n));
    for (int i = 0; i < n; i++)
        CHECK(cfg[i] != opaque);
    CHECK(eglGetConfigs(d, cfg, 8, &n) && n == (opaque ? 2 : 1));
    CHECK(eglTerminate(d));
    puts("PASS: exact RGB888 config capability and genuine framebuffer alpha");
    return 0;
}
