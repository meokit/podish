// Keep one inode alive across rename, unlink, fork and the last file close.
#define _GNU_SOURCE
#undef NDEBUG
#include <assert.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>

enum { page = 4096, size = 3 * page };

int main(int argc, char** argv) {
    assert(argc == 2);
    if (!strcmp(argv[1], "/tmp"))
        assert(mkdir("/tmp", 01777) == 0 || errno == EEXIST);
    char path[128];
    int n = snprintf(path, sizeof path, "%s/native-fs-XXXXXX", argv[1]);
    assert(n > 0 && (size_t)n < sizeof path);
    assert(mkdtemp(path));
    int dir = open(path, O_DIRECTORY | O_RDONLY);
    assert(dir >= 0);
    int fd = openat(dir, "source", O_RDWR | O_CREAT | O_EXCL, 0600);
    assert(fd >= 0);
    assert(ftruncate(fd, size) == 0);
    assert(pwrite(fd, "abcd", 4, 0) == 4);
    int other = dup(fd);
    char buf[4];
    assert(other >= 0 && read(other, buf, 2) == 2);
    assert(read(fd, buf + 2, 2) == 2 && memcmp(buf, "abcd", 4) == 0);
    assert(renameat(dir, "source", dir, "target") == 0);
    int reopened = openat(dir, "target", O_RDONLY);
    assert(reopened >= 0 && read(reopened, buf, 1) == 1 && buf[0] == 'a');
    assert(unlinkat(dir, "target", 0) == 0);
    assert(openat(dir, "target", O_RDONLY) == -1 && errno == ENOENT);
    assert(close(dir) == 0 && rmdir(path) == 0);

    unsigned char* shared = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    if (shared == MAP_FAILED)
        perror("shared mmap");
    unsigned char* local = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_PRIVATE, other, 0);
    if (local == MAP_FAILED)
        perror("private mmap");
    assert(shared != MAP_FAILED && local != MAP_FAILED);
    assert(shared[0] == 'a' && local[0] == 'a');
    local[0] = 0x71;
    shared[page + 4] = 0x31;
    assert(msync(shared, size, MS_SYNC) == 0);
    assert(pread(reopened, buf, 1, page + 4) == 1 && buf[0] == 0x31);
    assert(close(reopened) == 0 && close(fd) == 0 && close(other) == 0);

    pid_t child = fork();
    assert(child >= 0);
    if (child == 0) {
        assert(local[0] == 0x71 && shared[page + 4] == 0x31);
        local[0] = 0x72;
        shared[2 * page] = 0x45;
        assert(local[0] == 0x72 && shared[0] == 'a');
        _exit(0);
    }
    int status;
    assert(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    assert(local[0] == 0x71 && shared[2 * page] == 0x45);
    // The mapped file is unlinked and all descriptors are closed. The
    // fork alias dirtied the last page. Its partial range must remain valid.
    assert(msync(shared + 2 * page, 1, MS_ASYNC) == 0);
    assert(msync(shared + 2 * page, 1, MS_SYNC) == 0);
    assert(mprotect(local + page, page, PROT_READ) == 0);
    assert(munmap(local + page, page) == 0);
    assert(msync(local, size, MS_SYNC) == -1 && errno == ENOMEM);
    assert(local[0] == 0x71);
    assert(munmap(local, page) == 0 && munmap(local + 2 * page, page) == 0);
    assert(munmap(shared, size) == 0);
    puts("native-vfs-mm-ok");
    return 0;
}
