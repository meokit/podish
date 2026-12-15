// Two separate CLI boots ensure the second process cannot hit the seed's cache.
#undef NDEBUG
#include <assert.h>
#include <fcntl.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

int main(int argc, char** argv) {
    const char* path = "/data/cold";
    enum { page = 4096, count = page + 137 };
    unsigned char expected[6 * page], bytes[count];
    for (size_t i = 0; i < sizeof(expected); ++i)
        expected[i] = (unsigned char)(i * 47 + i / 251);

    assert(argc == 2);
    if (!strcmp(argv[1], "seed")) {
        int fd = open(path, O_CREAT | O_EXCL | O_WRONLY, 0600);
        assert(fd >= 0);
        assert(write(fd, expected, sizeof(expected)) == sizeof(expected));
        assert(fsync(fd) == 0);
        assert(close(fd) == 0);
    } else {
        assert(!strcmp(argv[1], "verify"));
        int fd = open(path, O_RDONLY);
        assert(fd >= 0);
        assert(lseek(fd, 11, SEEK_SET) == 11);
        assert(read(fd, bytes, count) == count);
        assert(!memcmp(bytes, expected + 11, count));
        assert(pread(fd, bytes, count, 2 * page + 47) == count);
        assert(!memcmp(bytes, expected + 2 * page + 47, count));
        assert(lseek(fd, 0, SEEK_CUR) == 11 + count);
        const void* mapping = mmap(NULL, count, PROT_READ, MAP_PRIVATE, fd, 4 * page);
        assert(mapping != MAP_FAILED);
        assert(close(fd) == 0);
        assert(!memcmp(mapping, expected + 4 * page, count));
        assert(munmap((void*)mapping, count) == 0);
        assert(unlink(path) == 0);
    }
    puts("native-silk-read-ok");
    return 0;
}
