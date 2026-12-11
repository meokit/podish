// Actual AArch64 character-device wire: independent EGL sessions, ordinary
// GL mapping and queue retirement, dup/close ownership, implicit teardown.
#include <GLES3/gl3.h>
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>

#define REQUIRE(x)                                                                                                     \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            fprintf(stderr, "FAIL: lifecycle line %d: %s\n", __LINE__, #x);                                            \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
#define CALL(fd, op, ...) call(fd, (op), (uint64_t[11]){__VA_ARGS__})
// Values from the frozen generated GLES wire contract.
enum {
    Init = 1,
    CreateContext = 2,
    DestroyContext = 3,
    CreateSurface = 4,
    DestroySurface = 5,
    MakeCurrent = 6,
    BindBuffer = 67,
    BufferData = 76,
    Clear = 79,
    ClearColor = 80,
    Finish = 108,
    GenBuffers = 113,
    GetError = 124,
    ReadPixels = 156,
    UnmapBuffer = 220,
    GetBufferPointer = 221,
    MapBuffer = 232
};

static int call(int fd, unsigned op, const uint64_t* args) {
    uint64_t wire[12] = {op};
    memcpy(wire + 1, args, 11 * sizeof(uint64_t));
    if (ioctl(fd, 0xc0605047ul, wire) < 0)
        return -errno;
    return (int)wire[1];
}

static uint32_t floatword(float value) {
    uint32_t word;
    memcpy(&word, &value, sizeof(word));
    return word;
}

struct session {
    int fd, context, surface;
};

static int open_session(struct session* s, int version) {
    int original = open("/dev/podish-gles", O_RDWR);
    REQUIRE(original >= 0);
    s->fd = dup(original);
    REQUIRE(s->fd >= 0 && close(original) == 0);
    uint32_t renderable = 0, caps = 0;
    REQUIRE(CALL(s->fd, Init, 2, (uintptr_t)&renderable, 0, 0, (uintptr_t)&caps, 0, 1) == 2);
    s->context = CALL(s->fd, CreateContext, 0, 0, version, 0);
    s->surface = CALL(s->fd, CreateSurface, 32, 32);
    REQUIRE(s->context > 0 && s->surface > 0);
    REQUIRE(CALL(s->fd, MakeCurrent, s->context, s->surface, s->surface) == 0);
    return 0;
}

#ifndef PODISH_STATIC_ERROR_TEST
static int render(struct session* s, int red) {
    REQUIRE(CALL(s->fd, ClearColor, floatword(red ? 1.0f : 0.0f), floatword(0), floatword(red ? 0.0f : 1.0f),
                 floatword(1)) == 0);
    REQUIRE(CALL(s->fd, Clear, GL_COLOR_BUFFER_BIT) == 0);
    REQUIRE(CALL(s->fd, Finish, 0) == 0);
    unsigned char pixel[4] = {0};
    REQUIRE(CALL(s->fd, ReadPixels, 16, 16, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)pixel) == 0);
    REQUIRE(pixel[0] == (red ? 255 : 0) && pixel[1] == 0 && pixel[2] == (red ? 0 : 255) && pixel[3] == 255);
    REQUIRE(CALL(s->fd, GetError, 0) == GL_NO_ERROR);
    return 0;
}

static int map_test(struct session* s, int leave_mapped) {
    GLuint name = 0;
    uint32_t original[4] = {0x1234, 0x5678, 0x9abc, 0xdef0};
    REQUIRE(CALL(s->fd, GenBuffers, 1, (uintptr_t)&name) == 0 && name);
    REQUIRE(CALL(s->fd, BindBuffer, GL_ARRAY_BUFFER, name) == 0);
    REQUIRE(CALL(s->fd, BufferData, GL_ARRAY_BUFFER, sizeof(original), (uintptr_t)original, GL_STATIC_DRAW) == 0);
    uint32_t *mapped = NULL, *queried = NULL;
    REQUIRE(CALL(s->fd, MapBuffer, GL_ARRAY_BUFFER, 0, sizeof(original), GL_MAP_READ_BIT | GL_MAP_WRITE_BIT,
                 (uintptr_t)&mapped) == 0 &&
            mapped);
    REQUIRE(memcmp(mapped, original, sizeof(original)) == 0);
    REQUIRE(CALL(s->fd, GetBufferPointer, GL_ARRAY_BUFFER, GL_BUFFER_MAP_POINTER, (uintptr_t)&queried) == 0);
    REQUIRE(mapped == queried);
    mapped[1] = 0x13579;
    if (leave_mapped)
        return 0;
    REQUIRE(CALL(s->fd, UnmapBuffer, GL_ARRAY_BUFFER) == GL_TRUE);
    mapped = NULL;
    REQUIRE(CALL(s->fd, MapBuffer, GL_ARRAY_BUFFER, 0, sizeof(original), GL_MAP_READ_BIT, (uintptr_t)&mapped) == 0 &&
            mapped && mapped[1] == 0x13579);
    REQUIRE(CALL(s->fd, UnmapBuffer, GL_ARRAY_BUFFER) == GL_TRUE);
    return 0;
}

static void* worker(void* unused) {
    (void)unused;
    struct session s;
    if (open_session(&s, 3) || render(&s, 1) || map_test(&s, 0) || render(&s, 1) || map_test(&s, 1))
        return (void*)1;
    // Last close while resources are live: the driver owns their teardown.
    if (close(s.fd) != 0)
        return (void*)1;
    return NULL;
}

#endif
#ifdef PODISH_STATIC_ERROR_TEST
int main(void) {
    struct session s;
    REQUIRE(open_session(&s, 3) == 0);
    REQUIRE(CALL(s.fd, ClearColor, floatword(1), 0, 0, floatword(1)) == 0);
    REQUIRE(CALL(s.fd, Clear, GL_COLOR_BUFFER_BIT) == 0);
    unsigned char pixel[4] = {17, 23, 31, 47};
    const unsigned char untouched[4] = {17, 23, 31, 47};
    // The production managed path records a GL error and must not publish
    // the output of a rejected host operation.
    REQUIRE(CALL(s.fd, ReadPixels, 16, 16, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, (uintptr_t)pixel) == 0);
    REQUIRE(memcmp(pixel, untouched, sizeof(pixel)) == 0);
    REQUIRE(CALL(s.fd, GetError, 0) == GL_INVALID_OPERATION);
    REQUIRE(close(s.fd) == 0);
    puts("PASS: rejected static GLES result leaves guest output unchanged");
    return 0;
}
#else
int main(void) {
    struct session s;
    REQUIRE(open_session(&s, 2) == 0);
    pthread_t other;
    REQUIRE(pthread_create(&other, NULL, worker, NULL) == 0);
    for (int i = 0; i < 4; ++i)
        REQUIRE(render(&s, 0) == 0);
    void* result = NULL;
    REQUIRE(pthread_join(other, &result) == 0 && result == NULL);
    REQUIRE(render(&s, 0) == 0);
    REQUIRE(CALL(s.fd, MakeCurrent, 0, 0, 0) == 0);
    REQUIRE(CALL(s.fd, DestroySurface, s.surface) == 0);
    REQUIRE(CALL(s.fd, DestroyContext, s.context) == 0);
    REQUIRE(close(s.fd) == 0);
    puts("PASS: actual Browser GLES independent sessions map/fence/close");
    return 0;
}
#endif
