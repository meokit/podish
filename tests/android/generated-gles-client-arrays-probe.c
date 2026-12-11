// Real generated AArch64 GLES2 client arrays on Browser ANGLE/WebGPU.
#include "generated-gles-static-loader.h"
#include <GLES3/gl3.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#ifndef MAP_FIXED_NOREPLACE
#define MAP_FIXED_NOREPLACE 0x100000
#endif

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
    int context = PG(2, 0, 0, 2, 0);
    int fd = open("/dev/podish-angle-webgpu", 0x80002);
    uint32_t allocate[6] = {1, 1, 0, 128, 128, 1};
    CHECK(context > 0 && fd >= 0 && ioctl(fd, 0xc0185049ul, allocate) == 0);
    int surface = PG(18, 128, 128);
    CHECK(surface > 0 && PG(19, surface, fd) == 0 && PG(6, context, surface, surface) == 0);
    LOAD(PFNGLGETERRORPROC, GetError);
    LOAD(PFNGLCREATESHADERPROC, CreateShader);
    LOAD(PFNGLSHADERSOURCEPROC, ShaderSource);
    LOAD(PFNGLCOMPILESHADERPROC, CompileShader);
    LOAD(PFNGLGETSHADERIVPROC, GetShaderiv);
    LOAD(PFNGLCREATEPROGRAMPROC, CreateProgram);
    LOAD(PFNGLATTACHSHADERPROC, AttachShader);
    LOAD(PFNGLBINDATTRIBLOCATIONPROC, BindAttribLocation);
    LOAD(PFNGLLINKPROGRAMPROC, LinkProgram);
    LOAD(PFNGLGETPROGRAMIVPROC, GetProgramiv);
    LOAD(PFNGLUSEPROGRAMPROC, UseProgram);
    LOAD(PFNGLVIEWPORTPROC, Viewport);
    LOAD(PFNGLCLEARCOLORPROC, ClearColor);
    LOAD(PFNGLCLEARPROC, Clear);
    LOAD(PFNGLGENBUFFERSPROC, GenBuffers);
    LOAD(PFNGLBINDBUFFERPROC, BindBuffer);
    LOAD(PFNGLBUFFERDATAPROC, BufferData);
    LOAD(PFNGLBUFFERSUBDATAPROC, BufferSubData);
    LOAD(PFNGLVERTEXATTRIBPOINTERPROC, VertexAttribPointer);
    LOAD(PFNGLENABLEVERTEXATTRIBARRAYPROC, EnableVertexAttribArray);
    LOAD(PFNGLGETVERTEXATTRIBPOINTERVPROC, GetVertexAttribPointerv);
    LOAD(PFNGLGETINTEGERVPROC, GetIntegerv);
    LOAD(PFNGLDRAWARRAYSPROC, DrawArrays);
    LOAD(PFNGLDRAWELEMENTSPROC, DrawElements);
    LOAD(PFNGLFINISHPROC, Finish);
    const GLchar* vs = "attribute vec2 position; attribute vec2 color; varying vec2 v;"
                       "void main(){gl_Position=vec4(position,0,1);v=color;}";
    const GLchar* fs = "precision mediump float; varying vec2 v;"
                       "void main(){gl_FragColor=vec4(v,0,1);}";
    GLuint v = gl_CreateShader(GL_VERTEX_SHADER), f = gl_CreateShader(GL_FRAGMENT_SHADER);
    gl_ShaderSource(v, 1, &vs, NULL);
    gl_ShaderSource(f, 1, &fs, NULL);
    gl_CompileShader(v);
    gl_CompileShader(f);
    GLint ok = 0;
    gl_GetShaderiv(v, GL_COMPILE_STATUS, &ok);
    CHECK(ok);
    gl_GetShaderiv(f, GL_COMPILE_STATUS, &ok);
    CHECK(ok);
    GLuint program = gl_CreateProgram();
    gl_AttachShader(program, v);
    gl_AttachShader(program, f);
    gl_BindAttribLocation(program, 0, "position");
    gl_BindAttribLocation(program, 1, "color");
    gl_LinkProgram(program);
    gl_GetProgramiv(program, GL_LINK_STATUS, &ok);
    CHECK(ok);
    gl_UseProgram(program);
    gl_Viewport(0, 0, 128, 128);
    gl_ClearColor(0.125f, 0.25f, 0.5f, 1);
    gl_Clear(GL_COLOR_BUFFER_BIT);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
    LOAD(PFNGLPIXELSTOREIPROC, PixelStorei);
    // Valid GLES2 output with a padded row; preserve the padding.
    GLubyte readback[16];
    memset(readback, 0xa5, sizeof(readback));
    gl_PixelStorei(GL_PACK_ALIGNMENT, 8);
    gl_ReadPixels(0, 0, 1, 2, GL_RGBA, GL_UNSIGNED_BYTE, readback);
    CHECK(gl_GetError() == GL_NO_ERROR);
    for (int row = 0; row < 2; ++row) {
        CHECK(readback[row * 8] == 32 && readback[row * 8 + 1] == 64 && readback[row * 8 + 2] == 128 &&
              readback[row * 8 + 3] == 255);
        for (int i = 4; i < 8; ++i)
            CHECK(readback[row * 8 + i] == 0xa5);
    }
    gl_PixelStorei(GL_PACK_ALIGNMENT, 4);
    puts("PASS: actual GLES2 RGBA readback with pack alignment");

    // Client arrays use two interleaved attributes and a high guest address,
    // like game-generated font quads. Deliberately use sparse EBO indices:
    // max index 5 is not the count (3).
    const GLfloat initial[] = {-1, -1, 1,  0, 0, -1, 1,   0,  -.5, 1, 1,  0,  0, -1, 0, 1, 1, -1,
                               0,  1,  .5, 1, 0, 1,  -.2, .5, 1,   1, .2, .5, 1, 1,  0, 1, 1, 1};
    GLfloat* vertices = mmap((void*)(uintptr_t)UINT64_C(0x100020000), 4096, PROT_READ | PROT_WRITE,
                             MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    CHECK(vertices != MAP_FAILED && (uintptr_t)vertices > UINT32_MAX);
    memcpy(vertices, initial, sizeof(initial));
    GLuint buffers[2] = {0};
    gl_GenBuffers(2, buffers);
    gl_BindBuffer(GL_ARRAY_BUFFER, 0);
    gl_VertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 16, vertices);
    gl_VertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, 16, vertices + 2);
    gl_EnableVertexAttribArray(0);
    gl_EnableVertexAttribArray(1);
    CHECK(gl_GetError() == GL_NO_ERROR);
    void* pointer = NULL;
    gl_GetVertexAttribPointerv(1, GL_VERTEX_ATTRIB_ARRAY_POINTER, &pointer);
    CHECK(pointer == vertices + 2);
    // Changing the global binding must not overwrite saved client pointers.
    gl_BindBuffer(GL_ARRAY_BUFFER, buffers[0]);
    gl_BufferData(GL_ARRAY_BUFFER, 16, NULL, GL_STATIC_DRAW);
    gl_DrawArrays(GL_TRIANGLES, 0, 3);
    CHECK(gl_GetError() == GL_NO_ERROR);
    GLushort ebo[] = {0, 1, 2};
    gl_BindBuffer(GL_ELEMENT_ARRAY_BUFFER, buffers[1]);
    gl_BufferData(GL_ELEMENT_ARRAY_BUFFER, sizeof(ebo), ebo, GL_DYNAMIC_DRAW);
    GLushort sparse[] = {3, 4, 5};
    gl_BufferSubData(GL_ELEMENT_ARRAY_BUFFER, 0, sizeof(sparse), sparse);
    gl_DrawElements(GL_TRIANGLES, 3, GL_UNSIGNED_SHORT, 0);
    CHECK(gl_GetError() == GL_NO_ERROR);
    GLint bound = 0;
    gl_GetIntegerv(GL_ARRAY_BUFFER_BINDING, &bound);
    CHECK(bound == (GLint)buffers[0]);
    gl_GetIntegerv(GL_ELEMENT_ARRAY_BUFFER_BINDING, &bound);
    CHECK(bound == (GLint)buffers[1]);
    // Reject a draw whose actual EBO range is outside its allocation.
    gl_DrawElements(GL_TRIANGLES, 4, GL_UNSIGNED_SHORT, 0);
    CHECK(gl_GetError() == GL_INVALID_OPERATION);
    // The non-buffered index path draws a distinct small yellow triangle.
    // It must not hide a broken right-hand buffered-index draw.
    gl_BindBuffer(GL_ELEMENT_ARRAY_BUFFER, 0);
    GLushort client_indices[] = {6, 7, 8};
    gl_DrawElements(GL_TRIANGLES, 3, GL_UNSIGNED_SHORT, client_indices);
    CHECK(gl_GetError() == GL_NO_ERROR);
    gl_Finish();
    CHECK(gl_GetError() == GL_NO_ERROR);
    int fence = PG(21, surface);
    struct pollfd wait = {.fd = fence, .events = POLLIN};
    CHECK(fence >= 0 && poll(&wait, 1, 3000) == 1 && (wait.revents & POLLIN) && !(wait.revents & POLLERR));
    close(fence);
    uint32_t present[6] = {1, 5, 0, 0, 0, 0};
    CHECK(ioctl(fd, 0xc0185049ul, present) == 0);
    wait.fd = (int)present[2];
    CHECK(wait.fd >= 0 && poll(&wait, 1, 3000) == 1 && (wait.revents & POLLIN) && !(wait.revents & POLLERR));
    close(wait.fd);
    CHECK(PG(6, 0, 0, 0) == 0 && PG(5, surface) == 0 && PG(3, context) == 0);
    close(fd);
    dlclose(library);
    CHECK(munmap(vertices, 4096) == 0);
    puts("PASS: GLES2 client arrays and real sparse EBO range on Browser WebGPU");
    return 0;
}
