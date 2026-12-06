// Normal producer and independent GLES3 reader share a real WebGPU
// gralloc-backed EGLImage, with ordinary queue fences between uses.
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
    int producer = PG(2, 0, 0, 2, 0), reader = PG(2, 0, 0, 3, 0);
    CHECK(producer > 0 && reader > 0);
    int source = open("/dev/podish-angle-webgpu", O_RDWR), destination = open("/dev/podish-angle-webgpu", O_RDWR);
    uint32_t allocate[6] = {1, 1, 0, 96, 64, 1};
    CHECK(source >= 0 && destination >= 0 && ioctl(source, 0xc0185049ul, allocate) == 0);
    uint32_t allocate2[6] = {1, 1, 0, 96, 64, 1};
    CHECK(ioctl(destination, 0xc0185049ul, allocate2) == 0);
    int src_surface = PG(18, 96, 64), dst_surface = PG(18, 96, 64);
    CHECK(src_surface > 0 && dst_surface > 0 && PG(19, src_surface, source) == 0 &&
          PG(19, dst_surface, destination) == 0);
    LOAD(PFNGLGETERRORPROC, GetError);
    LOAD(PFNGLCLEARCOLORPROC, ClearColor);
    LOAD(PFNGLCLEARPROC, Clear);
    LOAD(PFNGLENABLEPROC, Enable);
    LOAD(PFNGLDISABLEPROC, Disable);
    LOAD(PFNGLSCISSORPROC, Scissor);
    LOAD(PFNGLBLENDFUNCPROC, BlendFunc);
    LOAD(PFNGLBLENDFUNCSEPARATEPROC, BlendFuncSeparate);
    LOAD(PFNGLVIEWPORTPROC, Viewport);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
    LOAD(PFNGLGENBUFFERSPROC, GenBuffers);
    LOAD(PFNGLBINDBUFFERPROC, BindBuffer);
    LOAD(PFNGLBUFFERDATAPROC, BufferData);
    LOAD(PFNGLVERTEXATTRIBPOINTERPROC, VertexAttribPointer);
    LOAD(PFNGLENABLEVERTEXATTRIBARRAYPROC, EnableVertexAttribArray);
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
    LOAD(PFNGLGENTEXTURESPROC, GenTextures);
    LOAD(PFNGLBINDTEXTUREPROC, BindTexture);
    LOAD(PFNGLTEXPARAMETERIPROC, TexParameteri);
    LOAD(PFNGLDRAWARRAYSPROC, DrawArrays);
    LOAD(PFNGLGETUNIFORMLOCATIONPROC, GetUniformLocation);
    LOAD(PFNGLUNIFORM1IPROC, Uniform1i);
    int image = 0;
    GLuint texture = 0, program = 0;
    const GLubyte expected[4][4] = {{24, 180, 72, 255}, {220, 56, 144, 255}, {220, 56, 144, 255}, {220, 56, 144, 255}};
    const GLubyte transparent[4] = {0, 0, 0, 0}, blue[4] = {0, 0, 255, 255};
    for (int frame = 0; frame < 4; ++frame) {
        CHECK(PG(6, producer, src_surface, src_surface) == 0);
        gl_Viewport(0, 0, 96, 64);
        if (frame == 2) {
            gl_ClearColor(0, 0, 0, 0);
            gl_Clear(GL_COLOR_BUFFER_BIT);
            gl_Enable(GL_SCISSOR_TEST);
            gl_Scissor(48, 0, 48, 64);
        }
        gl_ClearColor(expected[frame][0] / 255.f, expected[frame][1] / 255.f, expected[frame][2] / 255.f, 1.f);
        gl_Clear(GL_COLOR_BUFFER_BIT);
        gl_Disable(GL_SCISSOR_TEST);
        if (frame == 3) {
            // Ordinary Canvas/PorterDuff CLEAR equivalent: draw with
            // zero source and destination factors over an opaque buffer.
            const GLchar* clearSources[2] = {"attribute vec2 p; void main(){gl_Position=vec4(p,0.,1.);}",
                                             "precision mediump float; void main(){gl_FragColor=vec4(1.);}"};
            GLuint clearShaders[2] = {gl_CreateShader(GL_VERTEX_SHADER), gl_CreateShader(GL_FRAGMENT_SHADER)};
            GLuint clearProgram = gl_CreateProgram();
            for (int i = 0; i < 2; ++i) {
                gl_ShaderSource(clearShaders[i], 1, &clearSources[i], NULL);
                gl_CompileShader(clearShaders[i]);
                GLint compiled = 0;
                gl_GetShaderiv(clearShaders[i], GL_COMPILE_STATUS, &compiled);
                CHECK(compiled);
                gl_AttachShader(clearProgram, clearShaders[i]);
            }
            gl_LinkProgram(clearProgram);
            GLint linked = 0;
            gl_GetProgramiv(clearProgram, GL_LINK_STATUS, &linked);
            CHECK(linked);
            gl_UseProgram(clearProgram);
            // The only active attribute is assigned by the linker.
            typedef GLint (*attrib_location_t)(GLuint, const GLchar*);
            LOAD(attrib_location_t, GetAttribLocation);
            GLint pos = gl_GetAttribLocation(clearProgram, "p");
            CHECK(pos >= 0);
            const GLfloat vertices[] = {-1, -1, 3, -1, -1, 3};
            GLuint vertex;
            gl_GenBuffers(1, &vertex);
            gl_BindBuffer(GL_ARRAY_BUFFER, vertex);
            gl_BufferData(GL_ARRAY_BUFFER, sizeof(vertices), vertices, GL_STATIC_DRAW);
            gl_VertexAttribPointer((GLuint)pos, 2, GL_FLOAT, GL_FALSE, 0, NULL);
            gl_EnableVertexAttribArray((GLuint)pos);
            gl_Enable(GL_SCISSOR_TEST);
            gl_Scissor(0, 0, 48, 64);
            gl_Enable(GL_BLEND);
            gl_BlendFuncSeparate(GL_ZERO, GL_ZERO, GL_ZERO, GL_ZERO);
            gl_DrawArrays(GL_TRIANGLES, 0, 3);
            gl_Disable(GL_BLEND);
            gl_Disable(GL_SCISSOR_TEST);
        }
        GLubyte pixels[4] = {0};
        gl_ReadPixels(72, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
        CHECK(gl_GetError() == GL_NO_ERROR && !memcmp(pixels, expected[frame], 4));
        if (frame >= 2) {
            gl_ReadPixels(24, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
            CHECK(gl_GetError() == GL_NO_ERROR && !memcmp(pixels, transparent, 4));
            puts("PASS: producer actual transparent hole");
        }
        CHECK(wait_fence(PG(21, src_surface)));
        printf("Producer frame %d true color %u,%u,%u\n", frame + 1, pixels[0], pixels[1], pixels[2]);

        CHECK(PG(6, reader, dst_surface, dst_surface) == 0);
        if (!program) {
            image = PG(20, source);
            CHECK(image > 0);
            gl_GenTextures(1, &texture);
            gl_BindTexture(GL_TEXTURE_EXTERNAL_OES, texture);
            gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
            gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
            gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
            gl_TexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
            CHECK(PG(16, GL_TEXTURE_EXTERNAL_OES, image) == 0 && gl_GetError() == GL_NO_ERROR);
            const GLchar* vs = "#version 300 es\nlayout(location=0) in vec2 p; out vec2 uv; void "
                               "main(){gl_Position=vec4(p,0.,1.);uv=(p+1.)*.5;}";
            const GLchar* fs =
                "#version 300 es\n#extension GL_OES_EGL_image_external_essl3 : require\nprecision mediump float; in "
                "vec2 uv; uniform samplerExternalOES t; out vec4 pixel; void main(){pixel=texture(t,uv);}";
            GLuint shaders[2] = {gl_CreateShader(GL_VERTEX_SHADER), gl_CreateShader(GL_FRAGMENT_SHADER)};
            const GLchar* strings[2] = {vs, fs};
            for (int i = 0; i < 2; ++i) {
                gl_ShaderSource(shaders[i], 1, &strings[i], NULL);
                gl_CompileShader(shaders[i]);
                GLint success = 0;
                gl_GetShaderiv(shaders[i], GL_COMPILE_STATUS, &success);
                if (!success) {
                    char log[512];
                    gl_GetShaderInfoLog(shaders[i], sizeof(log), NULL, log);
                    printf("FAIL: external texture shader %s\n", log);
                    return 1;
                }
            }
            program = gl_CreateProgram();
            gl_AttachShader(program, shaders[0]);
            gl_AttachShader(program, shaders[1]);
            gl_LinkProgram(program);
            GLint linked = 0;
            gl_GetProgramiv(program, GL_LINK_STATUS, &linked);
            CHECK(linked);
            gl_UseProgram(program);
            gl_Uniform1i(gl_GetUniformLocation(program, "t"), 0);
            const GLfloat vertices[] = {-1, -1, 3, -1, -1, 3};
            GLuint vertex;
            gl_GenBuffers(1, &vertex);
            gl_BindBuffer(GL_ARRAY_BUFFER, vertex);
            gl_BufferData(GL_ARRAY_BUFFER, sizeof(vertices), vertices, GL_STATIC_DRAW);
            gl_VertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, NULL);
            gl_EnableVertexAttribArray(0);
        }
        gl_Viewport(0, 0, 96, 64);
        gl_ClearColor(0, 0, frame >= 2 ? 1 : 0, 1);
        gl_Clear(GL_COLOR_BUFFER_BIT);
        if (frame >= 2) {
            gl_Enable(GL_BLEND);
            gl_BlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
        }
        gl_DrawArrays(GL_TRIANGLES, 0, 3);
        memset(pixels, 0, sizeof(pixels));
        gl_ReadPixels(72, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
        GLenum error = gl_GetError();
        printf("Independent EGLImage reader frame %d color %u,%u,%u,%u GL error=%#x\n", frame + 1, pixels[0], pixels[1],
               pixels[2], pixels[3], error);
        CHECK(error == GL_NO_ERROR && !memcmp(pixels, expected[frame], 4));
        if (frame >= 2) {
            gl_ReadPixels(24, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
            CHECK(gl_GetError() == GL_NO_ERROR && !memcmp(pixels, blue, 4));
            gl_Disable(GL_BLEND);
            puts("PASS: independent external reader preserves source transparency over lower layer");
        }
        CHECK(wait_fence(PG(21, dst_surface)));
    }
    uint32_t present[6] = {1, 5, 0, 0, 0, 0};
    CHECK(ioctl(destination, 0xc0185049ul, present) == 0 && wait_fence((int)present[2]));
    CHECK(PG(6, 0, 0, 0) == 0 && PG(14, image) == 0 && PG(5, src_surface) == 0 && PG(5, dst_surface) == 0);
    CHECK(PG(3, producer) == 0 && PG(3, reader) == 0);
    close(source);
    close(destination);
    dlclose(library);
    puts("PASS: actual shared EGLImage producer and independent GLES3 external reader");
    return 0;
}
