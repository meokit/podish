/* Normal Linux /dev/fuse ABI readiness and clone descriptor probe.
 * The only filesystem mounted by this binary is its own synthetic fixture.
 * Requires an empty /mnt/fuse mountpoint and the virtual FUSE device.
 */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <linux/fuse.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/epoll.h>
#include <sys/ioctl.h>
#include <sys/mount.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>
#define TARGET "/mnt/fuse"
#define BUF_SIZE (256 * 1024)

static void fail(const char* call) {
    fprintf(stderr, "FUSE_READY_FAIL %s errno=%d (%s)\n", call, errno, strerror(errno));
    exit(1);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x))                                                                                                      \
            fail(#x);                                                                                                  \
    } while (0)

static void send_reply(int fd, uint64_t unique, int error, const void* payload, size_t count) {
    unsigned char bytes[256];
    struct fuse_out_header head = {.len = (uint32_t)(sizeof(head) + count), .error = error, .unique = unique};
    CHECK(count <= sizeof(bytes) - sizeof(head));
    memcpy(bytes, &head, sizeof(head));
    if (count)
        memcpy(bytes + sizeof(head), payload, count);
    CHECK(write(fd, bytes, head.len) == (ssize_t)head.len);
}
static struct fuse_attr attr(uint64_t node) {
    struct fuse_attr a = {0};
    a.ino = node;
    a.mode = node == 1 ? S_IFDIR | 0755 : S_IFREG | 0644;
    a.size = node == 1 ? 0 : 17;
    a.nlink = node == 1 ? 2 : 1;
    a.uid = getuid();
    a.gid = getgid();
    a.blksize = 4096;
    a.blocks = node == 1 ? 0 : 1;
    return a;
}
static uint32_t receive_request(int fd, int replyfd) {
    static unsigned char bytes[BUF_SIZE];
    ssize_t count = read(fd, bytes, sizeof(bytes));
    CHECK(count >= (ssize_t)sizeof(struct fuse_in_header));
    struct fuse_in_header h;
    memcpy(&h, bytes, sizeof(h));
    CHECK(h.len == (uint32_t)count);
    switch (h.opcode) {
    case FUSE_INIT: {
        struct fuse_init_in init = {0};
        CHECK(count >= (ssize_t)sizeof(h) + 16);
        memcpy(&init, bytes + sizeof(h), 16);
        CHECK(init.major == 7);
        struct fuse_init_out out = {0};
        out.major = 7;
        out.minor = init.minor > 31 ? 31 : init.minor;
        out.max_readahead = init.max_readahead;
        out.max_background = 16;
        out.congestion_threshold = 12;
        out.max_write = 128 * 1024;
        out.time_gran = 1;
        send_reply(replyfd, h.unique, 0, &out, sizeof(out));
        break;
    }
    case FUSE_LOOKUP: {
        CHECK(h.nodeid == 1);
        const char expected[] = "fixture-file";
        CHECK(count == (ssize_t)(sizeof(h) + sizeof(expected)));
        CHECK(!memcmp(bytes + sizeof(h), expected, sizeof(expected)));
        struct fuse_entry_out entry = {0};
        entry.nodeid = 2;
        entry.generation = 1;
        entry.attr = attr(2);
        send_reply(replyfd, h.unique, 0, &entry, sizeof(entry));
        break;
    }
    case FUSE_GETATTR: {
        struct fuse_attr_out out = {0};
        CHECK(h.nodeid == 1 || h.nodeid == 2);
        out.attr = attr(h.nodeid);
        send_reply(replyfd, h.unique, 0, &out, sizeof(out));
        break;
    }
    case FUSE_FORGET:
        /* FORGET has no reply. */
        break;
    default:
        send_reply(replyfd, h.unique, -ENOSYS, NULL, 0);
        break;
    }
    return h.opcode;
}

