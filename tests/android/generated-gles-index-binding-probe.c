// Normal drawArrays-followed-by-drawElements after a render-pass boundary.
// The same EBO and index format stay bound; no special inputs.
#include "generated-gles-static-loader.h"
#include <GLES3/gl3.h>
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

static int wait_fence(int fence) {
    struct pollfd p = {.fd = fence, .events = POLLIN};
    int ok = fence >= 0 && poll(&p, 1, 3000) == 1 && (p.revents & POLLIN) && !(p.revents & POLLERR);
    if (fence >= 0)
        close(fence);
    return ok;
}

int main(void) {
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
    uint32_t allocate[6] = {1, 1, 0, 96, 64, 1};
    CHECK(ctx > 0 && fd >= 0 && ioctl(fd, 0xc0185049ul, allocate) == 0);
    int surface = PG(18, 96, 64);
    CHECK(surface > 0 && PG(19, surface, fd) == 0 && PG(6, ctx, surface, surface) == 0);
    LOAD(PFNGLGETERRORPROC, GetError);
    LOAD(PFNGLCLEARCOLORPROC, ClearColor);
    LOAD(PFNGLCLEARPROC, Clear);
    LOAD(PFNGLVIEWPORTPROC, Viewport);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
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
    LOAD(PFNGLGETUNIFORMLOCATIONPROC, GetUniformLocation);
    LOAD(PFNGLUNIFORM4FPROC, Uniform4f);
    LOAD(PFNGLFLUSHPROC, Flush);
    LOAD(PFNGLGENBUFFERSPROC, GenBuffers);
    LOAD(PFNGLBINDBUFFERPROC, BindBuffer);
    LOAD(PFNGLBUFFERDATAPROC, BufferData);
    LOAD(PFNGLVERTEXATTRIBPOINTERPROC, VertexAttribPointer);
    LOAD(PFNGLENABLEVERTEXATTRIBARRAYPROC, EnableVertexAttribArray);
    const GLchar* code[2] = {"#version 300 es\nlayout(location=0) in vec2 p; void main(){gl_Position=vec4(p,0.,1.);}",
                             "#version 300 es\nprecision mediump float; uniform vec4 color; out vec4 pixel;"
                             "void main(){pixel=color;}"};
    GLuint program = gl_CreateProgram();
    for (int i = 0; i < 2; ++i) {
        GLuint shader = gl_CreateShader(i ? GL_FRAGMENT_SHADER : GL_VERTEX_SHADER);
        gl_ShaderSource(shader, 1, &code[i], NULL);
        gl_CompileShader(shader);
        GLint ok = 0;
        gl_GetShaderiv(shader, GL_COMPILE_STATUS, &ok);
        CHECK(ok);
        gl_AttachShader(program, shader);
    }
    gl_LinkProgram(program);
    GLint linked = 0;
    gl_GetProgramiv(program, GL_LINK_STATUS, &linked);
    CHECK(linked);
    gl_UseProgram(program);
    GLint color = gl_GetUniformLocation(program, "color");
    CHECK(color >= 0);
    const GLfloat vertices[] = {-1, -1, -1, 1, 0, -1, 0, 1, 0, -1, 0, 1, 1, -1, 1, 1};
    const GLushort elements[] = {4, 5, 6, 6, 5, 7};
    GLuint buffers[2];
    gl_GenBuffers(2, buffers);
    gl_BindBuffer(GL_ARRAY_BUFFER, buffers[0]);
    gl_BufferData(GL_ARRAY_BUFFER, sizeof(vertices), vertices, GL_STATIC_DRAW);
    gl_VertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, NULL);
    gl_EnableVertexAttribArray(0);
    gl_BindBuffer(GL_ELEMENT_ARRAY_BUFFER, buffers[1]);
    gl_BufferData(GL_ELEMENT_ARRAY_BUFFER, sizeof(elements), elements, GL_STATIC_DRAW);
    gl_Viewport(0, 0, 96, 64);
    gl_ClearColor(0, 0, 0, 1);
    gl_Clear(GL_COLOR_BUFFER_BIT);
    gl_Uniform4f(color, 1, 1, 1, 1);
    gl_DrawElements(GL_TRIANGLES, 6, GL_UNSIGNED_SHORT, NULL);
    gl_Flush(); // End the first pass, preserving the same GL EBO binding.

    // The next render pass begins with a nonindexed draw. The subsequent
    // indexed draw has the same type/buffer and must actually bind it.
    gl_Clear(GL_COLOR_BUFFER_BIT);
    gl_Uniform4f(color, 37.f / 255, 173.f / 255, 91.f / 255, 1);
    gl_DrawArrays(GL_TRIANGLE_STRIP, 0, 4);
    gl_Uniform4f(color, 220.f / 255, 56.f / 255, 144.f / 255, 1);
    gl_DrawElements(GL_TRIANGLES, 6, GL_UNSIGNED_SHORT, NULL);
    GLubyte left[4] = {0}, right[4] = {0};
    gl_ReadPixels(24, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, left);
    gl_ReadPixels(72, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, right);
    GLenum error = gl_GetError();
    printf("INDEX_REBIND left=%u,%u,%u,%u right=%u,%u,%u,%u GL error=%#x\n", left[0], left[1], left[2], left[3],
           right[0], right[1], right[2], right[3], error);
    const GLubyte green[] = {37, 173, 91, 255}, pink[] = {220, 56, 144, 255};
    CHECK(error == GL_NO_ERROR && !memcmp(left, green, 4) && !memcmp(right, pink, 4));
    CHECK(wait_fence(PG(21, surface)));
    uint32_t present[6] = {1, 5, 0, 0, 0, 0};
    CHECK(ioctl(fd, 0xc0185049ul, present) == 0 && wait_fence((int)present[2]));
    CHECK(PG(6, 0, 0, 0) == 0 && PG(5, surface) == 0 && PG(3, ctx) == 0);
    close(fd);
    dlclose(library);
    puts("PASS: actual deferred EBO binding survives a nonindexed draw");
    return 0;
}
