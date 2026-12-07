// Generated AArch64 GLES thunks -> actual BrowserAngleGles -> ANGLE WebGPU.
// High guest pointers exercise staging rather than accidental Wasm offsets.
#include "generated-gles-static-loader.h"
#include <GLES3/gl3.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <sys/ioctl.h>

#ifndef MAP_FIXED_NOREPLACE
#define MAP_FIXED_NOREPLACE 0x100000
#endif
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            printf("FAIL: line %d: %s\n", __LINE__, #x);                                                               \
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
        printf("FAIL: %s\n", dlerror());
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
    LOAD(PFNGLVIEWPORTPROC, Viewport);
    LOAD(PFNGLREADPIXELSPROC, ReadPixels);
    LOAD(PFNGLCREATESHADERPROC, CreateShader);
    LOAD(PFNGLSHADERSOURCEPROC, ShaderSource);
    LOAD(PFNGLCOMPILESHADERPROC, CompileShader);
    LOAD(PFNGLGETSHADERIVPROC, GetShaderiv);
    LOAD(PFNGLCREATEPROGRAMPROC, CreateProgram);
    LOAD(PFNGLATTACHSHADERPROC, AttachShader);
    LOAD(PFNGLGETATTACHEDSHADERSPROC, GetAttachedShaders);
    LOAD(PFNGLLINKPROGRAMPROC, LinkProgram);
    LOAD(PFNGLGETPROGRAMIVPROC, GetProgramiv);
    LOAD(PFNGLUSEPROGRAMPROC, UseProgram);
    LOAD(PFNGLDRAWARRAYSPROC, DrawArrays);
    LOAD(PFNGLGENBUFFERSPROC, GenBuffers);
    LOAD(PFNGLBINDBUFFERPROC, BindBuffer);
    LOAD(PFNGLBUFFERDATAPROC, BufferData);
    LOAD(PFNGLUNIFORMBLOCKBINDINGPROC, UniformBlockBinding);
    LOAD(PFNGLGETUNIFORMBLOCKINDEXPROC, GetUniformBlockIndex);
    LOAD(PFNGLGETACTIVEUNIFORMBLOCKIVPROC, GetActiveUniformBlockiv);
    LOAD(PFNGLGETACTIVEUNIFORMBLOCKNAMEPROC, GetActiveUniformBlockName);
    LOAD(PFNGLGETUNIFORMINDICESPROC, GetUniformIndices);
    LOAD(PFNGLGETACTIVEUNIFORMSIVPROC, GetActiveUniformsiv);
    LOAD(PFNGLBINDBUFFERRANGEPROC, BindBufferRange);
    LOAD(PFNGLGETINTEGER64VPROC, GetInteger64v);
    LOAD(PFNGLGETINTEGERI_VPROC, GetIntegeri_v);
    LOAD(PFNGLFENCESYNCPROC, FenceSync);
    LOAD(PFNGLISSYNCPROC, IsSync);
    LOAD(PFNGLDELETESYNCPROC, DeleteSync);
    LOAD(PFNGLCLIENTWAITSYNCPROC, ClientWaitSync);
    LOAD(PFNGLWAITSYNCPROC, WaitSync);
    LOAD(PFNGLGETSYNCIVPROC, GetSynciv);
    LOAD(PFNGLDRAWBUFFERSPROC, DrawBuffers);
    LOAD(PFNGLCLEARBUFFERFVPROC, ClearBufferfv);
    LOAD(PFNGLGENQUERIESPROC, GenQueries);
    LOAD(PFNGLDELETEQUERIESPROC, DeleteQueries);

    const GLchar* code[2] = {
        "#version 300 es\nvoid main(){vec2 p=vec2(float((gl_VertexID<<1)&2),float(gl_VertexID&2));"
        "gl_Position=vec4(p*2.-1.,0.,1.);}",
        "#version 300 es\nprecision highp float; layout(std140) uniform Scene { vec4 tint; vec4 extra; } scene;"
        "out vec4 color;void main(){color=scene.tint+scene.extra;}"};
    GLuint program = gl_CreateProgram(), shaderIds[2] = {0};
    for (int i = 0; i < 2; ++i) {
        GLuint shader = gl_CreateShader(i ? GL_FRAGMENT_SHADER : GL_VERTEX_SHADER);
        gl_ShaderSource(shader, 1, &code[i], NULL);
        gl_CompileShader(shader);
        GLint ok = 0;
        gl_GetShaderiv(shader, GL_COMPILE_STATUS, &ok);
        CHECK(ok);
        gl_AttachShader(program, shader);
        shaderIds[i] = shader;
    }
    // A guest address above 4 GiB must never be truncated to a Wasm pointer.
    void* hint = (void*)(uintptr_t)UINT64_C(0x100040000);
    char* high = mmap(hint, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    CHECK(high == hint);
    GLuint* ids = (GLuint*)(high + 128);
    GLsizei* count = (GLsizei*)(high + 160);
    ids[0] = ids[1] = 0;
    ids[2] = 0x12345678;
    *count = -1;
    gl_GetAttachedShaders(program, 3, count, ids);
    CHECK(*count == 2 && ids[0] != ids[1] && (ids[0] == shaderIds[0] || ids[0] == shaderIds[1]) &&
          (ids[1] == shaderIds[0] || ids[1] == shaderIds[1]) && ids[2] == 0x12345678);
    gl_GetAttachedShaders(program, 1, NULL, ids);
    CHECK(ids[0] == shaderIds[0] || ids[0] == shaderIds[1]);
    *count = -1;
    gl_GetAttachedShaders(program, 0, count, NULL);
    CHECK(*count == 0);
    puts("PASS: wire attached shader count/nullable/high pointers");

    gl_LinkProgram(program);
    GLint linked = 0;
    gl_GetProgramiv(program, GL_LINK_STATUS, &linked);
    CHECK(linked);
    gl_UseProgram(program);
    strcpy(high, "Scene");
    GLuint block = gl_GetUniformBlockIndex(program, high);
    CHECK(block == 0);
    CHECK(gl_GetUniformBlockIndex(program, "unbound") == GL_INVALID_INDEX);
    char* blockName = high + 256;
    memset(blockName, 'X', 32);
    gl_GetActiveUniformBlockName(program, block, 32, count, blockName);
    CHECK(*count == 5 && !strcmp(blockName, "Scene") && blockName[6] == 'X');
    GLint* blockCount = (GLint*)(high + 320);
    gl_GetActiveUniformBlockiv(program, block, GL_UNIFORM_BLOCK_DATA_SIZE, blockCount);
    CHECK(*blockCount == 32);
    gl_GetActiveUniformBlockiv(program, block, GL_UNIFORM_BLOCK_ACTIVE_UNIFORMS, blockCount);
    CHECK(*blockCount == 2);
    GLuint* blockIndices = (GLuint*)(high + 336);
    blockIndices[2] = 0x87654321;
    gl_GetActiveUniformBlockiv(program, block, GL_UNIFORM_BLOCK_ACTIVE_UNIFORM_INDICES, (GLint*)blockIndices);
    CHECK(blockIndices[2] == 0x87654321 && blockIndices[0] != blockIndices[1]);
    const GLchar** names = (const GLchar**)(high + 400);
    strcpy(high + 448, "Scene.tint");
    strcpy(high + 480, "Scene.extra");
    strcpy(high + 512, "missing");
    names[0] = high + 448;
    names[1] = high + 480;
    names[2] = high + 512;
    GLuint* indices = (GLuint*)(high + 544);
    indices[3] = 0x12345678;
    gl_GetUniformIndices(program, 3, names, indices);
    CHECK(indices[0] == blockIndices[0] && indices[1] == blockIndices[1] && indices[2] == GL_INVALID_INDEX &&
          indices[3] == 0x12345678);
    GLint* offsets = (GLint*)(high + 576);
    offsets[2] = 0x12345678;
    gl_GetActiveUniformsiv(program, 2, indices, GL_UNIFORM_OFFSET, offsets);
    CHECK(offsets[0] == 0 && offsets[1] == 16 && offsets[2] == 0x12345678);
    GLint64* cap = (GLint64*)(high + 608);
    *cap = -1;
    gl_GetInteger64v(GL_MAX_UNIFORM_BLOCK_SIZE, cap);
    CHECK(*cap >= 16384);
    GLuint buffer = 0;
    gl_GenBuffers(1, &buffer);
    CHECK(buffer);
    gl_BindBuffer(GL_UNIFORM_BUFFER, buffer);
    const GLfloat color[] = {0.25f, 0.5f, 0.75f, 1, 0, 0, 0, 0};
    memcpy(high + 640, color, sizeof(color));
    gl_BufferData(GL_UNIFORM_BUFFER, sizeof(color), high + 640, GL_STATIC_DRAW);
    gl_UniformBlockBinding(program, block, 2);
    gl_BindBufferRange(GL_UNIFORM_BUFFER, 2, buffer, 0, sizeof(color));
    GLint binding = 0;
    gl_GetIntegeri_v(GL_UNIFORM_BUFFER_BINDING, 2, &binding);
    CHECK(binding == (GLint)buffer);
    GLuint queries[2] = {0};
    gl_GenQueries(2, queries);
    CHECK(queries[0] && queries[1] && queries[0] != queries[1]);
    gl_DeleteQueries(2, queries);
    CHECK(gl_GetError() == GL_NO_ERROR);
    puts("PASS: wire UBO reflection/indices/range/64-bit cap/query names");

    // Default framebuffer requires n == 1 (GL_BACK/GL_NONE); the
    // standalone FBO probe separately verifies a legal zero-count call.
    gl_DrawBuffers(0, NULL);
    CHECK(gl_GetError() == GL_INVALID_OPERATION);
    const GLenum back = GL_BACK;
    gl_DrawBuffers(1, &back);
    const GLfloat black[] = {0, 0, 0, 1};
    gl_ClearBufferfv(GL_COLOR, 0, black);
    gl_Viewport(0, 0, 96, 64);
    gl_DrawArrays(GL_TRIANGLES, 0, 3);
    GLsync sync = gl_FenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
    CHECK(sync && gl_IsSync(sync));
    CHECK(!gl_IsSync((GLsync)((uintptr_t)sync | UINT64_C(0x100000000))));
    GLint* status = (GLint*)(high + 704);
    gl_GetSynciv(sync, GL_SYNC_STATUS, 1, NULL, status);
    CHECK(*status == GL_SIGNALED || *status == GL_UNSIGNALED);
    int shared = PG(2, ctx, 0, 3, 0), unrelated = PG(2, 0, 0, 3, 0);
    CHECK(shared > 0 && unrelated > 0 && PG(6, shared, surface, surface) == 0);
    CHECK(gl_IsSync(sync));
    CHECK(PG(6, unrelated, surface, surface) == 0);
    CHECK(!gl_IsSync(sync) && gl_ClientWaitSync(sync, 0, 0) == GL_WAIT_FAILED && gl_GetError() == GL_INVALID_VALUE);
    CHECK(PG(6, ctx, surface, surface) == 0);
    GLenum waited = gl_ClientWaitSync(sync, GL_SYNC_FLUSH_COMMANDS_BIT, GL_TIMEOUT_IGNORED);
    CHECK(waited == GL_ALREADY_SIGNALED || waited == GL_CONDITION_SATISFIED);
    gl_WaitSync(sync, 0, GL_TIMEOUT_IGNORED);
    gl_GetSynciv(sync, GL_SYNC_STATUS, 1, count, status);
    CHECK(*count == 1 && *status == GL_SIGNALED);
    gl_DeleteSync(sync);
    CHECK(!gl_IsSync(sync) && gl_GetError() == GL_NO_ERROR);
    CHECK(PG(3, unrelated) == 0 && PG(3, shared) == 0);
    GLubyte pixel[4] = {0};
    gl_ReadPixels(48, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    printf("ES3_WIRE_PIXEL=%u,%u,%u,%u\n", pixel[0], pixel[1], pixel[2], pixel[3]);
    const GLubyte expected[4] = {64, 128, 191, 255};
    CHECK(!memcmp(pixel, expected, 4) && gl_GetError() == GL_NO_ERROR);
    CHECK(munmap(high, 4096) == 0);
    CHECK(wait_fence(PG(21, surface)));
    uint32_t present[6] = {1, 5, 0, 0, 0, 0};
    CHECK(ioctl(fd, 0xc0185049ul, present) == 0 && wait_fence((int)present[2]));
    CHECK(PG(6, 0, 0, 0) == 0 && PG(5, surface) == 0 && PG(3, ctx) == 0);
    close(fd);
    dlclose(library);
    puts("PASS: actual Browser GLES3 wire UBO/sync/high pointers");
    return 0;
}
