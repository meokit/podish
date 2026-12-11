// Ordinary guest filesystem capacity probe in a disposable synthetic rootfs.
// No package installation, Android framework or gameplay evidence.
#include <fcntl.h>
#include <stdio.h>
#include <sys/statfs.h>
#include <unistd.h>

static int valid(const struct statfs* s) {
    return s->f_bsize == 4096 && s->f_blocks > 0 && s->f_bavail > 0 && s->f_bavail <= s->f_bfree &&
           s->f_bfree <= s->f_blocks;
}
static void report(const char* which, const struct statfs* s) {
    printf("%s blocks=%llu free=%llu available=%llu block_size=%ld\n", which, (unsigned long long)s->f_blocks,
           (unsigned long long)s->f_bfree, (unsigned long long)s->f_bavail, (long)s->f_bsize);
}
int main(void) {
    struct statfs root, opened, written;
    char data[4096] = {1};
    if (statfs("/", &root) || !valid(&root)) {
        puts("FAIL: root capacity unavailable");
        return 1;
    }
    report("statfs", &root);
    int fd = open("/capacity-probe.dat", O_CREAT | O_EXCL | O_RDWR, 0600);
    if (fd < 0 || fstatfs(fd, &opened) || !valid(&opened) || opened.f_blocks != root.f_blocks) {
        puts("FAIL: file capacity unavailable or inconsistent");
        return 1;
    }
    report("fstatfs", &opened);
    if (write(fd, data, sizeof(data)) != sizeof(data) || fstatfs(fd, &written) || !valid(&written) ||
        written.f_blocks != opened.f_blocks) {
        puts("FAIL: file write or capacity query");
        return 1;
    }
    report("after write", &written);
    close(fd);
    if (unlink("/capacity-probe.dat")) {
        puts("FAIL: cleanup");
        return 1;
    }
    puts("PASS: actual guest root statfs and fstatfs");
    return 0;
}
