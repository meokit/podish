/* Regression for Zink's ordinary RGBA8 incremental atlas upload after
 * initial mip generation. Derived from the actual game's call ordering;
 * synthetic transparent/opaque mask, not a game asset. */
#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "line %d: %s, GL=%x EGL=%x\n", __LINE__, #x, glGetError(), eglGetError());                 \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
static GLuint shader(GLenum type, const char* source) {
    GLuint s = glCreateShader(type);
    glShaderSource(s, 1, &source, NULL);
    glCompileShader(s);
    GLint ok = 0;
    glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        char log[4096];
        glGetShaderInfoLog(s, sizeof(log), NULL, log);
        fprintf(stderr, "%s\n", log);
        return 0;
    }
    return s;
}
int main(void) {
    EGLDisplay d = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(eglInitialize(d, NULL, NULL));
    EGLConfig cfg;
    EGLint n;
    const EGLint choose[] = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_NONE};
    CHECK(eglChooseConfig(d, choose, &cfg, 1, &n) && n == 1);
    const EGLint cs[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE}, ps[] = {EGL_WIDTH, 32, EGL_HEIGHT, 32, EGL_NONE};
    EGLContext c = eglCreateContext(d, cfg, EGL_NO_CONTEXT, cs);
    EGLSurface s = eglCreatePbufferSurface(d, cfg, ps);
    CHECK(c != EGL_NO_CONTEXT && s != EGL_NO_SURFACE && eglMakeCurrent(d, s, s, c));
    GLint max_units = 0;
    glGetIntegerv(GL_MAX_TEXTURE_IMAGE_UNITS, &max_units);
    CHECK(max_units >= 4 && max_units <= 64);
    char fs[16384];
    int at = snprintf(fs, sizeof fs,
                      "precision mediump float;varying vec2 uv;varying float slot;uniform sampler2D "
                      "u_textures[%d];uniform float u_lodBias[%d];vec4 sampleAtlas(vec2 uv){",
                      max_units, max_units);
    for (int i = 0; i < max_units; i++)
        at += snprintf(fs + at, sizeof fs - at, "%sif(slot<%d.5)return texture2D(u_textures[%d],uv,u_lodBias[%d]);",
                       i ? "else " : "", i, i, i);
    snprintf(fs + at, sizeof fs - at, "}void main(){gl_FragColor=sampleAtlas(uv);}");
    const char* vs = "attribute vec2 xy;attribute vec2 texcoord;attribute float index;varying vec2 uv;varying float "
                     "slot;void main(){gl_Position=vec4(xy,0.,1.);uv=texcoord;slot=index;}";
    GLuint v = shader(GL_VERTEX_SHADER, vs), f = shader(GL_FRAGMENT_SHADER, fs);
    CHECK(v && f);
    GLuint p = glCreateProgram();
    glAttachShader(p, v);
    glAttachShader(p, f);
    glBindAttribLocation(p, 0, "xy");
    glBindAttribLocation(p, 1, "texcoord");
    glBindAttribLocation(p, 2, "index");
    glLinkProgram(p);
    GLint linked;
    glGetProgramiv(p, GL_LINK_STATUS, &linked);
    CHECK(linked);
    glUseProgram(p);
    GLuint textures[2];
    glGenTextures(2, textures);
    // Use a distinct ordinary texture and an earlier draw in the same
    // sampler-array program. The second generated name is intentionally
    // not bound; this is a valid GLES texture allocation sequence.
    GLuint old[2];
    glGenTextures(2, old);
    const GLubyte opaque[] = {255, 255, 255, 255};
    glBindTexture(GL_TEXTURE_2D, old[0]);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, opaque);
    glGenerateMipmap(GL_TEXTURE_2D);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR_MIPMAP_LINEAR);
    GLint prior_units[64];
    GLfloat prior_bias[64] = {0};
    for (int i = 0; i < max_units; i++)
        prior_units[i] = i;
    glUniform1iv(glGetUniformLocation(p, "u_textures"), max_units, prior_units);
    glUniform1fv(glGetUniformLocation(p, "u_lodBias"), max_units, prior_bias);
    const float prior[] = {-1, -1, 0, 0, 0, 3, -1, 2, 0, 0, -1, 3, 0, 2, 0};
    GLuint oldvbo;
    glGenBuffers(1, &oldvbo);
    glBindBuffer(GL_ARRAY_BUFFER, oldvbo);
    glBufferData(GL_ARRAY_BUFFER, sizeof prior, prior, GL_STATIC_DRAW);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 20, 0);
    glVertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, 20, (void*)8);
    glVertexAttribPointer(2, 1, GL_FLOAT, GL_FALSE, 20, (void*)16);
    glEnableVertexAttribArray(0);
    glEnableVertexAttribArray(1);
    glEnableVertexAttribArray(2);
    glViewport(0, 0, 32, 32);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    glBindTexture(GL_TEXTURE_2D, textures[1]);
    unsigned char* blank = calloc(1024 * 1024, 4);
    CHECK(blank);
    for (int i = 0; i < 1024 * 1024; i++)
        memset(blank + 4 * i, 255, 3);
    glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 1024, 1024, 0, GL_RGBA, GL_UNSIGNED_BYTE, blank);
    free(blank);
    glGenerateMipmap(GL_TEXTURE_2D);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR_MIPMAP_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    unsigned char glyph[64 * 128 * 4];
    for (int y = 0; y < 128; y++)
        for (int x = 0; x < 64; x++) {
            int k = (y * 64 + x) * 4;
            glyph[k] = glyph[k + 1] = glyph[k + 2] = 255;
            glyph[k + 3] = (x >= 16 && x < 48 && y >= 16 && y < 112) ? 255 : 0;
        }
    glTexSubImage2D(GL_TEXTURE_2D, 0, 57, 16, 64, 128, GL_RGBA, GL_UNSIGNED_BYTE, glyph);
    glActiveTexture(GL_TEXTURE1);
    glBindTexture(GL_TEXTURE_2D, textures[1]);
    glGenerateMipmap(GL_TEXTURE_2D);
    glActiveTexture(GL_TEXTURE0);
    glBindTexture(GL_TEXTURE_2D, textures[0]);
    const GLubyte blue[] = {0, 0, 255, 255};
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, blue);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    GLint units[64];
    GLfloat bias[64] = {0};
    for (int i = 0; i < max_units; i++)
        units[i] = i;
    bias[1] = -.5f;
    glUniform1iv(glGetUniformLocation(p, "u_textures"), max_units, units);
    glUniform1fv(glGetUniformLocation(p, "u_lodBias"), max_units, bias);
    const float l = 57.f / 1024, r = 121.f / 1024, b = 16.f / 1024, t = 144.f / 1024;
    const float verts[] = {-1,   -1,   0, 0, 0, 0,    -1,   1, 0, 0, 0,    1,   1, 1, 0, -1,   1,   0, 1, 0,
                           .25f, -.5f, l, b, 1, .75f, -.5f, r, b, 1, .75f, .5f, r, t, 1, .25f, .5f, l, t, 1};
    const GLushort idx[] = {0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7};
    GLuint buffers[2];
    glGenBuffers(2, buffers);
    glBindBuffer(GL_ARRAY_BUFFER, buffers[0]);
    glBufferData(GL_ARRAY_BUFFER, sizeof verts, verts, GL_STATIC_DRAW);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 20, 0);
    glVertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, 20, (void*)8);
    glVertexAttribPointer(2, 1, GL_FLOAT, GL_FALSE, 20, (void*)16);
    glEnableVertexAttribArray(0);
    glEnableVertexAttribArray(1);
    glEnableVertexAttribArray(2);
    glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, buffers[1]);
    glBufferData(GL_ELEMENT_ARRAY_BUFFER, sizeof idx, idx, GL_STATIC_DRAW);
    glViewport(0, 0, 32, 32);
    glClearColor(0, 0, 0, 1);
    glClear(GL_COLOR_BUFFER_BIT);
    glEnable(GL_BLEND);
    glBlendFuncSeparate(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA, GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glDrawElements(GL_TRIANGLES, 12, GL_UNSIGNED_SHORT, 0);
    glFinish();
    GLubyte sprite[4], glyph_sample[4], edge[4];
    glReadPixels(8, 16, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, sprite);
    glReadPixels(24, 16, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, glyph_sample);
    glReadPixels(20, 16, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, edge);
    GLenum e = glGetError();
    printf("units=%d sprite=%u,%u,%u glyph=%u,%u,%u edge=%u error=%x\n", max_units, sprite[0], sprite[1], sprite[2],
           glyph_sample[0], glyph_sample[1], glyph_sample[2], edge[0], e);
    CHECK(e == GL_NO_ERROR && sprite[0] == 0 && sprite[1] == 0 && sprite[2] == 255);
    for (int channel = 0; channel < 3; ++channel)
        CHECK(glyph_sample[channel] > 240 && edge[channel] < 30);
    glDeleteBuffers(1, &oldvbo);
    glDeleteBuffers(2, buffers);
    glDeleteTextures(2, old);
    glDeleteTextures(2, textures);
    glDeleteProgram(p);
    glDeleteShader(v);
    glDeleteShader(f);
    CHECK(eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroySurface(d, s) && eglDestroyContext(d, c) && eglTerminate(d));
    return 0;
}