/* bit 0: device readable; bit 1: child completion pipe readable */
static int ready(int fd, int done, int ep, int timeout) {
    int bits = 0;
    if (ep < 0) {
        struct pollfd fds[2] = {{.fd = fd, .events = POLLIN}, {.fd = done, .events = POLLIN}};
        int n = poll(fds, 2, timeout);
        CHECK(n >= 0);
        CHECK(!(fds[0].revents & (POLLERR | POLLHUP | POLLNVAL)));
        if (fds[0].revents & POLLIN)
            bits |= 1;
        if (fds[1].revents & POLLIN)
            bits |= 2;
        return bits;
    }
    struct epoll_event event[2];
    int n = epoll_wait(ep, event, 2, timeout);
    CHECK(n >= 0);
    for (int i = 0; i < n; i++) {
        if (event[i].data.u32 == 1) {
            CHECK(!(event[i].events & (EPOLLERR | EPOLLHUP)));
            if (event[i].events & EPOLLIN)
                bits |= 1;
        } else if (event[i].data.u32 == 2) {
            if (event[i].events & EPOLLIN)
                bits |= 2;
        } else
            fail("unexpected epoll token");
    }
    return bits;
}
static int ep_create(int fd, int done, uint32_t flags) {
    int ep = epoll_create1(EPOLL_CLOEXEC);
    CHECK(ep >= 0);
    struct epoll_event e = {.events = EPOLLIN | flags, .data.u32 = 1};
    CHECK(epoll_ctl(ep, EPOLL_CTL_ADD, fd, &e) == 0);
    if (done >= 0) {
        e.events = EPOLLIN;
        e.data.u32 = 2;
        CHECK(epoll_ctl(ep, EPOLL_CTL_ADD, done, &e) == 0);
    }
    return ep;
}
int main(int argc, char** argv) {
    CHECK(argc == 2);
    int is_clone = !strcmp(argv[1], "clone"), edge = !strcmp(argv[1], "epoll-edge"),
        oneshot = !strcmp(argv[1], "epoll-oneshot");
    int is_ep = !strcmp(argv[1], "epoll") || edge || oneshot;
    uint32_t epflags = (edge ? EPOLLET : 0) | (oneshot ? EPOLLONESHOT : 0);
    CHECK(is_clone || is_ep || !strcmp(argv[1], "poll"));
    int fd = open("/dev/fuse", O_RDWR | O_NONBLOCK | O_CLOEXEC);
    CHECK(fd >= 0);
    char options[128];
    snprintf(options, sizeof(options), "fd=%d,rootmode=40755,user_id=%u,group_id=%u,default_permissions", fd, getuid(),
             getgid());
    CHECK(mount("podish-readiness-fixture", TARGET, "fuse", MS_NOSUID | MS_NODEV, options) == 0);
    int ep = is_ep ? ep_create(fd, -1, epflags) : -1;
    struct pollfd out = {.fd = fd, .events = POLLIN | POLLOUT};
    CHECK(poll(&out, 1, 0) == 1 && (out.revents & POLLIN) && (out.revents & POLLOUT));
    CHECK(ready(fd, -1, ep, 0) == 1);
    if (edge || oneshot)
        CHECK(ready(fd, -1, ep, 0) == 0);
    CHECK(receive_request(fd, fd) == FUSE_INIT);
    out.revents = 0;
    CHECK(poll(&out, 1, 0) == 1 && !(out.revents & POLLIN) && (out.revents & POLLOUT));
    CHECK(ready(fd, -1, ep, 0) == 0);
    unsigned char empty[BUF_SIZE];
    CHECK(read(fd, empty, sizeof(empty)) == -1 && errno == EAGAIN);
    puts("FUSE_READY_INIT_READABLE_THEN_EMPTY");
    fflush(stdout);
    if (ep >= 0) {
        CHECK(close(ep) == 0);
        ep = -1;
    }

    if (is_clone) {
        int cloned = open("/dev/fuse", O_RDWR | O_NONBLOCK | O_CLOEXEC);
        CHECK(cloned >= 0);
        uint32_t old = (uint32_t)fd;
        if (ioctl(cloned, FUSE_DEV_IOC_CLONE, &old) < 0) {
            fprintf(stderr, "FUSE_CLONE_UNSUPPORTED errno=%d (%s)\n", errno, strerror(errno));
            CHECK(close(cloned) == 0);
            CHECK(umount(TARGET) == 0);
            CHECK(close(fd) == 0);
            return 77;
        }
        CHECK(ready(cloned, -1, -1, 0) == 0);
        /* Connection must survive closing original descriptor. */
        CHECK(close(fd) == 0);
        fd = cloned;
        puts("FUSE_CLONE_ORIGINAL_CLOSED");
        fflush(stdout);
    }

    int done[2];
    CHECK(pipe(done) == 0);
    if (is_ep || is_clone)
        ep = ep_create(fd, done[0], epflags);
    pid_t pid = fork();
    CHECK(pid >= 0);
    if (pid == 0) {
        close(done[0]);
        close(fd);
        if (ep >= 0)
            close(ep);
        usleep(100000);
        struct stat st;
        int result = stat(TARGET "/fixture-file", &st);
        if (result || !S_ISREG(st.st_mode) || st.st_size != 17) {
            fprintf(stderr, "FUSE_READY_CLIENT_STAT_FAIL result=%d errno=%d\n", result, errno);
            _exit(1);
        }
        if (write(done[1], "D", 1) != 1)
            _exit(2);
        close(done[1]);
        _exit(0);
    }
    close(done[1]);
    /* Child intentionally sleeps, so this is a blocking wake, not just polling
       an already populated queue. */
    int first = ready(fd, done[0], ep, 3000);
    CHECK(first & 1);
    unsigned requests = 0;
    int bits = first;
    for (unsigned loop = 0; loop < 16; loop++) {
        CHECK(bits != 0);
        if (bits & 1) {
            receive_request(fd, fd);
            ++requests;
            if (oneshot) {
                struct epoll_event arm = {.events = EPOLLIN | EPOLLONESHOT, .data.u32 = 1};
                CHECK(epoll_ctl(ep, EPOLL_CTL_MOD, fd, &arm) == 0);
            }
        }
        if (bits & 2)
            break;
        bits = ready(fd, done[0], ep, 3000);
    }
    CHECK(bits & 2);
    CHECK(requests >= 1);
    char marker;
    CHECK(read(done[0], &marker, 1) == 1 && marker == 'D');
    CHECK(close(done[0]) == 0);
    int status;
    CHECK(waitpid(pid, &status, 0) == pid && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    printf("FUSE_READY_BLOCKING_WAKE method=%s requests=%u\n", argv[1], requests);
    CHECK(umount(TARGET) == 0);
    /* Disconnected /dev/fuse descriptor signals ERROR, even unrequested. */
    if (ep >= 0) {
        struct epoll_event event[2];
        int n = epoll_wait(ep, event, 2, 1000);
        CHECK(n > 0);
        int err = 0;
        for (int i = 0; i < n; i++)
            if (event[i].data.u32 == 1 && (event[i].events & EPOLLERR))
                err = 1;
        CHECK(err);
        CHECK(close(ep) == 0);
    } else {
        struct pollfd p = {.fd = fd, .events = POLLIN};
        CHECK(poll(&p, 1, 1000) > 0 && (p.revents & POLLERR));
    }
    CHECK(close(fd) == 0);
    printf("FUSE_READY_PASS %s\n", argv[1]);
    return 0;
}
