// Standalone real EGL/GLES host, or generated guest EGL/GLES via the same API.
// Use with the frozen Native implementations; no renderer substitutions.
#include <EGL/egl.h>
#include <GLES3/gl3.h>
#include <dlfcn.h>
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#ifdef ASTC_BROWSER
#include "generated-gles-static-loader.h"
#include <poll.h>
#include <sys/ioctl.h>
#endif

#define GLES_CALLS(X)                                                                                                  \
    X(GetString, GETSTRING)                                                                                            \
    X(GetStringi, GETSTRINGI)                                                                                          \
    X(GetIntegerv, GETINTEGERV)                                                                                        \
    X(GetFloatv, GETFLOATV)                                                                                            \
    X(GetBooleanv, GETBOOLEANV) X(GetInteger64v, GETINTEGER64V) X(GetError, GETERROR) X(CreateShader, CREATESHADER)    \
        X(ShaderSource, SHADERSOURCE) X(CompileShader, COMPILESHADER) X(GetShaderiv, GETSHADERIV)                      \
            X(GetShaderInfoLog, GETSHADERINFOLOG) X(CreateProgram, CREATEPROGRAM) X(AttachShader, ATTACHSHADER) X(     \
                LinkProgram, LINKPROGRAM) X(GetProgramiv, GETPROGRAMIV) X(UseProgram, USEPROGRAM)                      \
                X(GenTextures, GENTEXTURES) X(BindTexture, BINDTEXTURE) X(TexParameteri, TEXPARAMETERI) X(             \
                    DeleteTextures, DELETETEXTURES) X(CompressedTexImage2D, COMPRESSEDTEXIMAGE2D)                      \
                    X(CompressedTexSubImage2D, COMPRESSEDTEXSUBIMAGE2D) X(CompressedTexImage3D, COMPRESSEDTEXIMAGE3D)  \
                        X(CompressedTexSubImage3D, COMPRESSEDTEXSUBIMAGE3D) X(TexStorage2D, TEXSTORAGE2D)              \
                            X(TexStorage3D, TEXSTORAGE3D) X(TexImage2D, TEXIMAGE2D)                                    \
                                X(GenFramebuffers, GENFRAMEBUFFERS) X(DeleteFramebuffers, DELETEFRAMEBUFFERS)          \
                                    X(BindFramebuffer, BINDFRAMEBUFFER) X(FramebufferTexture2D, FRAMEBUFFERTEXTURE2D)  \
                                        X(CheckFramebufferStatus, CHECKFRAMEBUFFERSTATUS) X(Disable, DISABLE)          \
                                            X(Viewport, VIEWPORT) X(DrawArrays, DRAWARRAYS) X(ReadPixels, READPIXELS)  \
                                                X(GetUniformLocation, GETUNIFORMLOCATION) X(Uniform1i, UNIFORM1I)      \
                                                    X(Uniform2f, UNIFORM2F) X(Uniform3f, UNIFORM3F)                    \
                                                        X(PixelStorei, PIXELSTOREI) X(GenBuffers, GENBUFFERS)          \
                                                            X(BindBuffer, BINDBUFFER) X(BufferData, BUFFERDATA)        \
                                                                X(BufferSubData, BUFFERSUBDATA)                        \
                                                                    X(DeleteBuffers, DELETEBUFFERS)                    \
                                                                        X(GenerateMipmap, GENERATEMIPMAP)
