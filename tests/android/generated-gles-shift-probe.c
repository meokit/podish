// Normal GLES3 unsigned/signed shift-count translation and actual pixels.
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
    LOAD(PFNGLGETSHADERINFOLOGPROC, GetShaderInfoLog);
    LOAD(PFNGLCREATEPROGRAMPROC, CreateProgram);
    LOAD(PFNGLATTACHSHADERPROC, AttachShader);
    LOAD(PFNGLLINKPROGRAMPROC, LinkProgram);
    LOAD(PFNGLGETPROGRAMIVPROC, GetProgramiv);
    LOAD(PFNGLUSEPROGRAMPROC, UseProgram);
    LOAD(PFNGLDRAWARRAYSPROC, DrawArrays);
    LOAD(PFNGLGETUNIFORMLOCATIONPROC, GetUniformLocation);
    LOAD(PFNGLUNIFORM1IPROC, Uniform1i);
    LOAD(PFNGLUNIFORM2IPROC, Uniform2i);
    LOAD(PFNGLUNIFORM2UIPROC, Uniform2ui);
    const GLchar* code[2] = {"#version 300 es\n"
                             "void main(){vec2 p=vec2(float((gl_VertexID<<1)&2),float(gl_VertexID&2));"
                             "gl_Position=vec4(p*2.-1.,0.,1.);}",
                             "#version 300 es\nprecision highp float; precision highp int;"
                             "uniform int shift; uniform ivec2 signedCounts; uniform uvec2 unsignedCounts;"
                             "out vec4 pixel; void main(){"
                             // Uniform counts ensure these operations are not constant-folded.
                             "int a=12; a>>=shift;"
                             "uint b=3u; b<<=shift;"
                             "ivec2 c=ivec2(12,20)>>shift;"
                             "uvec2 d=uvec2(3u,5u)<<signedCounts;"
                             "ivec2 e=ivec2(18,40)>>unsignedCounts;"
                             "ivec2 f=ivec2(3,5); f<<=shift;"
                             "int g=3; int h=(g<<=shift);"
                             "bool ok=a==6 && b==6u && all(equal(c,ivec2(6,10))) && all(equal(d,uvec2(6u,20u)))"
                             "&& all(equal(e,ivec2(9,10))) && all(equal(f,ivec2(6,10))) && g==6 && h==6;"
                             "pixel=ok?vec4(37./255.,173./255.,91./255.,1.):vec4(1.,0.,0.,1.);}"};
    GLuint program = gl_CreateProgram();
    for (int i = 0; i < 2; ++i) {
        GLuint shader = gl_CreateShader(i ? GL_FRAGMENT_SHADER : GL_VERTEX_SHADER);
        gl_ShaderSource(shader, 1, &code[i], NULL);
        gl_CompileShader(shader);
        GLint ok = 0;
        gl_GetShaderiv(shader, GL_COMPILE_STATUS, &ok);
        if (!ok) {
            char log[2048];
            gl_GetShaderInfoLog(shader, sizeof(log), NULL, log);
            printf("Shader compile: %s\n", log);
        }
        CHECK(ok);
        gl_AttachShader(program, shader);
    }
    gl_LinkProgram(program);
    GLint linked = 0;
    gl_GetProgramiv(program, GL_LINK_STATUS, &linked);
    CHECK(linked);
    gl_UseProgram(program);
    gl_Uniform1i(gl_GetUniformLocation(program, "shift"), 1);
    gl_Uniform2i(gl_GetUniformLocation(program, "signedCounts"), 1, 2);
    gl_Uniform2ui(gl_GetUniformLocation(program, "unsignedCounts"), 1, 2);
    gl_Viewport(0, 0, 96, 64);
    gl_ClearColor(0, 0, 0, 1);
    gl_Clear(GL_COLOR_BUFFER_BIT);
    gl_DrawArrays(GL_TRIANGLES, 0, 3);
    GLubyte pixels[4] = {0};
    gl_ReadPixels(48, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    GLenum error = gl_GetError();
    printf("SHIFT_PIXEL=%u,%u,%u,%u GL error=%#x\n", pixels[0], pixels[1], pixels[2], pixels[3], error);
    const GLubyte expected[4] = {37, 173, 91, 255};
    CHECK(error == GL_NO_ERROR && !memcmp(pixels, expected, 4));
    CHECK(wait_fence(PG(21, surface)));
    uint32_t present[6] = {1, 5, 0, 0, 0, 0};
    CHECK(ioctl(fd, 0xc0185049ul, present) == 0 && wait_fence((int)present[2]));
    CHECK(PG(6, 0, 0, 0) == 0 && PG(5, surface) == 0 && PG(3, ctx) == 0);
    close(fd);
    dlclose(library);
    puts("PASS: actual GLES3 scalar and vector signed/unsigned shifts");
    return 0;
}
