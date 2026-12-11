#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>

enum {
    ArrayBuffer = 0x8892,
    StaticDraw = 0x88e4,
    MapPointer = 0x88bd,
    MapRead = 1,
    MapWrite = 2,
    MapFlushExplicit = 0x10,
};

#define PTR(pointer) ((uint64_t)(uintptr_t)(pointer))
#define CALL(...) dispatch(fd, (uint64_t[12]){__VA_ARGS__})

static int dispatch(int fd, uint64_t wire[12]) {
    if (ioctl(fd, 0xc0605047, wire) < 0) {
        perror("GLES ioctl");
        return -1;
    }
    return (int)wire[1];
}

static int exercise_buffer_maps(int fd) {
    const int context = CALL(2, 0, 0, 3);
    const int surface = CALL(4, 16, 16);
    if (context <= 0 || surface <= 0 || CALL(6, context, surface, surface) != 0)
        return 1;

    uint32_t buffer = 0;
    unsigned char initial[32];
    memset(initial, 0x6a, sizeof(initial));
    if (CALL(113, 1, PTR(&buffer)) != 0 || buffer == 0 || CALL(67, ArrayBuffer, buffer) < 0 ||
        CALL(76, ArrayBuffer, sizeof(initial), PTR(initial), StaticDraw) < 0)
        return 2;

    uint64_t address = 0;
    const int map_result = CALL(232, ArrayBuffer, 4, 16, MapWrite, PTR(&address));
    if (map_result != 0 || address == 0) {
        fprintf(stderr, "Map returned %d, pointer=%llx, GL error=%x\n", map_result, (unsigned long long)address,
                CALL(124));
        return 3;
    }
    unsigned char* mapping = (unsigned char*)(uintptr_t)address;
    if (memcmp(mapping, initial + 4, 16) != 0)
        return 4;
    uint64_t reported = 0;
    if (CALL(221, ArrayBuffer, MapPointer, PTR(&reported)) != 0 || reported != address)
        return 5;
    mapping[2] = 0x3c;
    if (CALL(220, ArrayBuffer) != 1)
        return 6;
    initial[6] = 0x3c;

    address = 0;
    if (CALL(232, ArrayBuffer, 4, 16, MapWrite | MapFlushExplicit, PTR(&address)) != 0 || address == 0)
        return 7;
    mapping = (unsigned char*)(uintptr_t)address;
    mapping[0] = 0x31;
    mapping[1] = 0x33;
    if (CALL(233, ArrayBuffer, 1, 1) != 0 || CALL(220, ArrayBuffer) != 1)
        return 8;
    initial[5] = 0x33;

    address = 0;
    if (CALL(232, ArrayBuffer, 0, sizeof(initial), MapRead, PTR(&address)) != 0 || address == 0)
        return 9;
    if (memcmp((const void*)(uintptr_t)address, initial, sizeof(initial)) != 0 || CALL(220, ArrayBuffer) != 1 ||
        CALL(124) != 0)
        return 10;

    // The staging copy and ANGLE's buffer mapping can coexist in Wasm memory.
    const size_t size = 12 * 1024 * 1024;
    unsigned char* upload = malloc(size);
    if (!upload)
        return 11;
    memset(upload, 0xa9, size);
    const int status = CALL(76, ArrayBuffer, size, PTR(upload), StaticDraw);
    free(upload);
    if (status < 0 || CALL(124) != 0)
        return 12;
    address = 0;
    if (CALL(232, ArrayBuffer, size - 32, 32, MapRead, PTR(&address)) != 0 || address == 0)
        return 13;
    mapping = (unsigned char*)(uintptr_t)address;
    for (unsigned i = 0; i < 32; ++i)
        if (mapping[i] != 0xa9)
            return 14;
    if (CALL(220, ArrayBuffer) != 1 || CALL(92, 1, PTR(&buffer)) < 0)
        return 15;
    return 0;
}

int main(void) {
    const int fd = open("/dev/podish-gles", O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        perror("open /dev/podish-gles");
        return 1;
    }
    const int result = exercise_buffer_maps(fd);
    close(fd);
    if (result != 0) {
        fprintf(stderr, "MAP_FAIL %d\n", result);
        return result;
    }
    puts("MAP_PASS partial writes, explicit flush and 12 MiB upload");
    return 0;
}
