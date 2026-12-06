#ifndef PODISH_GLES_TRANSPORT_H
#define PODISH_GLES_TRANSPORT_H
#include <GLES3/gl3.h>
#include <stdint.h>
#include <string.h>

#define PODISH_EXPORT __attribute__((visibility("default")))
#define PG_ABI 2u
#define PG_ASYNC_FENCE_ABI 1u
#define PG_WORDS 11
#define PG_PRESENT_LINEAR 1
#define PG_PRESENT_ANDROID_LINEAR 2
#define PG_PRESENT_ANDROID_READER 4
#define PG_PRESENT_ANDROID_FENCE 8
#if defined(__ANDROID__) && defined(__aarch64__)
#define PG_IOCTL 0xC0605047u
typedef uint64_t pg_arg;
#else
#define PG_IOCTL 0xC0305047u
typedef uint32_t pg_arg;
#endif
enum pg_operation {
    PG_INIT = 1,
    PG_CREATE_CONTEXT,
    PG_DESTROY_CONTEXT,
    PG_CREATE_SURFACE,
    PG_DESTROY_SURFACE,
    PG_MAKE_CURRENT,
    PG_FRAME,
    PG_RESIZE_SURFACE,
    PG_FB_SIZE,
    PG_RELEASE_THREAD,
    PG_SWAP,
    PG_CREATE_GBM_SURFACE,
    PG_IMPORT_IMAGE,
    PG_DESTROY_IMAGE,
    PG_IMAGE_RENDERBUFFER,
    PG_IMAGE_TEXTURE,
    PG_PRESENT_WAYLAND_GPU,
    PG_CREATE_ANDROID_WINDOW = 18,
    PG_BIND_ANDROID_BUFFER,
    PG_IMPORT_ANDROID_BUFFER,
    PG_FINISH_ANDROID_BUFFER,
    // 22/23 reserved for generated GLES string-address requests.
    PG_CREATE_GPU_FENCE = 24,
    PG_VALIDATE_GPU_FENCE = 25,
};

struct pg_request {
    pg_arg operation;
    pg_arg args[PG_WORDS];
};

_Static_assert(sizeof(struct pg_request) == 12 * sizeof(pg_arg), "Podish GLES ioctl ABI");
_Static_assert(sizeof(void*) == sizeof(pg_arg), "Podish GLES guest pointer width");

PODISH_EXPORT int pg_call(uint32_t operation, const pg_arg args[PG_WORDS]);
PODISH_EXPORT void* pg_get_gl_proc(const char* name);
PODISH_EXPORT void glEGLImageTargetRenderbufferStorageOES(GLenum target, void* image);
PODISH_EXPORT void glEGLImageTargetTexture2DOES(GLenum target, void* image);
const GLubyte* pg_string(uint32_t operation, GLenum name);
const GLubyte* pg_string_index(uint32_t operation, GLenum name, GLuint index);

#define pg_gl(op, ...) pg_call(op, (const pg_arg[PG_WORDS]){__VA_ARGS__})
#define pg_ptr(p) ((pg_arg)(uintptr_t)(p))

static inline uint32_t pg_float(float value) {
    uint32_t bits;
    memcpy(&bits, &value, sizeof(bits));
    return bits;
}
#endif
