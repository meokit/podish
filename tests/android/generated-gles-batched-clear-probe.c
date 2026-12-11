// Ordinary GLES3 interleaved rectangle batch. Match normal HWUI
// draw shape without Inspector or any per-draw GPU readback.
#include "generated-gles-static-loader.h"
// clang-format off
#include <GLES3/gl3.h>
#include <GLES2/gl2ext.h>
// clang-format on
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            puts("FAIL: " #x);                                                                                         \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define LOAD(type, symbol)                                                                                             \
    type gl_##symbol = (type)proc("gl" #symbol);                                                                       \
    CHECK(gl_##symbol)

typedef int (*pg_call_type)(uint32_t, const uint64_t*);
typedef void* (*pg_proc_type)(const char*);
#define PG(op, ...) call((op), (uint64_t[11]){__VA_ARGS__})

struct vertex {
    GLfloat xy[2];
    GLubyte color[4];
};

static void quad(struct vertex* out, float left, float top, float right, float bottom, const GLubyte color[4]) {
    const GLfloat xy[4][2] = {{left, top}, {left, bottom}, {right, top}, {right, bottom}};
    for (int i = 0; i < 4; ++i) {
        memcpy(out[i].xy, xy[i], sizeof(out[i].xy));
        memcpy(out[i].color, color, sizeof(out[i].color));
    }
}

static int wait_fence(int fence) {
    struct pollfd p = {.fd = fence, .events = POLLIN};
    int ok = fence >= 0 && poll(&p, 1, 3000) == 1 && (p.revents & POLLIN) && !(p.revents & POLLERR);
    if (fence >= 0)
        close(fence);
    return ok;
}

int main(void) {
    enum { W = 96, H = 64 };
    void* library = dlopen("/run/podish-gles-generated/libGLES_podish_thunks.so", 2);
    if (!library) {
        puts(dlerror());
        return 1;
    }
    pg_call_type call = (pg_call_type)dlsym(library, "pg_call");
    pg_proc_type proc = (pg_proc_type)dlsym(library, "pg_get_gl_proc");
    CHECK(call && proc);
    uint32_t renderable = 0, presentation = 0;
    CHECK(PG(1, 2, (uintptr_t)&renderable, 0, 0, (uintptr_t)&presentation, 0, 1) == 2 && (presentation & 8));
    int ctx = PG(2, 0, 0, 3, 0), fd = open("/dev/podish-angle-webgpu", O_RDWR);
    uint32_t allocate[6] = {1, 1, 0, W, H, 1};
    CHECK(ctx > 0 && fd >= 0 && ioctl(fd, 0xc0185049ul, allocate) == 0);
    int surface = PG(18, W, H);
    CHECK(surface > 0 && PG(19, surface, fd) == 0 && PG(6, ctx, surface, surface) == 0);

    LOAD(PFNGLGETERRORPROC, GetError);
    LOAD(PFNGLCLEARCOLORPROC, ClearColor);
    LOAD(PFNGLCLEARPROC, Clear);
    LOAD(PFNGLENABLEPROC, Enable);
    LOAD(PFNGLDISABLEPROC, Disable);
    LOAD(PFNGLBLENDFUNCPROC, BlendFunc);
    LOAD(PFNGLBLENDFUNCSEPARATEPROC, BlendFuncSeparate);
    LOAD(PFNGLVIEWPORTPROC, Viewport);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
    LOAD(PFNGLGENBUFFERSPROC, GenBuffers);
    LOAD(PFNGLBINDBUFFERPROC, BindBuffer);
    LOAD(PFNGLBUFFERDATAPROC, BufferData);
    LOAD(PFNGLBUFFERSUBDATAPROC, BufferSubData);
    LOAD(PFNGLVERTEXATTRIBPOINTERPROC, VertexAttribPointer);
    LOAD(PFNGLENABLEVERTEXATTRIBARRAYPROC, EnableVertexAttribArray);
    LOAD(PFNGLCREATESHADERPROC, CreateShader);
    LOAD(PFNGLSHADERSOURCEPROC, ShaderSource);
    LOAD(PFNGLCOMPILESHADERPROC, CompileShader);
    LOAD(PFNGLGETSHADERIVPROC, GetShaderiv);
    LOAD(PFNGLCREATEPROGRAMPROC, CreateProgram);
    LOAD(PFNGLATTACHSHADERPROC, AttachShader);
    LOAD(PFNGLLINKPROGRAMPROC, LinkProgram);
    LOAD(PFNGLGETPROGRAMIVPROC, GetProgramiv);
    LOAD(PFNGLUSEPROGRAMPROC, UseProgram);
    LOAD(PFNGLDRAWARRAYSPROC, DrawArrays);
    LOAD(PFNGLDRAWELEMENTSPROC, DrawElements);
    LOAD(PFNGLGENTEXTURESPROC, GenTextures);
    LOAD(PFNGLBINDTEXTUREPROC, BindTexture);
    LOAD(PFNGLTEXPARAMETERIPROC, TexParameteri);
    LOAD(PFNGLGETUNIFORMLOCATIONPROC, GetUniformLocation);
    LOAD(PFNGLUNIFORM1IPROC, Uniform1i);
    const GLchar* strings[2] = {
        "#version 300 es\nlayout(location=0) in vec2 p; layout(location=1) in vec4 c; out vec4 color; "
        "void main(){gl_Position=vec4(p,0.,1.);color=c;}",
        "#version 300 es\nprecision mediump float; in vec4 color; out vec4 pixel; void main(){pixel=color;}"};
    GLuint shaders[2] = {gl_CreateShader(GL_VERTEX_SHADER), gl_CreateShader(GL_FRAGMENT_SHADER)};
    GLuint program = gl_CreateProgram();
    for (int i = 0; i < 2; ++i) {
        gl_ShaderSource(shaders[i], 1, &strings[i], NULL);
        gl_CompileShader(shaders[i]);
        GLint ok = 0;
        gl_GetShaderiv(shaders[i], GL_COMPILE_STATUS, &ok);
        CHECK(ok);
        gl_AttachShader(program, shaders[i]);
    }
    gl_LinkProgram(program);
    GLint linked = 0;
    gl_GetProgramiv(program, GL_LINK_STATUS, &linked);
    CHECK(linked);
    gl_UseProgram(program);
    const GLubyte opaque[4] = {255, 255, 255, 255}, transparent[4] = {0, 0, 0, 0}, green[4] = {37, 173, 91, 255};
    const GLubyte tag[4] = {19, 43, 79, 255};
    struct vertex vertices[24] = {0};
    // Normal batch with nonzero first vertex and shared interleaved VBO.
    // Prefix consists of legitimate quads, both outside the final scene.
    quad(vertices, -1, -1, -.8f, -.8f, opaque);
    quad(vertices + 4, .8f, .8f, 1, 1, opaque);
    quad(vertices + 8, -.8f, -.6f, -.3f, .6f, opaque);
    quad(vertices + 12, .3f, -.6f, .8f, .6f, transparent);
    quad(vertices + 16, -.15f, -.3f, .15f, .3f, green);
    quad(vertices + 20, -.15f, .45f, .15f, .8f, transparent);
    CHECK(sizeof(struct vertex) == 12);
    GLuint buffer;
    gl_GenBuffers(1, &buffer);
    gl_BindBuffer(GL_ARRAY_BUFFER, buffer);
    gl_BufferData(GL_ARRAY_BUFFER, sizeof(vertices), vertices, GL_DYNAMIC_DRAW);
    gl_VertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, sizeof(struct vertex), 0);
    gl_VertexAttribPointer(1, 4, GL_UNSIGNED_BYTE, GL_TRUE, sizeof(struct vertex), (const void*)8);
    gl_EnableVertexAttribArray(0);
    gl_EnableVertexAttribArray(1);

    gl_Viewport(0, 0, W, H);
    gl_ClearColor(tag[0] / 255.f, tag[1] / 255.f, tag[2] / 255.f, 1.f);
    gl_Clear(GL_COLOR_BUFFER_BIT);
    gl_Enable(GL_BLEND);
    gl_BlendFuncSeparate(GL_ZERO, GL_ZERO, GL_ZERO, GL_ZERO);
    gl_DrawArrays(GL_TRIANGLE_STRIP, 8, 4);
    gl_Disable(GL_BLEND);
    gl_DrawArrays(GL_TRIANGLE_STRIP, 12, 4);
    gl_DrawArrays(GL_TRIANGLE_STRIP, 16, 4);
    // One observation after all three draws, no intermediate flush/readback.
    GLubyte left[4] = {0}, right[4] = {0}, center[4] = {0}, outside[4] = {0};
    gl_ReadPixels(20, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, left);
    gl_ReadPixels(76, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, right);
    gl_ReadPixels(48, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, center);
    gl_ReadPixels(48, 4, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, outside);
    GLenum error = gl_GetError();
    printf("CLEAR=%u,%u,%u,%u SRC=%u,%u,%u,%u CENTER=%u,%u,%u,%u OUTSIDE=%u,%u,%u,%u GL error=%#x\n", left[0], left[1],
           left[2], left[3], right[0], right[1], right[2], right[3], center[0], center[1], center[2], center[3],
           outside[0], outside[1], outside[2], outside[3], error);
    CHECK(error == GL_NO_ERROR && !memcmp(left, transparent, 4) && !memcmp(right, transparent, 4) &&
          !memcmp(center, green, 4) && !memcmp(outside, tag, 4));
    CHECK(wait_fence(PG(21, surface)));
    // A second batch changes the background and uses two ordinary indexed
    // quads with VBO/EBO subranges for the CLEAR geometry, plus a separate
    // transparent SRC control. No writer readback before the real fence.
    CHECK(PG(6, ctx, surface, surface) == 0);
    const GLubyte tag2[4] = {48, 79, 113, 255};
    gl_ClearColor(tag2[0] / 255.f, tag2[1] / 255.f, tag2[2] / 255.f, 1.f);
    gl_Clear(GL_COLOR_BUFFER_BIT);
    gl_BindBuffer(GL_ARRAY_BUFFER, buffer);
    // A mixed-layout streaming VBO can start this subrange at a
    // float-aligned offset not divisible by its 12-byte stride.
    enum { PREFIX_BYTES = 4 };
    gl_BufferData(GL_ARRAY_BUFFER, PREFIX_BYTES + sizeof(vertices), NULL, GL_STREAM_DRAW);
    gl_BufferSubData(GL_ARRAY_BUFFER, PREFIX_BYTES, sizeof(vertices), vertices);
    const GLushort indices[] = {0, 1, 2, 2, 1, 3, 0, 1, 2, 2, 1, 3, 4, 5, 6, 6, 5, 7};
    GLuint ebo;
    gl_GenBuffers(1, &ebo);
    gl_BindBuffer(GL_ELEMENT_ARRAY_BUFFER, ebo);
    gl_BufferData(GL_ELEMENT_ARRAY_BUFFER, sizeof(indices), indices, GL_STATIC_DRAW);
    gl_VertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, sizeof(struct vertex),
                           (const void*)(PREFIX_BYTES + 8 * sizeof(struct vertex)));
    gl_VertexAttribPointer(1, 4, GL_UNSIGNED_BYTE, GL_TRUE, sizeof(struct vertex),
                           (const void*)(PREFIX_BYTES + 8 * sizeof(struct vertex) + 8));
    gl_Enable(GL_BLEND);
    gl_BlendFunc(GL_ZERO, GL_ZERO);
    gl_DrawElements(GL_TRIANGLES, 12, GL_UNSIGNED_SHORT, (const void*)(6 * sizeof(GLushort)));
    gl_Disable(GL_BLEND);
    gl_VertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, sizeof(struct vertex), (const void*)PREFIX_BYTES);
    gl_VertexAttribPointer(1, 4, GL_UNSIGNED_BYTE, GL_TRUE, sizeof(struct vertex), (const void*)(PREFIX_BYTES + 8));
    gl_DrawArrays(GL_TRIANGLE_STRIP, 20, 4);
    gl_DrawArrays(GL_TRIANGLE_STRIP, 16, 4);
    CHECK(gl_GetError() == GL_NO_ERROR && wait_fence(PG(21, surface)));

    int reader = PG(2, 0, 0, 3, 0), dstfd = open("/dev/podish-angle-webgpu", O_RDWR);
    uint32_t dstalloc[6] = {1, 1, 0, W, H, 1};
    CHECK(reader > 0 && dstfd >= 0 && ioctl(dstfd, 0xc0185049ul, dstalloc) == 0);
    int dst = PG(18, W, H);
    CHECK(dst > 0 && PG(19, dst, dstfd) == 0 && PG(6, reader, dst, dst) == 0);
    int image = PG(20, fd);
    CHECK(image > 0);
    GLuint texture;
    gl_GenTextures(1, &texture);
    gl_BindTexture(GL_TEXTURE_EXTERNAL_OES, texture);
    gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    CHECK(PG(16, GL_TEXTURE_EXTERNAL_OES, image) == 0);
    const GLchar* sample_sources[2] = {
        "#version 300 es\nlayout(location=0) in vec2 p; out vec2 uv;"
        "void main(){uv=(p+1.)*.5;gl_Position=vec4(p,0.,1.);}",
        "#version 300 es\n#extension GL_OES_EGL_image_external_essl3 : require\n"
        "precision mediump float; in vec2 uv; uniform samplerExternalOES t; out vec4 pixel;"
        "void main(){pixel=texture(t,uv);}"};
    GLuint sample = gl_CreateProgram();
    for (int i = 0; i < 2; ++i) {
        GLuint shader = gl_CreateShader(i ? GL_FRAGMENT_SHADER : GL_VERTEX_SHADER);
        gl_ShaderSource(shader, 1, &sample_sources[i], NULL);
        gl_CompileShader(shader);
        GLint ok = 0;
        gl_GetShaderiv(shader, GL_COMPILE_STATUS, &ok);
        CHECK(ok);
        gl_AttachShader(sample, shader);
    }
    gl_LinkProgram(sample);
    gl_GetProgramiv(sample, GL_LINK_STATUS, &linked);
    CHECK(linked);
    gl_UseProgram(sample);
    gl_Uniform1i(gl_GetUniformLocation(sample, "t"), 0);
    const GLfloat triangle[] = {-1, -1, 3, -1, -1, 3};
    GLuint reader_vertices;
    gl_GenBuffers(1, &reader_vertices);
    gl_BindBuffer(GL_ARRAY_BUFFER, reader_vertices);
    gl_BufferData(GL_ARRAY_BUFFER, sizeof(triangle), triangle, GL_STATIC_DRAW);
    gl_VertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, NULL);
    gl_EnableVertexAttribArray(0);
    gl_Viewport(0, 0, W, H);
    gl_DrawArrays(GL_TRIANGLES, 0, 3);
    gl_ReadPixels(20, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, left);
    gl_ReadPixels(76, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, right);
    gl_ReadPixels(48, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, center);
    gl_ReadPixels(48, 4, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, outside);
    // The native window EGLImage is sampled in top-row-first image
    // coordinates; the independent reader's GL readback is bottom-up.
    GLubyte src_control[4] = {0}, opposite_control[4] = {0};
    gl_ReadPixels(48, 12, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, src_control);
    gl_ReadPixels(48, 52, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, opposite_control);
    error = gl_GetError();
    printf("FENCED_READER CLEAR=%u,%u,%u,%u SRC=%u,%u,%u,%u CENTER=%u,%u,%u,%u OUTSIDE=%u,%u,%u,%u GL error=%#x\n",
           left[0], left[1], left[2], left[3], right[0], right[1], right[2], right[3], center[0], center[1], center[2],
           center[3], outside[0], outside[1], outside[2], outside[3], error);
    printf("SRC_IMAGE_CONTROL=%u,%u,%u,%u OPPOSITE=%u,%u,%u,%u\n", src_control[0], src_control[1], src_control[2],
           src_control[3], opposite_control[0], opposite_control[1], opposite_control[2], opposite_control[3]);
    CHECK(error == GL_NO_ERROR && !memcmp(left, transparent, 4) && !memcmp(right, transparent, 4) &&
          !memcmp(center, green, 4) && !memcmp(outside, tag2, 4) && !memcmp(src_control, transparent, 4) &&
          !memcmp(opposite_control, tag2, 4));
    CHECK(wait_fence(PG(21, dst)));
    uint32_t present[6] = {1, 5, 0, 0, 0, 0};
    CHECK(ioctl(dstfd, 0xc0185049ul, present) == 0 && wait_fence((int)present[2]));
    CHECK(PG(6, 0, 0, 0) == 0 && PG(14, image) == 0 && PG(5, dst) == 0 && PG(5, surface) == 0 && PG(3, ctx) == 0 &&
          PG(3, reader) == 0);
    close(dstfd);
    close(fd);
    dlclose(library);
    puts("PASS: actual batched interleaved CLEAR and transparent SRC rectangles");
    return 0;
}
