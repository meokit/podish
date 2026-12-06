// Read-only inspection of Linux kernel interfaces used by stock Android lmkd.
// Run in an ordinary Browser ARM64 guest; this does not start or simulate lmkd.
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>

static int probe(const char* path) {
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    if (fd < 0) {
        printf("%s: open errno=%d (%s)\n", path, errno, strerror(errno));
        return -1;
    }
    char one;
    ssize_t result = read(fd, &one, sizeof(one));
    int read_errno = errno;
    close(fd);
    if (result < 0) {
        printf("%s: read errno=%d (%s)\n", path, read_errno, strerror(read_errno));
        return -1;
    }
    printf("%s: readable (%zd byte probe)\n", path, result);
    return result > 0 ? 0 : -1;
}

int main(void) {
    // A working procfs is the control; absent lmkd interfaces aren't a test failure.
    if (probe("/proc/meminfo") != 0)
        return 1;
    (void)probe("/proc/pressure/memory");
    (void)probe("/proc/pressure/cpu");
    (void)probe("/proc/self/oom_score_adj");
    (void)probe("/sys/module/lowmemorykiller/parameters/adj");
    (void)probe("/sys/module/lowmemorykiller/parameters/minfree");
    (void)probe("/sys/fs/cgroup/memory/memory.pressure_level");
    (void)probe("/dev/memcg/memory.pressure_level");
    puts("PASS lmkd capability probe");
    return 0;
}
