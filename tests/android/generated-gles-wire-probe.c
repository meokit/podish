// Actual Bionic dlopen/dlsym; the native wire host validates the exact frame.
#include <EGL/egl.h>
#include <GLES3/gl3.h>
#include <dlfcn.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/wait.h>
#include <unistd.h>
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL: %s\n", #x);                                                                         \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define LOAD(type, symbol)                                                                                             \
    type symbol = (type)dlsym(lib, "gl" #symbol);                                                                      \
    CHECK(symbol)
int main(void) {
#ifdef PODISH_GLES_SPLIT_TEST
    void* lib = dlopen("/vendor/lib64/egl/libGLES_podish_webgpu.so", RTLD_NOW);
#else
    void* lib = dlopen("/run/podish-gles-generated/libGLES_podish_thunks.so", RTLD_NOW);
#endif
    if (!lib) {
        fprintf(stderr, "%s\n", dlerror());
        return 1;
    }
    LOAD(PFNGLCLEARCOLORPROC, ClearColor);
#ifdef PODISH_GLES_SPLIT_TEST
    PFNEGLGETPROCADDRESSPROC eglProc = (PFNEGLGETPROCADDRESSPROC)dlsym(lib, "eglGetProcAddress");
    CHECK(eglProc && (void*)eglProc("glClearColor") == (void*)ClearColor);
#endif
    LOAD(PFNGLTEXIMAGE2DPROC, TexImage2D);
    LOAD(PFNGLCLIENTWAITSYNCPROC, ClientWaitSync);
    LOAD(PFNGLBUFFERDATAPROC, BufferData);
    LOAD(PFNGLMAPBUFFERRANGEPROC, MapBufferRange);
    LOAD(PFNGLFLUSHMAPPEDBUFFERRANGEPROC, FlushMappedBufferRange);
    LOAD(PFNGLUNMAPBUFFERPROC, UnmapBuffer);
    LOAD(PFNGLGETBUFFERPOINTERVPROC, GetBufferPointerv);
    LOAD(PFNGLISBUFFERPROC, IsBuffer);
    LOAD(PFNGLGETSTRINGPROC, GetString);
    LOAD(PFNGLGETSTRINGIPROC, GetStringi);
    ClearColor(0.25f, -0.5f, 0.75f, 1);
    uint8_t texel[] = {1, 2, 3, 4};
    TexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, texel);
    CHECK(ClientWaitSync((GLsync)(uintptr_t)0x123456789UL, 1, 0x0123456789abcdefUL) == GL_CONDITION_SATISFIED);
    BufferData(GL_ARRAY_BUFFER, 0x100000008UL, NULL, GL_STATIC_DRAW);
    unsigned char* mapped = MapBufferRange(GL_ARRAY_BUFFER, 0x100000002UL, 4, GL_MAP_WRITE_BIT);
    CHECK(mapped && mapped[0] == 'm');
    void* queried = NULL;
    GetBufferPointerv(GL_ARRAY_BUFFER, GL_BUFFER_MAP_POINTER, &queried);
    CHECK(queried == mapped);
    FlushMappedBufferRange(GL_ARRAY_BUFFER, 0, 4);
    CHECK(UnmapBuffer(GL_ARRAY_BUFFER) == GL_TRUE);
    CHECK(IsBuffer(77) == GL_FALSE);
    const GLubyte* vendor = GetString(GL_VENDOR);
    CHECK(vendor && !strcmp((const char*)vendor, "Podish oracle") && vendor == GetString(GL_VENDOR));
    CHECK(!GetStringi(GL_EXTENSIONS, 9));
    pid_t child = fork();
    CHECK(child >= 0);
    if (child == 0) {
        ClearColor(0.5f, 0, 0, 1);
        _exit(0);
    }
    int status = 0;
    CHECK(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    ClearColor(0.75f, 0, 0, 1);
    CHECK(vendor == GetString(GL_VENDOR));
    dlclose(lib);
    puts("PASS: Bionic GLES thunk argument/return ABI");
    return 0;
}
