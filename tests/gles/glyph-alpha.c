// Ordinary GLES2 bitmap-font texture coverage and blending regression.
// Actual Bionic/host rendering; not a game asset or game benchmark.
#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <stdio.h>
#include <stdlib.h>

static GLuint shader(GLenum type, const char* source) {
    GLuint id = glCreateShader(type);
    glShaderSource(id, 1, &source, NULL);
    glCompileShader(id);
    GLint compiled;
    glGetShaderiv(id, GL_COMPILE_STATUS, &compiled);
    if (!compiled) {
        char log[1024];
        glGetShaderInfoLog(id, sizeof(log), NULL, log);
        fprintf(stderr, "shader error: %s\n", log);
        exit(1);
    }
    return id;
}

static int draw_mask(GLenum format, const GLubyte* mask) {
    GLuint texture;
    glGenTextures(1, &texture);
    glBindTexture(GL_TEXTURE_2D, texture);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
    glTexImage2D(GL_TEXTURE_2D, 0, format, 3, 1, 0, format, GL_UNSIGNED_BYTE, NULL);
    glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, 3, 1, format, GL_UNSIGNED_BYTE, mask);

    glClearColor(0, 0, 0, 1);
    glClear(GL_COLOR_BUFFER_BIT);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glDrawElements(GL_TRIANGLES, 6, GL_UNSIGNED_SHORT, NULL);
    glFinish();
    GLubyte pixels[3][4];
    const int expect[] = {0, 128, 255};
    int ok = 1;
    for (int i = 0; i < 3; ++i) {
        glReadPixels(4 + 8 * i, 4, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels[i]);
        for (int c = 0; c < 3; ++c)
            if (abs((int)pixels[i][c] - expect[i]) > 1)
                ok = 0;
    }
    GLenum error = glGetError();
    printf("format=%#x coverage RGB=%u,%u,%u status=%#x\n", format, pixels[0][0], pixels[1][0], pixels[2][0], error);
    glDeleteTextures(1, &texture);
    return ok && error == GL_NO_ERROR;
}

int main(void) {
    EGLDisplay display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    if (!eglInitialize(display, NULL, NULL))
        return 1;
    EGLConfig config;
    EGLint count;
    const EGLint choose[] = {EGL_SURFACE_TYPE,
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
    const EGLint pbuf[] = {EGL_WIDTH, 24, EGL_HEIGHT, 8, EGL_NONE};
    const EGLint ctx[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
    if (!eglChooseConfig(display, choose, &config, 1, &count) || count != 1)
        return 2;
    EGLContext context = eglCreateContext(display, config, EGL_NO_CONTEXT, ctx);
    EGLSurface surface = eglCreatePbufferSurface(display, config, pbuf);
    if (context == EGL_NO_CONTEXT || surface == EGL_NO_SURFACE || !eglMakeCurrent(display, surface, surface, context))
        return 3;
    printf("Actual renderer: %s\n", glGetString(GL_RENDERER));

    const char* vs = "attribute vec2 position; attribute vec2 uv; varying vec2 texcoord; void "
                     "main(){gl_Position=vec4(position,0.0,1.0); texcoord=uv;}";
    const char* fs = "precision mediump float; varying vec2 texcoord; uniform sampler2D glyph; void "
                     "main(){gl_FragColor=vec4(1.0,1.0,1.0,texture2D(glyph,texcoord).a);}";
    GLuint program = glCreateProgram();
    glAttachShader(program, shader(GL_VERTEX_SHADER, vs));
    glAttachShader(program, shader(GL_FRAGMENT_SHADER, fs));
    glBindAttribLocation(program, 0, "position");
    glBindAttribLocation(program, 1, "uv");
    glLinkProgram(program);
    GLint linked;
    glGetProgramiv(program, GL_LINK_STATUS, &linked);
    if (!linked)
        return 4;
    glUseProgram(program);
    glUniform1i(glGetUniformLocation(program, "glyph"), 0);
    const GLfloat vertices[] = {-1, -1, 0, 0, 1, -1, 1, 0, 1, 1, 1, 1, -1, 1, 0, 1};
    const GLushort indices[] = {0, 1, 2, 0, 2, 3};
    GLuint buffers[2];
    glGenBuffers(2, buffers);
    glBindBuffer(GL_ARRAY_BUFFER, buffers[0]);
    glBufferData(GL_ARRAY_BUFFER, sizeof(vertices), vertices, GL_STATIC_DRAW);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 4 * sizeof(GLfloat), NULL);
    glVertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, 4 * sizeof(GLfloat), (void*)(2 * sizeof(GLfloat)));
    glEnableVertexAttribArray(0);
    glEnableVertexAttribArray(1);
    glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, buffers[1]);
    glBufferData(GL_ELEMENT_ARRAY_BUFFER, sizeof(indices), indices, GL_STATIC_DRAW);
    glViewport(0, 0, 24, 8);
    const GLubyte alpha[] = {0, 128, 255};
    const GLubyte la[] = {255, 0, 255, 128, 255, 255};
    const GLubyte rgba[] = {255, 255, 255, 0, 255, 255, 255, 128, 255, 255, 255, 255};
    int ok = draw_mask(GL_ALPHA, alpha);
    ok &= draw_mask(GL_LUMINANCE_ALPHA, la);
    ok &= draw_mask(GL_RGBA, rgba);
    eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    eglDestroySurface(display, surface);
    eglDestroyContext(display, context);
    eglTerminate(display);
    if (!ok)
        return 5;
    puts("PASS: GLES2 actual glyph alpha coverage and blending");
    return 0;
}
