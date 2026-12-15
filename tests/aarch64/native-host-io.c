// Exercise reads against an unlinked Hostfs file after pathname and fd reuse.
#undef NDEBUG
#include <assert.h>
#include <fcntl.h>
#include <stdio.h>
#include <string.h>
#include <sys/uio.h>
#include <unistd.h>

int main(void) {
    const char* path = "/data/host-io";
    enum { page = 4096, length = page * 2 + 13 };
    unsigned char expected[length], actual[length + 1];
    for (size_t i = 0; i < length; ++i)
        expected[i] = (unsigned char)(i * 31 + i / 13);
    int fd = open(path, O_CREAT | O_EXCL | O_RDWR, 0600);
    assert(fd >= 0);
    assert(write(fd, expected, length) == length);
    assert(fsync(fd) == 0);
    int original = dup(fd);
    assert(original >= 0 && close(fd) == 0);
    assert(unlink(path) == 0);
    int replacement = open(path, O_CREAT | O_EXCL | O_RDWR, 0600);
    assert(replacement == fd);
    assert(write(replacement, "new", 3) == 3);
    assert(fdatasync(replacement) == 0);

    memset(actual, 0x55, sizeof actual);
    struct iovec vectors[] = {{actual, page - 5}, {actual + page - 5, sizeof actual - page + 5}};
    assert(lseek(original, 0, SEEK_SET) == 0);
    assert(readv(original, vectors, 2) == length);
    assert(!memcmp(actual, expected, length) && actual[length] == 0x55);
    assert(pread(original, actual, 16, length - 7) == 7);
    assert(!memcmp(actual, expected + length - 7, 7));
    assert(lseek(original, 0, SEEK_CUR) == length);
    assert(pread(replacement, actual, 16, 0) == 3);
    assert(!memcmp(actual, "new", 3));
    assert(close(original) == 0 && close(replacement) == 0);
    assert(unlink(path) == 0);
    puts("native-host-io-ok");
    return 0;
}
