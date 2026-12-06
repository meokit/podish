// Bionic loader + generated core GLES entry points. Deliberately bypasses
// EGL platform glue to test the embedded library against BrowserAngleGles.
#include <GLES3/gl3.h>
#include <poll.h>
#include <stddef.h>
#include <stdint.h>

#ifndef PODISH_GLES_STATIC_TEST_LOADER
extern void* dlopen(const char*, int);
extern void* dlsym(void*, const char*);
extern const char* dlerror(void);
extern int dlclose(void*);
extern long write(int, const void*, unsigned long);
extern int open(const char*, int, ...);
extern int ioctl(int, unsigned long, ...);
extern int close(int);
#else
#include "generated-gles-static-loader.h"
#include <sys/ioctl.h>
#endif

static void line(const char* value) {
    if (!value)
        return;
    size_t length = 0;
    while (value[length])
        ++length;
    write(1, value, length);
    write(1, "\n", 1);
}

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            line("FAIL: " #x);                                                                                         \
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
#ifdef PODISH_GLES_STATIC_TEST_LOADER
    line("generated GLES: starting static Bionic ELF fixture");
#else
    line("generated GLES: starting Bionic probe");
#endif
    void* library = dlopen("/run/podish-gles-generated/libGLES_podish_thunks.so", 2);
    if (!library) {
        line(dlerror());
        return 1;
    }
    pg_call_type call = (pg_call_type)dlsym(library, "pg_call");
    pg_proc_type proc = (pg_proc_type)dlsym(library, "pg_get_gl_proc");
    line("generated GLES: library loaded");
    CHECK(call && proc && !proc("glNotAPodishFunction"));
    CHECK(proc("glClearColor") == dlsym(library, "glClearColor"));
    uint32_t renderable = 0, presentation = 0;
    CHECK(PG(1, 2, (uintptr_t)&renderable, 0, 0, (uintptr_t)&presentation, 0, 1) == 2 && (renderable & 0x40) &&
          (presentation & 8));
    line("generated GLES: ABI negotiated");
    int context = PG(2, 0, 0, 3, 0);
    CHECK(context > 0);
    int fd = open("/dev/podish-angle-webgpu", 0x80002);
    uint32_t allocate[6] = {1, 1, 0, 128, 128, 1};
    CHECK(fd >= 0 && ioctl(fd, 0xc0185049ul, allocate) == 0);
    int surface = PG(18, 128, 128);
    CHECK(surface > 0 && PG(19, surface, fd) == 0);
    CHECK(PG(6, context, surface, surface) == 0);
    line("generated GLES: context current");
    LOAD(PFNGLGETSTRINGPROC, GetString);
    LOAD(PFNGLGETSTRINGIPROC, GetStringi);
    LOAD(PFNGLGETINTEGERVPROC, GetIntegerv);
    LOAD(PFNGLGETERRORPROC, GetError);
    LOAD(PFNGLFINISHPROC, Finish);
    const GLubyte* vendor = gl_GetString(GL_VENDOR);
    const GLubyte* renderer = gl_GetString(GL_RENDERER);
    const GLubyte* version = gl_GetString(GL_VERSION);
    CHECK(vendor && renderer && version && *renderer && *version);
    CHECK(vendor == gl_GetString(GL_VENDOR) && renderer == gl_GetString(GL_RENDERER));
    line((const char*)renderer);
    line((const char*)version);
    GLint major = 0, extensionCount = 0;
    gl_GetIntegerv(GL_MAJOR_VERSION, &major);
    gl_GetIntegerv(GL_NUM_EXTENSIONS, &extensionCount);
    CHECK(major == 3 && extensionCount > 0);
    const GLubyte* extension = gl_GetStringi(GL_EXTENSIONS, 0);
    CHECK(extension && *extension && extension == gl_GetStringi(GL_EXTENSIONS, 0));
    CHECK(gl_GetError() == GL_NO_ERROR);

    // Float register values, 64-bit pointers and size values, boolean return
    // and an AAPCS64 stack-spilled ninth integer argument (TexImage2D).
    LOAD(PFNGLGENBUFFERSPROC, GenBuffers);
    LOAD(PFNGLBINDBUFFERPROC, BindBuffer);
    LOAD(PFNGLBUFFERDATAPROC, BufferData);
    LOAD(PFNGLBUFFERSUBDATAPROC, BufferSubData);
    LOAD(PFNGLISBUFFERPROC, IsBuffer);
    LOAD(PFNGLDELETEBUFFERSPROC, DeleteBuffers);
    GLuint buffer = 0, data[4] = {1, 2, 3, 4};
    gl_GenBuffers(1, &buffer);
    CHECK(buffer);
    gl_BindBuffer(GL_ARRAY_BUFFER, buffer);
    gl_BufferData(GL_ARRAY_BUFFER, sizeof(data), data, GL_STATIC_DRAW);
    gl_BufferSubData(GL_ARRAY_BUFFER, 4, 4, data);
    CHECK(gl_IsBuffer(buffer) == GL_TRUE && gl_GetError() == GL_NO_ERROR);
    gl_DeleteBuffers(1, &buffer);

    LOAD(PFNGLGENTEXTURESPROC, GenTextures);
    LOAD(PFNGLBINDTEXTUREPROC, BindTexture);
    LOAD(PFNGLTEXIMAGE2DPROC, TexImage2D);
    LOAD(PFNGLDELETETEXTURESPROC, DeleteTextures);
    GLuint texture = 0;
    uint8_t pixels[4] = {1, 2, 3, 255};
    gl_GenTextures(1, &texture);
    CHECK(texture);
    gl_BindTexture(GL_TEXTURE_2D, texture);
    gl_TexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    CHECK(gl_GetError() == GL_NO_ERROR);
    gl_DeleteTextures(1, &texture);

    LOAD(PFNGLCREATESHADERPROC, CreateShader);
    LOAD(PFNGLSHADERSOURCEPROC, ShaderSource);
    LOAD(PFNGLCOMPILESHADERPROC, CompileShader);
    LOAD(PFNGLGETSHADERIVPROC, GetShaderiv);
    LOAD(PFNGLCREATEPROGRAMPROC, CreateProgram);
    LOAD(PFNGLATTACHSHADERPROC, AttachShader);
    LOAD(PFNGLLINKPROGRAMPROC, LinkProgram);
    LOAD(PFNGLGETPROGRAMIVPROC, GetProgramiv);
    LOAD(PFNGLUSEPROGRAMPROC, UseProgram);
    LOAD(PFNGLVIEWPORTPROC, Viewport);
    LOAD(PFNGLCLEARCOLORPROC, ClearColor);
    LOAD(PFNGLCLEARPROC, Clear);
    LOAD(PFNGLDRAWARRAYSPROC, DrawArrays);
    LOAD(PFNGLDELETESHADERPROC, DeleteShader);
    LOAD(PFNGLDELETEPROGRAMPROC, DeleteProgram);
    const GLchar* vert = "#version 300 es\n"
                         "void main(){vec2 p[3]=vec2[3](vec2(-0.75,-0.75),vec2(0.75,-0.75),vec2(0,0.75));"
                         "gl_Position=vec4(p[gl_VertexID],0,1);}";
    const GLchar* frag = "#version 300 es\nprecision mediump float;out vec4 color;"
                         "void main(){color=vec4(1,0,0,1);}";
    GLuint vertex = gl_CreateShader(GL_VERTEX_SHADER), fragment = gl_CreateShader(GL_FRAGMENT_SHADER);
    CHECK(vertex && fragment);
    gl_ShaderSource(vertex, 1, &vert, NULL);
    gl_ShaderSource(fragment, 1, &frag, NULL);
    gl_CompileShader(vertex);
    gl_CompileShader(fragment);
    GLint compiled = 0;
    gl_GetShaderiv(vertex, GL_COMPILE_STATUS, &compiled);
    CHECK(compiled);
    gl_GetShaderiv(fragment, GL_COMPILE_STATUS, &compiled);
    CHECK(compiled);
    GLuint program = gl_CreateProgram();
    CHECK(program);
    gl_AttachShader(program, vertex);
    gl_AttachShader(program, fragment);
    gl_LinkProgram(program);
    gl_GetProgramiv(program, GL_LINK_STATUS, &compiled);
    CHECK(compiled);
    gl_UseProgram(program);
    gl_Viewport(0, 0, 128, 128);
    gl_ClearColor(0.125f, 0.25f, 0.5f, 1.0f);
    gl_Clear(GL_COLOR_BUFFER_BIT);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
    LOAD(PFNGLPIXELSTOREIPROC, PixelStorei);
    GLubyte readback[64];
    for (int i = 0; i < 64; ++i)
        readback[i] = 0xa5;
    gl_PixelStorei(GL_PACK_ALIGNMENT, 8);
    gl_PixelStorei(GL_PACK_ROW_LENGTH, 3);
    gl_PixelStorei(GL_PACK_SKIP_ROWS, 1);
    gl_PixelStorei(GL_PACK_SKIP_PIXELS, 1);
    gl_ReadPixels(0, 0, 2, 2, GL_RGBA, GL_UNSIGNED_BYTE, readback);
    CHECK(gl_GetError() == GL_NO_ERROR);
    for (int i = 0; i < 64; ++i) {
        int pixel = (i >= 20 && i < 28) || (i >= 36 && i < 44);
        const GLubyte rgba[4] = {32, 64, 128, 255};
        CHECK(readback[i] == (pixel ? rgba[i % 4] : 0xa5));
    }
    gl_PixelStorei(GL_PACK_ALIGNMENT, 4);
    gl_PixelStorei(GL_PACK_ROW_LENGTH, 0);
    gl_PixelStorei(GL_PACK_SKIP_ROWS, 0);
    gl_PixelStorei(GL_PACK_SKIP_PIXELS, 0);
    line("PASS: actual GLES3 RGBA readback with pack row length and skips");
    LOAD(PFNGLMAPBUFFERRANGEPROC, MapBufferRange);
    LOAD(PFNGLUNMAPBUFFERPROC, UnmapBuffer);
    GLuint pack = 0;
    gl_GenBuffers(1, &pack);
    gl_BindBuffer(GL_PIXEL_PACK_BUFFER, pack);
    gl_BufferData(GL_PIXEL_PACK_BUFFER, 16, readback + 44, GL_STREAM_READ);
    gl_ReadPixels(0, 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, (void*)(uintptr_t)4);
    // The pinned WebGPU framebuffer backend has no pack-buffer readback.
    // Require truthful rejection; ordinary client-memory readback above
    // remains supported. Do not run the unimplemented backend operation.
    CHECK(gl_GetError() == GL_INVALID_OPERATION);
    const GLubyte* packed = gl_MapBufferRange(GL_PIXEL_PACK_BUFFER, 0, 16, GL_MAP_READ_BIT);
    CHECK(packed);
    for (int i = 0; i < 16; ++i) {
        CHECK(packed[i] == 0xa5);
    }
    CHECK(gl_UnmapBuffer(GL_PIXEL_PACK_BUFFER) == GL_TRUE);
    gl_BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
    gl_DeleteBuffers(1, &pack);
    line("PASS: unsupported GLES3 pack-buffer request reports GL error without modifying buffer");
    gl_DrawArrays(GL_TRIANGLES, 0, 3);
    CHECK(gl_GetError() == GL_NO_ERROR);
    gl_Finish(); // actual queue completion, not merely ANGLE command acceptance
    CHECK(gl_GetError() == GL_NO_ERROR);
    line("PASS: generated glFinish waited for WebGPU queue retirement");
    line("generated GLES: submitting queue fence");
    int fence = PG(24);
    CHECK(fence >= 0 && PG(25, fence) == 1);
    line("generated GLES: received queue fence");
    struct pollfd complete = {.fd = fence, .events = POLLIN};
    CHECK(poll(&complete, 1, 3000) == 1 && (complete.revents & POLLIN) && !(complete.revents & POLLERR));
    int other = PG(24);
    CHECK(other >= 0);
    uint32_t merge[12] = {0};
    merge[8] = (uint32_t)other;
    CHECK(ioctl(fence, 0xc0303e03ul, merge) == 0);
    close(other);
    close(fence);
    complete.fd = (int)merge[9];
    CHECK(complete.fd >= 0 && PG(25, complete.fd) == 1);
    CHECK(poll(&complete, 1, 3000) == 1 && (complete.revents & POLLIN) && !(complete.revents & POLLERR));
    close(complete.fd);
    line("generated GLES: submitting window fence");
    fence = PG(21, surface);
    CHECK(fence >= 0 && PG(25, fence) == 1);
    complete.fd = fence;
    CHECK(poll(&complete, 1, 3000) == 1 && (complete.revents & POLLIN) && !(complete.revents & POLLERR));
    close(fence);
    line("generated GLES: submitting canvas fence");
    uint32_t present[6] = {1, 5, 0, 0, 0, 0};
    CHECK(ioctl(fd, 0xc0185049ul, present) == 0);
    complete.fd = (int)present[2];
    CHECK(complete.fd >= 0 && PG(25, complete.fd) == 1);
    CHECK(poll(&complete, 1, 3000) == 1 && (complete.revents & POLLIN) && !(complete.revents & POLLERR));
    close(complete.fd);
    line("PASS: WebGPU queue Promise fences for GL, window and canvas retirement");
    gl_DeleteProgram(program);
    gl_DeleteShader(vertex);
    gl_DeleteShader(fragment);
    CHECK(PG(6, 0, 0, 0) == 0 && PG(5, surface) == 0 && PG(3, context) == 0);
    close(fd);
    dlclose(library);
    line("PASS: generated AArch64 GLES3 Bionic/WebGPU draw and presentation");
    return 0;
}
