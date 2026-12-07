// IrrlichtMt CGUITTFont draws a glyph batch with guest client attributes,
// an EBO, and the GLES3 glDrawRangeElements proc on an ES2 context.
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

static GLuint shader(GLenum type, const char* src) {
    GLuint s = glCreateShader(type);
    glShaderSource(s, 1, &src, NULL);
    glCompileShader(s);
    GLint ok;
    glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
    if (!ok)
        exit(2);
    return s;
}

int main(void) {
    EGLDisplay d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(eglInitialize(d, NULL, NULL));
    const EGLint attrs[] = {
        EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_ALPHA_SIZE, 8, EGL_NONE};
    const EGLint pb[] = {EGL_WIDTH, 24, EGL_HEIGHT, 8, EGL_NONE};
    const EGLint ctx[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
    EGLConfig c;
    EGLint n;
    CHECK(eglChooseConfig(d, attrs, &c, 1, &n) && n == 1);
    EGLContext context = eglCreateContext(d, c, EGL_NO_CONTEXT, ctx);
    EGLSurface s = eglCreatePbufferSurface(d, c, pb);
    CHECK(context && s && eglMakeCurrent(d, s, s, context));
    printf("renderer: %s\n", glGetString(GL_RENDERER));
    GLuint p = glCreateProgram();
    glAttachShader(p, shader(GL_VERTEX_SHADER, "attribute vec2 pos; attribute vec2 uv; varying vec2 v;"
                                               "void main(){gl_Position=vec4(pos,0.,1.);v=uv;}"));
    glAttachShader(p, shader(GL_FRAGMENT_SHADER, "precision mediump float; varying vec2 v; uniform sampler2D t;"
                                                 "void main(){gl_FragColor=texture2D(t,v);}"));
    glBindAttribLocation(p, 0, "pos");
    glBindAttribLocation(p, 1, "uv");
    glLinkProgram(p);
    GLint linked;
    glGetProgramiv(p, GL_LINK_STATUS, &linked);
    CHECK(linked);
    glUseProgram(p);
    glUniform1i(glGetUniformLocation(p, "t"), 0);
    const GLfloat verts[] = {-1, -1, 0, 0, 1, -1, 1, 0, 1, 1, 1, 1, -1, 1, 0, 1};
    const GLushort indices[] = {0, 1, 2, 0, 2, 3};
    GLuint ebo, tex;
    glGenBuffers(1, &ebo);
    glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, ebo);
    glBufferData(GL_ELEMENT_ARRAY_BUFFER, sizeof(indices), indices, GL_STATIC_DRAW);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 4 * sizeof(GLfloat), verts);
    glVertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, 4 * sizeof(GLfloat), verts + 2);
    glEnableVertexAttribArray(0);
    glEnableVertexAttribArray(1);
    glGenTextures(1, &tex);
    glBindTexture(GL_TEXTURE_2D, tex);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    const GLubyte pixels[] = {255, 255, 255, 0, 255, 255, 255, 128, 255, 255, 255, 255};
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 3, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, NULL);
    glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, 3, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glViewport(0, 0, 24, 8);
    PFNGLDRAWRANGEELEMENTSPROC range = (PFNGLDRAWRANGEELEMENTSPROC)eglGetProcAddress("glDrawRangeElements");
    CHECK(range && glGetError() == GL_NO_ERROR);
    for (int i = 0; i < 2; ++i) {
        glClearColor(0, 0, 0, 1);
        glClear(GL_COLOR_BUFFER_BIT);
        if (i == 0)
            glDrawElements(GL_TRIANGLES, 6, GL_UNSIGNED_SHORT, NULL);
        else
            range(GL_TRIANGLES, 0, 3, 6, GL_UNSIGNED_SHORT, NULL);
        GLenum error = glGetError();
        GLubyte px[3][4];
        for (int j = 0; j < 3; ++j)
            glReadPixels(4 + 8 * j, 4, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, px[j]);
        printf("%s coverage=%u,%u,%u error=%#x\n", i ? "range" : "ordinary", px[0][0], px[1][0], px[2][0], error);
        CHECK(error == GL_NO_ERROR && glGetError() == GL_NO_ERROR);
        CHECK(px[0][0] == 0 && abs(px[1][0] - 128) <= 1 && px[2][0] == 255);
    }
    // Do not relax unrelated GLES3 operations, or drop validation while
    // translating the range draw into the ordinary ES2 entry point.
    range(GL_TRIANGLES, 3, 0, 6, GL_UNSIGNED_SHORT, NULL);
    CHECK(glGetError() == GL_INVALID_VALUE && glGetError() == GL_NO_ERROR);
    range(GL_TRIANGLES, 0, 3, 6, GL_UNSIGNED_INT, NULL);
    CHECK(glGetError() == GL_INVALID_ENUM && glGetError() == GL_NO_ERROR);
    glTexStorage2D(GL_TEXTURE_2D, 1, GL_RGBA8, 3, 1);
    CHECK(glGetError() == GL_INVALID_OPERATION && glGetError() == GL_NO_ERROR);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroySurface(d, s) && eglDestroyContext(d, context) && eglTerminate(d));
    puts("PASS: indexed client glyph range draw on ES2");
    return 0;
}
