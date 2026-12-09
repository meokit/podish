// Real ES3 PBO image/subimage: same-layout GPU snapshot and padded fallback.
#include "generated-gles-static-loader.h"
#include <GLES3/gl3.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>
#include <time.h>

#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            printf("FAIL: PBO image line %d: %s\n", __LINE__, #x);                                                     \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define LOAD(type, sym)                                                                                                \
    type g##sym = (type)proc("gl" #sym);                                                                               \
    CHECK(g##sym)
typedef int (*pg_call_type)(uint32_t, const uint64_t*);
typedef void* (*pg_proc_type)(const char*);
#define PG(op, ...) call((op), (uint64_t[11]){__VA_ARGS__})
static uint64_t us(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (uint64_t)t.tv_sec * 1000000 + (uint64_t)t.tv_nsec / 1000;
}
enum { w = 1024, h = 1024, length = w * h * 4, prefix = 16 };
int main(void) {
    void* lib = dlopen("/run/podish-gles-generated/libGLES_podish_thunks.so", 2);
    if (!lib) {
        printf("FAIL: %s\n", dlerror());
        return 1;
    }
    pg_call_type call = (pg_call_type)dlsym(lib, "pg_call");
    pg_proc_type proc = (pg_proc_type)dlsym(lib, "pg_get_gl_proc");
    CHECK(call && proc);
    uint32_t renderable = 0, present = 0;
    CHECK(PG(1, 2, (uintptr_t)&renderable, 0, 0, (uintptr_t)&present, 0, 1) == 2 && (present & 8));
    int context = PG(2, 0, 0, 3, 0), fd = open("/dev/podish-angle-webgpu", O_RDWR);
    uint32_t allocation[6] = {1, 1, 0, 96, 64, 1};
    CHECK(context > 0 && fd >= 0 && ioctl(fd, 0xc0185049ul, allocation) == 0);
    int surface = PG(18, 96, 64);
    CHECK(surface > 0 && PG(19, surface, fd) == 0 && PG(6, context, surface, surface) == 0);
    LOAD(PFNGLGETERRORPROC, GetError);
    LOAD(PFNGLGENTEXTURESPROC, GenTextures);
    LOAD(PFNGLBINDTEXTUREPROC, BindTexture);
    LOAD(PFNGLTEXPARAMETERIPROC, TexParameteri);
    LOAD(PFNGLPIXELSTOREIPROC, PixelStorei);
    LOAD(PFNGLGENBUFFERSPROC, GenBuffers);
    LOAD(PFNGLBINDBUFFERPROC, BindBuffer);
    LOAD(PFNGLBUFFERDATAPROC, BufferData);
    LOAD(PFNGLGENFRAMEBUFFERSPROC, GenFramebuffers);
    LOAD(PFNGLBINDFRAMEBUFFERPROC, BindFramebuffer);
    LOAD(PFNGLFRAMEBUFFERTEXTURE2DPROC, FramebufferTexture2D);
    LOAD(PFNGLCHECKFRAMEBUFFERSTATUSPROC, CheckFramebufferStatus);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
    LOAD(PFNGLDELETEBUFFERSPROC, DeleteBuffers);
    LOAD(PFNGLDELETEFRAMEBUFFERSPROC, DeleteFramebuffers);
    LOAD(PFNGLDELETETEXTURESPROC, DeleteTextures);

    unsigned char* source = mmap(NULL, length + prefix, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(source != MAP_FAILED);
    uint32_t* pixels = (uint32_t*)(source + prefix);
    const uint32_t colors[4] = {0xff1428e0, 0xff28c814, 0xffd0401e, 0xff80a0f0};
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            pixels[y * w + x] = colors[(y >= h / 2) * 2 + (x >= w / 2)];
    GLuint pbo = 0, tex = 0, fbo = 0;
    gGenBuffers(1, &pbo);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, pbo);
    gBufferData(GL_PIXEL_UNPACK_BUFFER, length + prefix, source, GL_DYNAMIC_DRAW);
    gGenTextures(1, &tex);
    gBindTexture(GL_TEXTURE_2D, tex);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    gPixelStorei(GL_UNPACK_ALIGNMENT, 1);
    CHECK(gGetError() == GL_NO_ERROR);
    uint64_t start = us();
    CHECK(PG(169, GL_TEXTURE_2D, 0, GL_RGBA8, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, prefix) == 0);
    printf("PBO_IMAGE bytes=%d elapsed_us=%llu\n", length, (unsigned long long)(us() - start));
    CHECK(gGetError() == GL_NO_ERROR);
    // Overwrite the same buffer before the first texture consumer. This
    // verifies a real snapshot rather than a delayed alias to the PBO.
    for (int i = 0; i < w * h; i++)
        pixels[i] ^= 0x00ffffff;
    CHECK(PG(77, GL_PIXEL_UNPACK_BUFFER, prefix, length, (uintptr_t)pixels) == 0);
    CHECK(gGetError() == GL_NO_ERROR);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    gGenFramebuffers(1, &fbo);
    gBindFramebuffer(GL_FRAMEBUFFER, fbo);
    gFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex, 0);
    CHECK(gCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    for (int i = 0; i < 4; i++) {
        uint32_t actual = 0;
        gReadPixels(i % 2 ? w - 1 : 0, i / 2 ? h - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        CHECK(actual == colors[i]);
    }
    CHECK(gGetError() == GL_NO_ERROR);
    gBindFramebuffer(GL_FRAMEBUFFER, 0);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, pbo);
    start = us();
    CHECK(PG(174, GL_TEXTURE_2D, 0, 0, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, prefix) == 0);
    printf("PBO_SUBIMAGE bytes=%d elapsed_us=%llu\n", length, (unsigned long long)(us() - start));
    CHECK(gGetError() == GL_NO_ERROR);
    // A second overwrite after subimage must not alter queued texture bytes.
    memset(pixels, 0, length);
    CHECK(PG(77, GL_PIXEL_UNPACK_BUFFER, prefix, length, (uintptr_t)pixels) == 0);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    gBindFramebuffer(GL_FRAMEBUFFER, fbo);
    for (int i = 0; i < 4; i++) {
        uint32_t actual = 0;
        gReadPixels(i % 2 ? w - 1 : 0, i / 2 ? h - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        CHECK(actual == (colors[i] ^ 0x00ffffff));
    }
    CHECK(gGetError() == GL_NO_ERROR);
    // Offset zero is a real PBO source, not a null allocation.
    gBindFramebuffer(GL_FRAMEBUFFER, 0);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, pbo);
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            pixels[y * w + x] = colors[(y >= h / 2) * 2 + (x >= w / 2)];
    CHECK(PG(77, GL_PIXEL_UNPACK_BUFFER, 0, length, (uintptr_t)pixels) == 0);
    CHECK(PG(169, GL_TEXTURE_2D, 0, GL_RGBA8, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, 0) == 0);
    CHECK(gGetError() == GL_NO_ERROR);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    gBindFramebuffer(GL_FRAMEBUFFER, fbo);
    for (int i = 0; i < 4; i++) {
        uint32_t actual = 0;
        gReadPixels(i % 2 ? w - 1 : 0, i / 2 ? h - 1 : 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        CHECK(actual == colors[i]);
    }
    CHECK(gGetError() == GL_NO_ERROR);
    // Non-tight PBO layout must retain checked skip/row semantics.
    gBindFramebuffer(GL_FRAMEBUFFER, 0);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, pbo);
    uint32_t padded[18] = {0};
    padded[8] = 0xff102030;
    padded[9] = 0xff405060;
    padded[14] = 0xff708090;
    padded[15] = 0xffa0b0c0;
    gBufferData(GL_PIXEL_UNPACK_BUFFER, sizeof(padded), padded, GL_STATIC_DRAW);
    gPixelStorei(GL_UNPACK_ROW_LENGTH, 5);
    gPixelStorei(GL_UNPACK_ALIGNMENT, 8);
    gPixelStorei(GL_UNPACK_SKIP_ROWS, 1);
    gPixelStorei(GL_UNPACK_SKIP_PIXELS, 1);
    CHECK(PG(174, GL_TEXTURE_2D, 0, 4, 4, 2, 2, GL_RGBA, GL_UNSIGNED_BYTE, 4) == 0);
    CHECK(gGetError() == GL_NO_ERROR);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    gBindFramebuffer(GL_FRAMEBUFFER, fbo);
    for (int i = 0; i < 4; i++) {
        uint32_t actual = 0;
        gReadPixels(4 + i % 2, 4 + i / 2, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        CHECK(actual == padded[8 + (i / 2) * 6 + i % 2]);
    }
    CHECK(gGetError() == GL_NO_ERROR);
#ifdef PODISH_PBO_DIRECT_TEST
    // Use a separate texture that has never been a framebuffer attachment.
    // A first sampling draw materializes its lazy storage. Subsequent matching
    // PBO SubImage/Image can target the existing texture directly.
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
    LOAD(PFNGLDRAWARRAYSPROC, DrawArrays);
    LOAD(PFNGLDELETESHADERPROC, DeleteShader);
    LOAD(PFNGLDELETEPROGRAMPROC, DeleteProgram);
    const GLchar* code[2] = {"#version 300 es\nvoid main(){vec2 p=vec2(float((gl_VertexID<<1)&2),float(gl_VertexID&2));"
                             "gl_Position=vec4(p*2.-1.,0.,1.);}",
                             "#version 300 es\nprecision highp float;uniform sampler2D tex;out vec4 color;"
                             "void main(){color=texture(tex,vec2(.5,.5));}"};
    GLuint program = gCreateProgram(), shaders[2];
    for (int i = 0; i < 2; i++) {
        shaders[i] = gCreateShader(i ? GL_FRAGMENT_SHADER : GL_VERTEX_SHADER);
        gShaderSource(shaders[i], 1, &code[i], NULL);
        gCompileShader(shaders[i]);
        GLint ok = 0;
        gGetShaderiv(shaders[i], GL_COMPILE_STATUS, &ok);
        CHECK(ok);
        gAttachShader(program, shaders[i]);
    }
    gLinkProgram(program);
    GLint linked = 0;
    gGetProgramiv(program, GL_LINK_STATUS, &linked);
    CHECK(linked);
    gUseProgram(program);
    gBindFramebuffer(GL_FRAMEBUFFER, 0);
    gViewport(0, 0, 96, 64);
    GLuint sampled = 0;
    gGenTextures(1, &sampled);
    gBindTexture(GL_TEXTURE_2D, sampled);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    gTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    gPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
    gPixelStorei(GL_UNPACK_SKIP_ROWS, 0);
    gPixelStorei(GL_UNPACK_SKIP_PIXELS, 0);
    gPixelStorei(GL_UNPACK_ALIGNMENT, 1);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, pbo);
    for (int i = 0; i < w * h; i++)
        pixels[i] = colors[0];
    CHECK(PG(76, GL_PIXEL_UNPACK_BUFFER, length, (uintptr_t)pixels, GL_DYNAMIC_DRAW) == 0);
    CHECK(PG(169, GL_TEXTURE_2D, 0, GL_RGBA8, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, 0) == 0);
    gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
    gDrawArrays(GL_TRIANGLES, 0, 3);
    uint32_t actual = 0;
    gReadPixels(48, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
    CHECK(actual == colors[0] && gGetError() == GL_NO_ERROR);
    for (int phase = 1; phase <= 2; phase++) {
        gBindBuffer(GL_PIXEL_UNPACK_BUFFER, pbo);
        for (int i = 0; i < w * h; i++)
            pixels[i] = colors[phase];
        CHECK(PG(77, GL_PIXEL_UNPACK_BUFFER, 0, length, (uintptr_t)pixels) == 0);
        start = us();
        if (phase == 1)
            CHECK(PG(174, GL_TEXTURE_2D, 0, 0, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, 0) == 0);
        else
            CHECK(PG(169, GL_TEXTURE_2D, 0, GL_RGBA8, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, 0) == 0);
        printf("PBO_ALLOCATED_%s bytes=%d elapsed_us=%llu\n", phase == 1 ? "SUBIMAGE" : "IMAGE", length,
               (unsigned long long)(us() - start));
        CHECK(gGetError() == GL_NO_ERROR);
        memset(pixels, 0, length);
        CHECK(PG(77, GL_PIXEL_UNPACK_BUFFER, 0, length, (uintptr_t)pixels) == 0);
        gBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0);
        gDrawArrays(GL_TRIANGLES, 0, 3);
        actual = 0;
        gReadPixels(48, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, &actual);
        CHECK(actual == colors[phase] && gGetError() == GL_NO_ERROR);
    }
    gDeleteTextures(1, &sampled);
    gUseProgram(0);
    gDeleteProgram(program);
    for (int i = 0; i < 2; i++)
        gDeleteShader(shaders[i]);
    puts("PASS: allocated sampled PBO image/subimage preserves source order");
#endif
    gDeleteFramebuffers(1, &fbo);
    gDeleteTextures(1, &tex);
    gDeleteBuffers(1, &pbo);
    munmap(source, length + prefix);
    close(fd);
    dlclose(lib);
    puts("PASS: actual Browser PBO image snapshot and padded wire");
    return 0;
}