#define DECLARE(name, upper) static PFNGL##upper##PROC g##name;
GLES_CALLS(DECLARE)
#undef DECLARE
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL line %d: %s\n", __LINE__, #x);                                                       \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)
#define NOERR()                                                                                                        \
    do {                                                                                                               \
        GLenum err = gGetError();                                                                                      \
        if (err) {                                                                                                     \
            fprintf(stderr, "GL error 0x%x at %d\n", err, __LINE__);                                                   \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)

static const int blocks[][2] = {{4, 4}, {5, 4},  {5, 5},  {6, 5},  {6, 6},   {8, 5},   {8, 6},
                                {8, 8}, {10, 5}, {10, 6}, {10, 8}, {10, 10}, {12, 10}, {12, 12}};
static const unsigned char colors[][4] = {{224, 48, 96, 255}, {32, 192, 112, 160}, {80, 64, 208, 96},
                                          {144, 176, 40, 32}, {48, 112, 184, 0},   {192, 96, 144, 224},
                                          {120, 216, 56, 128}};
static unsigned char* payload(int w, int h, int bx, int by, int salt, int* size) {
    int cols = (w + bx - 1) / bx, rows = (h + by - 1) / by;
    *size = cols * rows * 16;
    unsigned char* p = malloc(*size);
    CHECK(p);
    for (int row = 0; row < rows; row++)
        for (int col = 0; col < cols; col++) {
            unsigned char* b = p + (row * cols + col) * 16;
            memset(b, 255, 8);
            b[0] = 0xfc;
            b[1] = 0xfd;
            const unsigned char* c = colors[(col + 3 * row + salt) % 7];
            for (int i = 0; i < 4; i++)
                b[8 + 2 * i] = b[9 + 2 * i] = c[i];
        }
    return p;
}
static int linearize(int v) {
    double f = v / 255.0;
    return (int)lround(255 * (f <= .04045 ? f / 12.92 : pow((f + .055) / 1.055, 2.4)));
}
static void pixel(const unsigned char* actual, int ci, int srgb) {
    for (int k = 0; k < 4; k++) {
        int expected = (srgb && k < 3) ? linearize(colors[ci][k]) : colors[ci][k];
        if (abs(actual[k] - expected) > 1) {
            fprintf(stderr, "color %d srgb=%d component=%d got=%d expected=%d\n", ci, srgb, k, actual[k], expected);
            exit(1);
        }
    }
}
static GLuint shader(GLenum type, const char* src) {
    GLuint id = gCreateShader(type);
    gShaderSource(id, 1, &src, NULL);
    gCompileShader(id);
    GLint ok = 0;
    gGetShaderiv(id, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        char log[2048];
        gGetShaderInfoLog(id, sizeof(log), NULL, log);
        fprintf(stderr, "%s\n", log);
    }
    CHECK(ok);
    return id;
}
static GLuint program(const char* frag) {
    GLuint p = gCreateProgram();
    gAttachShader(p,
                  shader(GL_VERTEX_SHADER,
                         "#version 300 es\nvoid main(){vec2 "
                         "p=vec2(float((gl_VertexID<<1)&2),float(gl_VertexID&2));gl_Position=vec4(p*2.-1.,0.,1.);}"));
    gAttachShader(p, shader(GL_FRAGMENT_SHADER, frag));
    gLinkProgram(p);
    GLint ok = 0;
    gGetProgramiv(p, GL_LINK_STATUS, &ok);
    CHECK(ok);
    return p;
}
static GLuint t2d, fbo, outtex, p2, pa, pc;
static void setup(void) {
    p2 = program("#version 300 es\nprecision highp float; uniform highp sampler2D tex; uniform int lod; uniform vec2 "
                 "uv; out vec4 color; void main(){color=textureLod(tex,gl_FragCoord.xy/uv,float(lod));}");
    pa = program(
        "#version 300 es\nprecision highp float; uniform highp sampler2DArray tex; uniform int layer; uniform vec2 uv; "
        "out vec4 color; void main(){color=textureLod(tex,vec3(gl_FragCoord.xy/uv,float(layer)),0.);}");
    pc = program("#version 300 es\nprecision highp float; uniform highp samplerCube tex; uniform vec3 dir; out vec4 "
                 "color;void main(){color=textureLod(tex,dir,0.);}");
    gGenTextures(1, &outtex);
    gBindTexture(GL_TEXTURE_2D, outtex);
    gTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, 64, 64, 0, GL_RGBA, GL_UNSIGNED_BYTE, NULL);
    gGenFramebuffers(1, &fbo);
    gBindFramebuffer(GL_FRAMEBUFFER, fbo);
    gFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, outtex, 0);
    CHECK(gCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    gDisable(GL_DITHER);
    gDisable(GL_BLEND);
    NOERR();
}
static void texture(GLenum target, GLuint* id, int mip) {
    gGenTextures(1, id);
    gBindTexture(target, *id);
    gTexParameteri(target, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    gTexParameteri(target, GL_TEXTURE_MIN_FILTER, mip ? GL_NEAREST_MIPMAP_NEAREST : GL_NEAREST);
    gTexParameteri(target, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    gTexParameteri(target, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    NOERR();
}
static void sample2(int w, int h, int bx, int by, int salt, int srgb, int lod, int edge) {
    unsigned char buf[64 * 64 * 4];
    CHECK(w <= 64 && h <= 64);
    gUseProgram(p2);
    gUniform1i(gGetUniformLocation(p2, "lod"), lod);
    gUniform2f(gGetUniformLocation(p2, "uv"), w, h);
    gViewport(0, 0, w, h);
    gDrawArrays(GL_TRIANGLES, 0, 3);
    gReadPixels(0, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, buf);
    NOERR();
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++) {
            int ci = (x / bx + 3 * (y / by) + salt) % 7;
            if (edge && x / bx == 2 && y / by == 2)
                ci = 4;
            pixel(buf + (y * w + x) * 4, ci, srgb);
        }
}
static void filter_repeat(int w, int h, int bx, int srgb) {
    unsigned char rgba[4];
    gUseProgram(p2);
    gUniform1i(gGetUniformLocation(p2, "lod"), 0);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    gUniform2f(gGetUniformLocation(p2, "uv"), (float)w / (2 * bx), h);
    gViewport(0, 0, 1, 1);
    gDrawArrays(GL_TRIANGLES, 0, 3);
    gReadPixels(0, 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, rgba);
    NOERR();
    for (int k = 0; k < 4; k++) {
        int a = srgb && k < 3 ? linearize(colors[0][k]) : colors[0][k];
        int b = srgb && k < 3 ? linearize(colors[1][k]) : colors[1][k];
        CHECK(abs(rgba[k] - (a + b + 1) / 2) <= 1);
    }
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_REPEAT);
    gUniform2f(gGetUniformLocation(p2, "uv"), .5f * w / (w + .5f), h);
    gDrawArrays(GL_TRIANGLES, 0, 3);
    gReadPixels(0, 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, rgba);
    NOERR();
    pixel(rgba, 0, srgb);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    NOERR();
}
static void test2(int i, int srgb) {
    int bx = blocks[i][0], by = blocks[i][1], w = 3 * bx - 1, h = 2 * by + 1, size;
    GLenum fmt = (srgb ? 0x93d0 : 0x93b0) + i;
    unsigned char* p = payload(w, h, bx, by, 0, &size);
    texture(GL_TEXTURE_2D, &t2d, 0);
    gCompressedTexImage2D(GL_TEXTURE_2D, 0, fmt, w, h, 0, size, p);
    NOERR();
    sample2(w, h, bx, by, 0, srgb, 0, 0);
    filter_repeat(w, h, bx, srgb);
    int esize;
    unsigned char* e = payload(bx - 1, 1, bx, by, 4, &esize);
    gPixelStorei(GL_UNPACK_ALIGNMENT, 8);
    gPixelStorei(GL_UNPACK_ROW_LENGTH, 19);
    gPixelStorei(GL_UNPACK_SKIP_ROWS, 1);
    gPixelStorei(GL_UNPACK_SKIP_PIXELS, 2);
    gCompressedTexSubImage2D(GL_TEXTURE_2D, 0, 2 * bx, 2 * by, bx - 1, 1, fmt, esize, e);
    NOERR();
    gPixelStorei(GL_UNPACK_ALIGNMENT, 4);
    gPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
    gPixelStorei(GL_UNPACK_SKIP_ROWS, 0);
    gPixelStorei(GL_UNPACK_SKIP_PIXELS, 0);
    sample2(w, h, bx, by, 0, srgb, 0, 1);
    gCompressedTexSubImage2D(GL_TEXTURE_2D, 0, 1, 0, bx, by, fmt, esize, e);
    CHECK(gGetError() == GL_INVALID_OPERATION);
    gCompressedTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, bx, by, fmt, esize - 1, e);
    CHECK(gGetError() == GL_INVALID_VALUE);
    gCompressedTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, bx - 1, by, fmt, esize, e);
    CHECK(gGetError() == GL_INVALID_OPERATION);
    gCompressedTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, bx, by, srgb ? fmt - 0x20 : fmt + 0x20, esize, e);
    CHECK(gGetError() == GL_INVALID_OPERATION);
    sample2(w, h, bx, by, 0, srgb, 0, 1);
    gGenerateMipmap(GL_TEXTURE_2D);
    CHECK(gGetError() == GL_INVALID_OPERATION);
    gDeleteTextures(1, &t2d);
    free(p);
    free(e);
    // Immutable, complete hand-written mip chain, plus an unaligned PBO offset.
    texture(GL_TEXTURE_2D, &t2d, 1);
    int levels = 1;
    for (int m = w > h ? w : h; m > 1; m >>= 1)
        levels++;
    gTexStorage2D(GL_TEXTURE_2D, levels, fmt, w, h);
    NOERR();
    for (int l = 0; l < levels; l++) {
        int lw = w >> l, lh = h >> l;
        lw = lw ? lw : 1;
        lh = lh ? lh : 1;
        p = payload(lw, lh, bx, by, l, &size);
        gCompressedTexSubImage2D(GL_TEXTURE_2D, l, 0, 0, lw, lh, fmt, size, p);
        NOERR();
        free(p);
    }
    for (int l = 0; l < levels; l++) {
        int lw = w >> l, lh = h >> l;
        sample2(lw ? lw : 1, lh ? lh : 1, bx, by, l, srgb, l, 0);
    }
    p = payload(w, h, bx, by, 3, &size);
    gCompressedTexImage2D(GL_TEXTURE_2D, 0, fmt, w, h, 0, size, p);
    CHECK(gGetError() == GL_INVALID_OPERATION);
    sample2(w, h, bx, by, 0, srgb, 0, 0);
    unsigned char* prefixed = malloc(size + 3);
    CHECK(prefixed);
    memset(prefixed, 0, 3);
    memcpy(prefixed + 3, p, size);
    GLuint b;
    gGenBuffers(1, &b);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, b);
    gBufferData(GL_PIXEL_UNPACK_BUFFER, size + 3, prefixed, GL_STATIC_DRAW);
    gCompressedTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, w, h, fmt, size, (void*)3);
    NOERR();
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    sample2(w, h, bx, by, 3, srgb, 0, 0);
    free(prefixed);
    free(p);
    p = payload(w, h, bx, by, 2, &size);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, b);
    gBufferData(GL_PIXEL_UNPACK_BUFFER, size, p, GL_STATIC_DRAW);
    gCompressedTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, w, h, fmt, size, NULL);
    NOERR();
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    gDeleteBuffers(1, &b);
    free(p);
    sample2(w, h, bx, by, 2, srgb, 0, 0);
    // Compressed textures can be sampled but are never color-renderable.
    GLuint bad;
    gGenFramebuffers(1, &bad);
    gBindFramebuffer(GL_FRAMEBUFFER, bad);
    gFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, t2d, 0);
    CHECK(gCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE);
    NOERR();
    gBindFramebuffer(GL_FRAMEBUFFER, fbo);
    gDeleteFramebuffers(1, &bad);
    gDeleteTextures(1, &t2d);
    printf("format 0x%x %dx%d NPOT/subimage/error/immutable/mips/PBO PASS\n", fmt, bx, by);
}
// The qualified Apple Zink library used to take a broken aligned PBO
// render-target reinterpretation path; offset 3 used Mesa's mapped block copy.
// Allocate a new buffer and texture for each case to rule out buffer reuse.
static void pbo_image_offsets(void) {
    const int offsets[] = {0, 16, 3};
    for (int mode = 0; mode < 2; mode++)
        for (int i = 0; i < 3; i++) {
            int off = offsets[i], size = 0;
            unsigned char* p = payload(11, 9, 4, 4, 2, &size);
            unsigned char* pbo = calloc(1, size + off);
            CHECK(pbo);
            memcpy(pbo + off, p, size);
            free(p);
            GLuint t, b;
            texture(GL_TEXTURE_2D, &t, 0);
            if (mode) {
                p = payload(11, 9, 4, 4, 0, &size);
                gCompressedTexImage2D(GL_TEXTURE_2D, 0, 0x93b0, 11, 9, 0, size, p);
                free(p);
                NOERR();
            }
            gGenBuffers(1, &b);
            gBindBuffer(GL_PIXEL_UNPACK_BUFFER, b);
            gBufferData(GL_PIXEL_UNPACK_BUFFER, size + off, pbo, GL_STATIC_DRAW);
            if (mode)
                gCompressedTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, 11, 9, 0x93b0, size, (void*)(uintptr_t)off);
            else
                gCompressedTexImage2D(GL_TEXTURE_2D, 0, 0x93b0, 11, 9, 0, size, (void*)(uintptr_t)off);
            NOERR();
            gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
            sample2(11, 9, 4, 4, 2, 0, 0, 0);
            gDeleteBuffers(1, &b);
            gDeleteTextures(1, &t);
            free(pbo);
            printf("fresh PBO %s offset=%d PASS\n", mode ? "subimage" : "image", off);
        }
}
#ifdef ASTC_BROWSER
// 16 ASTC 4x4 blocks per row means 256-byte WebGPU alignment.
// Validate the snapshot by changing the same PBO before the texture is read.
static void aligned_pbo_snapshot(void) {
    const int w = 64, h = 12, off = 16;
    int size = 0;
    unsigned char* p = payload(w, h, 4, 4, 2, &size);
    unsigned char* data = calloc(1, size + off);
    CHECK(data);
    memcpy(data + off, p, size);
    free(p);
    GLuint t, b;
    texture(GL_TEXTURE_2D, &t, 0);
    gGenBuffers(1, &b);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, b);
    gBufferData(GL_PIXEL_UNPACK_BUFFER, size + off, data, GL_DYNAMIC_DRAW);
    gCompressedTexImage2D(GL_TEXTURE_2D, 0, 0x93b0, w, h, 0, size, (void*)(uintptr_t)off);
    NOERR();
    p = payload(w, h, 4, 4, 3, &size);
    gBufferSubData(GL_PIXEL_UNPACK_BUFFER, off, size, p);
    free(p);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    sample2(w, h, 4, 4, 2, 0, 0, 0);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, b);
    gCompressedTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, w, h, 0x93b0, size, (void*)(uintptr_t)off);
    NOERR();
    p = payload(w, h, 4, 4, 4, &size);
    gBufferSubData(GL_PIXEL_UNPACK_BUFFER, off, size, p);
    free(p);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    sample2(w, h, 4, 4, 3, 0, 0, 0);
    gDeleteBuffers(1, &b);
    gDeleteTextures(1, &t);
    free(data);
    puts("aligned ASTC PBO GPU snapshot image/subimage PASS");
}
#endif
static void layered(void) {
    int size;
    unsigned char* p;
    GLuint t;
    texture(GL_TEXTURE_2D_ARRAY, &t, 0);
    gTexStorage3D(GL_TEXTURE_2D_ARRAY, 1, 0x93b0, 7, 9, 3);
    NOERR();
    for (int layer = 0; layer < 3; layer++) {
        p = payload(7, 9, 4, 4, layer, &size);
        gCompressedTexSubImage3D(GL_TEXTURE_2D_ARRAY, 0, 0, 0, layer, 7, 9, 1, 0x93b0, size, p);
        NOERR();
        free(p);
    }
    gUseProgram(pa);
    gUniform2f(gGetUniformLocation(pa, "uv"), 7, 9);
    gViewport(0, 0, 7, 9);
    unsigned char buf[7 * 9 * 4];
    for (int layer = 0; layer < 3; layer++) {
        gUniform1i(gGetUniformLocation(pa, "layer"), layer);
        gDrawArrays(GL_TRIANGLES, 0, 3);
        gReadPixels(0, 0, 7, 9, GL_RGBA, GL_UNSIGNED_BYTE, buf);
        NOERR();
        for (int y = 0; y < 9; y++)
            for (int x = 0; x < 7; x++)
                pixel(buf + 4 * (y * 7 + x), (x / 4 + 3 * (y / 4) + layer) % 7, 0);
    }
    gDeleteTextures(1, &t);
    texture(GL_TEXTURE_CUBE_MAP, &t, 0);
    const float dirs[6][3] = {{1, 0, 0}, {-1, 0, 0}, {0, 1, 0}, {0, -1, 0}, {0, 0, 1}, {0, 0, -1}};
    for (int face = 0; face < 6; face++) {
        p = payload(1, 1, 4, 4, face, &size);
        gCompressedTexImage2D(GL_TEXTURE_CUBE_MAP_POSITIVE_X + face, 0, 0x93b0, 1, 1, 0, size, p);
        NOERR();
        free(p);
    }
    gUseProgram(pc);
    gViewport(0, 0, 1, 1);
    for (int face = 0; face < 6; face++) {
        gUniform3f(gGetUniformLocation(pc, "dir"), dirs[face][0], dirs[face][1], dirs[face][2]);
        gDrawArrays(GL_TRIANGLES, 0, 3);
        gReadPixels(0, 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, buf);
        NOERR();
        pixel(buf, face, 0);
    }
    gDeleteTextures(1, &t);
    puts("layered array/cube PASS");
}
static void mutable_chain(void) {
    GLuint t;
    int size;
    unsigned char* p;
    const int w = 17, h = 13, bx = 5, by = 4, levels = 5;
    texture(GL_TEXTURE_2D, &t, 0);
    p = payload(w, h, bx, by, 0, &size);
    gCompressedTexImage2D(GL_TEXTURE_2D, 0, 0x93b1, w, h, 0, size, p);
    free(p);
    NOERR();
    sample2(w, h, bx, by, 0, 0, 0, 0);
    for (int l = 1; l < levels; l++) {
        int lw = w >> l, lh = h >> l;
        lw = lw ? lw : 1;
        lh = lh ? lh : 1;
        p = payload(lw, lh, bx, by, l, &size);
        gCompressedTexImage2D(GL_TEXTURE_2D, l, 0x93b1, lw, lh, 0, size, p);
        free(p);
        NOERR();
    }
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST_MIPMAP_NEAREST);
    for (int l = 0; l < levels; l++) {
        int lw = w >> l, lh = h >> l;
        sample2(lw ? lw : 1, lh ? lh : 1, bx, by, l, 0, l, 0);
    }
    p = payload(8, 6, bx, by, 6, &size);
    gCompressedTexImage2D(GL_TEXTURE_2D, 1, 0x93b1, 8, 6, 0, size, p);
    free(p);
    NOERR();
    sample2(w, h, bx, by, 0, 0, 0, 0);
    sample2(8, 6, bx, by, 6, 0, 1, 0);
    gDeleteTextures(1, &t);
    // Multi-layer mutable image and subimage must preserve unrelated layers.
    texture(GL_TEXTURE_2D_ARRAY, &t, 0);
    unsigned char* parts[3];
    for (int i = 0; i < 3; i++)
        parts[i] = payload(7, 9, 4, 4, i, &size);
    p = malloc(3 * size);
    CHECK(p);
    for (int i = 0; i < 3; i++) {
        memcpy(p + i * size, parts[i], size);
        free(parts[i]);
    }
    gCompressedTexImage3D(GL_TEXTURE_2D_ARRAY, 0, 0x93b0, 7, 9, 3, 0, 3 * size, p);
    free(p);
    NOERR();
    unsigned char buf[7 * 9 * 4];
    gUseProgram(pa);
    gUniform2f(gGetUniformLocation(pa, "uv"), 7, 9);
    gViewport(0, 0, 7, 9);
    for (int pass = 0; pass < 2; pass++) {
        if (pass) {
            p = payload(7, 9, 4, 4, 5, &size);
            gCompressedTexSubImage3D(GL_TEXTURE_2D_ARRAY, 0, 0, 0, 1, 7, 9, 1, 0x93b0, size, p);
            free(p);
            NOERR();
        }
        for (int l = 0; l < 3; l++) {
            gUniform1i(gGetUniformLocation(pa, "layer"), l);
            gDrawArrays(GL_TRIANGLES, 0, 3);
            gReadPixels(0, 0, 7, 9, GL_RGBA, GL_UNSIGNED_BYTE, buf);
            NOERR();
            for (int y = 0; y < 9; y++)
                for (int x = 0; x < 7; x++)
                    pixel(buf + 4 * (y * 7 + x), (x / 4 + 3 * (y / 4) + (pass && l == 1 ? 5 : l)) % 7, 0);
        }
    }
    gDeleteTextures(1, &t);
    puts("mutable mip growth/redefinition and array PASS");
}
static double ms(void) {
    struct timespec t;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &t) == 0);
    return t.tv_sec * 1000.0 + t.tv_nsec / 1e6;
}
static double large_times[4];
static void large(void) {
    const int w = 4096, h = 4096;
    for (int i = 0; i < 2; i++) {
        int bx = i ? 8 : 4, by = bx, fmt = i ? 0x93b7 : 0x93b0, size;
        GLuint t;
        texture(GL_TEXTURE_2D, &t, 0);
        for (int pass = 0; pass < 2; pass++) {
            unsigned char* p = payload(w, h, bx, by, pass, &size);
            double start = ms();
            if (!pass)
                gCompressedTexImage2D(GL_TEXTURE_2D, 0, fmt, w, h, 0, size, p);
            else
                gCompressedTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, w, h, fmt, size, p);
            NOERR();
            double call = ms() - start;
            free(p);
            gUseProgram(p2);
            gUniform1i(gGetUniformLocation(p2, "lod"), 0);
            gUniform2f(gGetUniformLocation(p2, "uv"), 64, 64);
            gViewport(0, 0, 64, 64);
            gDrawArrays(GL_TRIANGLES, 0, 3);
            unsigned char buf[64 * 64 * 4];
            gReadPixels(0, 0, 64, 64, GL_RGBA, GL_UNSIGNED_BYTE, buf);
            NOERR();
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                    pixel(buf + 4 * (y * 64 + x), ((64 * x + 32) / bx + 3 * ((64 * y + 32) / by) + pass) % 7, 0);
            large_times[i * 2 + pass] = ms() - start;
            printf("4096 %dx%d bytes=%d %s call_ms=%.3f through_readback_ms=%.3f PASS\n", bx, by, size,
                   pass ? "subimage" : "image", call, large_times[i * 2 + pass]);
        }
        gDeleteTextures(1, &t);
    }
}
#ifdef ASTC_REFERENCE
#include "astc-reference.h"
static void reference(void) {
    for (size_t i = 0; i < sizeof(refs) / sizeof(refs[0]); i++) {
        GLuint t;
        texture(GL_TEXTURE_2D, &t, 0);
        int w = refs[i].w, h = refs[i].h;
        gCompressedTexImage2D(GL_TEXTURE_2D, 0, refs[i].fmt, w, h, 0, refs[i].size, refs[i].data);
        NOERR();
        gUseProgram(p2);
        gUniform1i(gGetUniformLocation(p2, "lod"), 0);
        gUniform2f(gGetUniformLocation(p2, "uv"), w, h);
        gViewport(0, 0, w, h);
        gDrawArrays(GL_TRIANGLES, 0, 3);
        unsigned char buf[64 * 64 * 4];
        gReadPixels(0, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, buf);
        NOERR();
        int max = 0;
        for (int k = 0; k < w * h * 4; k++) {
            int d = abs(buf[k] - refs[i].rgba[k]);
            if (d > max)
                max = d;
        }
        printf("independent reference 0x%x max_LSB=%d\n", refs[i].fmt, max);
        CHECK(max <= 1);
#ifdef ASTC_HOST
        // Optional real readback evidence: bottom-row-first RGBA bytes.
        const char* dump = getenv("PODISH_ASTC_READBACK");
        if (dump && i + 1 == sizeof(refs) / sizeof(refs[0])) {
            FILE* f = fopen(dump, "wb");
            CHECK(f);
            CHECK(fwrite(buf, 1, (size_t)w * h * 4, f) == (size_t)w * h * 4);
            CHECK(fclose(f) == 0);
        }
#endif
        gDeleteTextures(1, &t);
    }
}
#endif
static void run(void) {
    printf("renderer=%s version=%s\n", gGetString(GL_RENDERER), gGetString(GL_VERSION));
    const char* ext = (const char*)gGetString(GL_EXTENSIONS);
    CHECK(ext);
    int has = strstr(ext, "GL_KHR_texture_compression_astc_ldr") != NULL;
    GLint n = 0;
    gGetIntegerv(GL_NUM_COMPRESSED_TEXTURE_FORMATS, &n);
    CHECK(n >= 0 && n < 1024);
    GLint formats[1024];
    gGetIntegerv(GL_COMPRESSED_TEXTURE_FORMATS, formats);
    NOERR();
    int astc = 0;
    for (int i = 0; i < n; i++)
        if ((formats[i] >= 0x93b0 && formats[i] <= 0x93bd) || (formats[i] >= 0x93d0 && formats[i] <= 0x93dd))
            astc++;
    printf("LDR extension=%d formats=%d\n", has, astc);
    const char* unsupported = getenv("PODISH_ASTC_EXPECT_UNSUPPORTED");
    if (unsupported && !strcmp(unsupported, "1")) {
        CHECK(!has && astc == 0);
        GLfloat floats[1024] = {0};
        GLboolean booleans[1024] = {0};
        GLint64 longs[1024] = {0};
        gGetFloatv(GL_NUM_COMPRESSED_TEXTURE_FORMATS, floats);
        gGetBooleanv(GL_NUM_COMPRESSED_TEXTURE_FORMATS, booleans);
        gGetInteger64v(GL_NUM_COMPRESSED_TEXTURE_FORMATS, longs);
        CHECK(floats[0] == n && booleans[0] == (n != 0) && longs[0] == n);
        gGetFloatv(GL_COMPRESSED_TEXTURE_FORMATS, floats);
        gGetBooleanv(GL_COMPRESSED_TEXTURE_FORMATS, booleans);
        gGetInteger64v(GL_COMPRESSED_TEXTURE_FORMATS, longs);
        for (int i = 0; i < n; i++)
            CHECK(floats[i] == formats[i] && booleans[i] == (formats[i] != 0) && longs[i] == formats[i]);
        NOERR();
        GLuint t;
        texture(GL_TEXTURE_2D, &t, 0);
        int size;
        unsigned char* p = payload(1, 1, 4, 4, 0, &size);
        gCompressedTexImage2D(GL_TEXTURE_2D, 0, 0x93b0, 1, 1, 0, size, p);
        CHECK(gGetError() == GL_INVALID_ENUM);
        gTexStorage2D(GL_TEXTURE_2D, 1, 0x93b0, 1, 1);
        CHECK(gGetError() == GL_INVALID_ENUM);
        free(p);
        gDeleteTextures(1, &t);
        puts("LEGACY_ZINK_ASTC_UNSUPPORTED_PASS (string, enums, numeric queries, upload/storage rejection)");
        return;
    }
    CHECK(has && astc == 28);
#ifndef ASTC_HOST
    CHECK(!strstr(ext, "GL_KHR_texture_compression_astc_hdr"));
    CHECK(!strstr(ext, "GL_KHR_texture_compression_astc_sliced_3d"));
#endif
    GLint extcount = 0;
    gGetIntegerv(GL_NUM_EXTENSIONS, &extcount);
    CHECK(extcount >= 0 && extcount < 1024);
    int indexed = 0;
    for (int i = 0; i < extcount; i++) {
        const char* e = (const char*)gGetStringi(GL_EXTENSIONS, i);
        CHECK(e);
        if (!strcmp(e, "GL_KHR_texture_compression_astc_ldr"))
            indexed++;
    }
    CHECK(indexed == 1);
    NOERR();
    setup();
#ifdef ASTC_BROWSER
    // Existing ABI smoke convention: a valid user allocation above 4 GiB.
#ifndef MAP_FIXED_NOREPLACE
#define MAP_FIXED_NOREPLACE 0x100000
#endif
    void* hint = (void*)(uintptr_t)UINT64_C(0x100040000);
    void* high = mmap(hint, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    CHECK(high == hint);
    int bytes;
    unsigned char* block = payload(1, 1, 4, 4, 0, &bytes);
    memcpy(high, block, bytes);
    free(block);
    GLuint hightex;
    texture(GL_TEXTURE_2D, &hightex, 0);
    gCompressedTexImage2D(GL_TEXTURE_2D, 0, 0x93b0, 1, 1, 0, bytes, high);
    NOERR();
    sample2(1, 1, 4, 4, 0, 0, 0, 0);
    gDeleteTextures(1, &hightex);
    CHECK(munmap(high, 4096) == 0);
    puts("ASTC high guest pointer PASS");
#endif
    for (int srgb = 0; srgb < 2; srgb++)
        for (int i = 0; i < 14; i++)
            test2(i, srgb);
    pbo_image_offsets();
#ifdef ASTC_BROWSER
    aligned_pbo_snapshot();
#endif
    layered();
    mutable_chain();
    large();
#ifdef ASTC_REFERENCE
    reference();
#endif
    printf("ASTC_LARGE_PASS 4x4 %.3f/%.3f ms; 8x8 %.3f/%.3f ms\n", large_times[0], large_times[1], large_times[2],
           large_times[3]);
    puts("ASTC_NATIVE_PIXEL_PASS all 28 formats, layered/mutable/large/reference checks");
}
#ifdef ASTC_HOST
typedef __eglMustCastToProperFunctionPointerType (*GetProc)(const char*);
int main(int argc, char** argv) {
    CHECK(argc == 3 || argc == 4);
    int zink = argc == 4;
    void* lib = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    CHECK(lib);
    void* driver = dlopen(argv[2], RTLD_NOW | RTLD_LOCAL);
    CHECK(driver);
    GetProc proc = (GetProc)dlsym(lib, "eglGetProcAddress");
    CHECK(proc);
    EGLDisplay display;
    if (zink) {
        EGLDisplay (*init)(void*) = (void*)dlsym(lib, "podish_zink_initialize_direct");
        CHECK(init);
        display = init(dlsym(driver, "vk_icdGetInstanceProcAddr"));
    } else {
        EGLDisplay (*platform)(EGLenum, void*, const EGLint*) = (void*)proc("eglGetPlatformDisplayEXT");
        CHECK(platform);
        display = platform(0x3202, NULL, (EGLint[]){0x3203, 0x3489, EGL_NONE});
        EGLBoolean (*init)(EGLDisplay, EGLint*, EGLint*) = (void*)dlsym(lib, "eglInitialize");
        CHECK(init(display, NULL, NULL));
    }
    CHECK(display);
    EGLBoolean (*bind)(EGLenum) = (void*)dlsym(lib, "eglBindAPI");
    EGLBoolean (*choose)(EGLDisplay, const EGLint*, EGLConfig*, EGLint, EGLint*) = (void*)dlsym(lib, "eglChooseConfig");
    EGLContext (*create)(EGLDisplay, EGLConfig, EGLContext, const EGLint*) = (void*)dlsym(lib, "eglCreateContext");
    EGLSurface (*surface)(EGLDisplay, EGLConfig, const EGLint*) = (void*)dlsym(lib, "eglCreatePbufferSurface");
    EGLBoolean (*current)(EGLDisplay, EGLSurface, EGLSurface, EGLContext) = (void*)dlsym(lib, "eglMakeCurrent");
    CHECK(bind && choose && create && surface && current && bind(EGL_OPENGL_ES_API));
    EGLConfig cfg;
    EGLint count = 0;
    const EGLint attribs[] = {EGL_SURFACE_TYPE,
                              EGL_PBUFFER_BIT,
                              EGL_RENDERABLE_TYPE,
                              0x40,
                              EGL_RED_SIZE,
                              8,
                              EGL_GREEN_SIZE,
                              8,
                              EGL_BLUE_SIZE,
                              8,
                              EGL_ALPHA_SIZE,
                              8,
                              EGL_NONE};
    CHECK(choose(display, attribs, &cfg, 1, &count) && count);
    EGLContext ctx = create(display, cfg, EGL_NO_CONTEXT, (EGLint[]){EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE});
    CHECK(ctx);
    EGLSurface surf = surface(display, cfg, (EGLint[]){EGL_WIDTH, 64, EGL_HEIGHT, 64, EGL_NONE});
    CHECK(surf && current(display, surf, surf, ctx));
#define LOAD(name, upper)                                                                                              \
    g##name = (PFNGL##upper##PROC)proc("gl" #name);                                                                    \
    CHECK(g##name);
    GLES_CALLS(LOAD)
#undef LOAD
    run();
    return 0;
}

#elif defined(ASTC_BROWSER)
typedef int (*pg_call_type)(uint32_t, const uint64_t*);
typedef void* (*pg_proc_type)(const char*);
#define PG(op, ...) call((op), (uint64_t[11]){__VA_ARGS__})
static int wait_fence(int fd) {
    struct pollfd p = {.fd = fd, .events = POLLIN};
    int ok = fd >= 0 && poll(&p, 1, 3000) == 1 && (p.revents & POLLIN) && !(p.revents & POLLERR);
    if (fd >= 0)
        close(fd);
    return ok;
}
int main(void) {
    void* library = dlopen("/run/podish-gles-generated/libGLES_podish_thunks.so", 2);
    if (!library) {
        fprintf(stderr, "%s\n", dlerror());
        return 1;
    }
    pg_call_type call = (pg_call_type)dlsym(library, "pg_call");
    pg_proc_type proc = (pg_proc_type)dlsym(library, "pg_get_gl_proc");
    CHECK(call && proc);
    uint32_t renderable = 0, presentation = 0;
    CHECK(PG(1, 2, (uintptr_t)&renderable, 0, 0, (uintptr_t)&presentation, 0, 1) == 2 && (presentation & 8));
    int ctx = PG(2, 0, 0, 3, 0), fd = open("/dev/podish-angle-webgpu", O_RDWR);
    uint32_t allocate[6] = {1, 1, 0, 96, 64, 1};
    CHECK(ctx > 0 && fd >= 0 && ioctl(fd, 0xc0185049ul, allocate) == 0);
    int surface = PG(18, 96, 64);
    CHECK(surface > 0 && PG(19, surface, fd) == 0 && PG(6, ctx, surface, surface) == 0);
#define LOAD(name, upper)                                                                                              \
    g##name = (PFNGL##upper##PROC)proc("gl" #name);                                                                    \
    CHECK(g##name);
    GLES_CALLS(LOAD)
#undef LOAD
    run();
    gBindFramebuffer(GL_FRAMEBUFFER, 0);
    // Produce a real frame/fence after the texture checks.
    gUseProgram(p2);
    gBindTexture(GL_TEXTURE_2D, outtex);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    gUniform1i(gGetUniformLocation(p2, "lod"), 0);
    gUniform2f(gGetUniformLocation(p2, "uv"), 96, 64);
    gViewport(0, 0, 96, 64);
    gDrawArrays(GL_TRIANGLES, 0, 3);
    NOERR();
    CHECK(wait_fence(PG(21, surface)));
    uint32_t present[6] = {1, 5, 0, 0, 0, 0};
    CHECK(ioctl(fd, 0xc0185049ul, present) == 0 && wait_fence((int)present[2]));
    CHECK(PG(6, 0, 0, 0) == 0 && PG(5, surface) == 0 && PG(3, ctx) == 0);
    close(fd);
    dlclose(library);
    puts("PASS: actual Browser ASTC LDR wire");
    return 0;
}
#else
int main(void) {
    EGLDisplay display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(display && eglInitialize(display, NULL, NULL));
    CHECK(eglBindAPI(EGL_OPENGL_ES_API));
    EGLConfig cfg;
    EGLint count = 0;
    const EGLint attribs[] = {EGL_SURFACE_TYPE,
                              EGL_PBUFFER_BIT,
                              EGL_RENDERABLE_TYPE,
                              0x40,
                              EGL_RED_SIZE,
                              8,
                              EGL_GREEN_SIZE,
                              8,
                              EGL_BLUE_SIZE,
                              8,
                              EGL_ALPHA_SIZE,
                              8,
                              EGL_NONE};
    CHECK(eglChooseConfig(display, attribs, &cfg, 1, &count) && count);
    EGLContext ctx =
        eglCreateContext(display, cfg, EGL_NO_CONTEXT, (EGLint[]){EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE});
    CHECK(ctx);
    EGLSurface surf = eglCreatePbufferSurface(display, cfg, (EGLint[]){EGL_WIDTH, 64, EGL_HEIGHT, 64, EGL_NONE});
    CHECK(surf && eglMakeCurrent(display, surf, surf, ctx));
#define LOAD(name, upper)                                                                                              \
    g##name = (PFNGL##upper##PROC)eglGetProcAddress("gl" #name);                                                       \
    CHECK(g##name);
    GLES_CALLS(LOAD)
#undef LOAD
    run();
    return 0;
}
#endif
