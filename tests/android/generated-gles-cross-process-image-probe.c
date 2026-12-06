// Ordinary shared graphics file descriptor inherited by a separately
// exec'd guest process; no shared GLES session or context.
#include "generated-gles-static-loader.h"
// clang-format off
#include <GLES3/gl3.h>
#include <GLES2/gl2ext.h>
// clang-format on
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/ioctl.h>
#include <sys/wait.h>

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
static int wait_fence(int fd) {
    struct pollfd p = {.fd = fd, .events = POLLIN};
    int ok = fd >= 0 && poll(&p, 1, 3000) == 1 && (p.revents & POLLIN) && !(p.revents & POLLERR);
    if (fd >= 0)
        close(fd);
    return ok;
}

int main(int argc, char** argv) {
    int consumer = argc == 4 && !strcmp(argv[1], "reader");
    void* lib = dlopen("/run/podish-gles-generated/libGLES_podish_thunks.so", 2);
    if (!lib) {
        puts(dlerror());
        return 1;
    }
    pg_call_type call = (pg_call_type)dlsym(lib, "pg_call");
    pg_proc_type proc = (pg_proc_type)dlsym(lib, "pg_get_gl_proc");
    CHECK(call && proc);
    uint32_t renderable = 0, presentation = 0;
    CHECK(PG(1, 2, (uintptr_t)&renderable, 0, 0, (uintptr_t)&presentation, 0, 1) == 2 && (presentation & 8));
    int ctx = PG(2, 0, 0, consumer ? 3 : 2, 0);
    CHECK(ctx > 0);
    int src, dst;
    if (consumer) {
        src = atoi(argv[2]);
        dst = atoi(argv[3]);
    } else {
        src = open("/dev/podish-angle-webgpu", O_RDWR);
        dst = open("/dev/podish-angle-webgpu", O_RDWR);
        uint32_t alloc[6] = {1, 1, 0, 96, 64, 1}, alloc2[6] = {1, 1, 0, 96, 64, 1};
        CHECK(src >= 0 && dst >= 0 && ioctl(src, 0xc0185049ul, alloc) == 0 && ioctl(dst, 0xc0185049ul, alloc2) == 0);
    }
    int surface = PG(18, 96, 64);
    CHECK(surface > 0 && PG(19, surface, consumer ? dst : src) == 0 && PG(6, ctx, surface, surface) == 0);
    LOAD(PFNGLGETERRORPROC, GetError);
    LOAD(PFNGLCLEARCOLORPROC, ClearColor);
    LOAD(PFNGLCLEARPROC, Clear);
    LOAD(PFNGLVIEWPORTPROC, Viewport);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
    const GLubyte expected[4] = {37, 173, 91, 255};
    GLubyte pixels[4] = {0};
    gl_Viewport(0, 0, 96, 64);
    if (!consumer) {
        gl_ClearColor(37 / 255.f, 173 / 255.f, 91 / 255.f, 1);
        gl_Clear(GL_COLOR_BUFFER_BIT);
        gl_ReadPixels(48, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
        CHECK(gl_GetError() == GL_NO_ERROR && !memcmp(expected, pixels, 4));
        CHECK(wait_fence(PG(21, surface)));
        puts("PASS: producer actual GPU color and fence");
        char srcarg[32], dstarg[32];
        snprintf(srcarg, sizeof(srcarg), "%d", src);
        snprintf(dstarg, sizeof(dstarg), "%d", dst);
        pid_t child = fork();
        CHECK(child >= 0);
        if (child == 0) {
            char* args[] = {"/init", "reader", srcarg, dstarg, NULL};
            execv("/init", args);
            _exit(2);
        }
        int status = 0;
        CHECK(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    } else {
        LOAD(PFNGLGENTEXTURESPROC, GenTextures);
        LOAD(PFNGLBINDTEXTUREPROC, BindTexture);
        LOAD(PFNGLTEXPARAMETERIPROC, TexParameteri);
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
        int image = PG(20, src);
        CHECK(image > 0);
        GLuint tex;
        gl_GenTextures(1, &tex);
        gl_BindTexture(GL_TEXTURE_EXTERNAL_OES, tex);
        gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
        gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
        gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        CHECK(PG(16, GL_TEXTURE_EXTERNAL_OES, image) == 0 && gl_GetError() == GL_NO_ERROR);
        const GLchar* vs = "#version 300 es\nout vec2 uv;void main(){vec2 "
                           "p[3]=vec2[3](vec2(-1.,-1.),vec2(3.,-1.),vec2(-1.,3.));gl_Position=vec4(p[gl_VertexID],0.,1."
                           ");uv=(p[gl_VertexID]+1.)*.5;}";
        const GLchar* fs =
            "#version 300 es\n#extension GL_OES_EGL_image_external_essl3 : require\nprecision mediump float;in vec2 "
            "uv;uniform samplerExternalOES t;out vec4 outColor;void main(){outColor=texture(t,uv);}";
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
        GLuint prog = gl_CreateProgram();
        gl_AttachShader(prog, v);
        gl_AttachShader(prog, f);
        gl_LinkProgram(prog);
        gl_GetProgramiv(prog, GL_LINK_STATUS, &ok);
        CHECK(ok);
        gl_UseProgram(prog);
        gl_ClearColor(0, 0, 0, 1);
        gl_Clear(GL_COLOR_BUFFER_BIT);
        gl_DrawArrays(GL_TRIANGLES, 0, 3);
        gl_ReadPixels(48, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
        printf("Separate process reader RGB %u,%u,%u alpha=%u\n", pixels[0], pixels[1], pixels[2], pixels[3]);
        CHECK(gl_GetError() == GL_NO_ERROR && !memcmp(expected, pixels, 4));
        CHECK(wait_fence(PG(21, surface)));
        uint32_t present[6] = {1, 5, 0, 0, 0, 0};
        CHECK(ioctl(dst, 0xc0185049ul, present) == 0 && wait_fence((int)present[2]));
        CHECK(PG(14, image) == 0);
    }
    CHECK(PG(6, 0, 0, 0) == 0 && PG(5, surface) == 0 && PG(3, ctx) == 0);
    close(src);
    close(dst);
    dlclose(lib);
    if (!consumer)
        puts("PASS: actual cross-process inherited graphics buffer EGLImage reader");
    return 0;
}
