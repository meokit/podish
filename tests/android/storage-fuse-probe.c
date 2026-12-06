/* Bionic /dev/fuse diagnostic for a private, flat regular-file test directory.
 * This is not MediaProvider or a production emulated-storage daemon.
 * VFS default_permissions enforces guest DAC; no app permissions are changed.
 */
#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/fuse.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mount.h>
#include <sys/stat.h>
#include <sys/uio.h>
#include <unistd.h>

#define MAX_IO (1024 * 1024)
#define MAX_NODES 2048
static int backing, device;
static unsigned char request[MAX_IO + 4096], response[MAX_IO];
static char names[MAX_NODES][256];
static unsigned next_node = 2;
static unsigned ttl;

static int name_valid(const char* name, size_t size) {
    const char* end = memchr(name, 0, size);
    return end && end != name && end - name < 256 && !strchr(name, '/') && strcmp(name, ".") && strcmp(name, "..");
}

static unsigned lookup_node(const char* name) {
    for (unsigned i = 2; i < next_node; i++)
        if (!strcmp(names[i], name))
            return i;
    if (next_node == MAX_NODES)
        return 0;
    strcpy(names[next_node], name);
    return next_node++;
}

static const char* node_name(uint64_t node) {
    return node == 1 ? "." : node >= 2 && node < next_node && names[node][0] ? names[node] : NULL;
}

static struct fuse_attr make_attr(const struct stat* st) {
    return (struct fuse_attr){.ino = st->st_ino,
                              .size = st->st_size,
                              .blocks = st->st_blocks,
                              .atime = st->st_atim.tv_sec,
                              .mtime = st->st_mtim.tv_sec,
                              .ctime = st->st_ctim.tv_sec,
                              .atimensec = st->st_atim.tv_nsec,
                              .mtimensec = st->st_mtim.tv_nsec,
                              .ctimensec = st->st_ctim.tv_nsec,
                              .mode = st->st_mode,
                              .nlink = st->st_nlink,
                              .uid = st->st_uid,
                              .gid = st->st_gid,
                              .blksize = st->st_blksize};
}

static int reply(uint64_t unique, int error, const void* payload, size_t size) {
    struct fuse_out_header head = {.len = sizeof(head) + size, .error = error, .unique = unique};
    struct iovec iov[2] = {{&head, sizeof(head)}, {(void*)payload, size}};
    return writev(device, iov, size ? 2 : 1) == head.len ? 0 : -1;
}

static int serve(const struct fuse_in_header* h, const unsigned char* body, size_t len) {
    const char* name = node_name(h->nodeid);
    struct stat st;
    int fd, rc;
#define SEND(value) return reply(h->unique, 0, &(value), sizeof(value))
#define ERR(error) return reply(h->unique, -(error), NULL, 0)
#define OK() return reply(h->unique, 0, NULL, 0)
#define REQUIRE(n)                                                                                                     \
    do {                                                                                                               \
        if (len < (n)) {                                                                                               \
            ERR(EINVAL);                                                                                               \
        }                                                                                                              \
    } while (0)
    switch (h->opcode) {
    case FUSE_INIT: {
        REQUIRE(16);
        const struct fuse_init_in* in = (const void*)body;
        struct fuse_init_out out = {.major = 7,
                                    .minor = in->minor < 31 ? in->minor : 31,
                                    .max_readahead = in->max_readahead,
                                    .flags = in->flags & (FUSE_BIG_WRITES | FUSE_MAX_PAGES),
                                    .max_write = MAX_IO,
                                    .max_pages = 256,
                                    .time_gran = 1};
        fprintf(stderr, "BIONIC_FUSE_INIT ttl=%u flags=%x max_write=%u\n", ttl, out.flags, out.max_write);
        SEND(out);
    }
    case FUSE_FORGET:
        return 0;
    case FUSE_LOOKUP: {
        const char* child = (const char*)body;
        if (h->nodeid != 1 || !name_valid(child, len)) {
            ERR(ENOENT);
        }
        if (fstatat(backing, child, &st, AT_SYMLINK_NOFOLLOW) != 0) {
            ERR(errno);
        }
        if (!S_ISREG(st.st_mode)) {
            ERR(EOPNOTSUPP);
        }
        unsigned node = lookup_node(child);
        if (!node) {
            ERR(ENOSPC);
        }
        struct fuse_entry_out out = {
            .nodeid = node, .generation = 1, .entry_valid = ttl, .attr_valid = ttl, .attr = make_attr(&st)};
        SEND(out);
    }
    case FUSE_GETATTR: {
        REQUIRE(sizeof(struct fuse_getattr_in));
        const struct fuse_getattr_in* in = (const void*)body;
        if (in->getattr_flags & FUSE_GETATTR_FH)
            rc = fstat((int)in->fh, &st);
        else if (name)
            rc = fstatat(backing, name, &st, AT_SYMLINK_NOFOLLOW);
        else {
            ERR(ENOENT);
        }
        if (rc) {
            ERR(errno);
        }
        struct fuse_attr_out out = {.attr_valid = ttl, .attr = make_attr(&st)};
        SEND(out);
    }
    case FUSE_CREATE: {
        REQUIRE(sizeof(struct fuse_create_in) + 1);
        const struct fuse_create_in* in = (const void*)body;
        const char* child = (const char*)(body + sizeof(*in));
        if (h->nodeid != 1 || !name_valid(child, len - sizeof(*in))) {
            ERR(EINVAL);
        }
        fd = openat(backing, child, in->flags | O_CREAT | O_NOFOLLOW | O_CLOEXEC, in->mode & 0777);
        if (fd < 0) {
            ERR(errno);
        }
        if (fstat(fd, &st)) {
            int error = errno;
            close(fd);
            ERR(error);
        }
        unsigned node = lookup_node(child);
        if (!node) {
            close(fd);
            ERR(ENOSPC);
        }
        struct {
            struct fuse_entry_out entry;
            struct fuse_open_out open;
        } out = {
            .entry = {.nodeid = node, .generation = 1, .entry_valid = ttl, .attr_valid = ttl, .attr = make_attr(&st)},
            .open = {.fh = fd}};
        SEND(out);
    }
    case FUSE_OPEN: {
        REQUIRE(sizeof(struct fuse_open_in));
        const struct fuse_open_in* in = (const void*)body;
        if (!name || h->nodeid == 1) {
            ERR(ENOENT);
        }
        fd = openat(backing, name, in->flags | O_NOFOLLOW | O_CLOEXEC);
        if (fd < 0) {
            ERR(errno);
        }
        struct fuse_open_out out = {.fh = fd};
        SEND(out);
    }
    case FUSE_OPENDIR: {
        if (h->nodeid != 1) {
            ERR(ENOTDIR);
        }
        fd = openat(backing, ".", O_RDONLY | O_DIRECTORY | O_CLOEXEC);
        if (fd < 0) {
            ERR(errno);
        }
        DIR* dir = fdopendir(fd);
        if (!dir) {
            int error = errno;
            close(fd);
            ERR(error);
        }
        struct fuse_open_out out = {.fh = (uintptr_t)dir};
        SEND(out);
    }
    case FUSE_READDIR: {
        REQUIRE(sizeof(struct fuse_read_in));
        const struct fuse_read_in* in = (const void*)body;
        if (h->nodeid != 1 || in->size > MAX_IO) {
            ERR(EINVAL);
        }
        DIR* dir = (DIR*)(uintptr_t)in->fh;
        seekdir(dir, (long)in->offset);
        size_t used = 0;
        struct dirent* entry;
        errno = 0;
        while ((entry = readdir(dir)) != NULL) {
            size_t size = FUSE_DIRENT_ALIGN(FUSE_NAME_OFFSET + strlen(entry->d_name));
            if (size > in->size - used)
                break;
            struct fuse_dirent* out = (void*)(response + used);
            memset(out, 0, size);
            out->ino = entry->d_ino;
            out->off = telldir(dir);
            out->type = entry->d_type;
            out->namelen = strlen(entry->d_name);
            memcpy(out->name, entry->d_name, out->namelen);
            used += size;
        }
        if (!entry && errno) {
            ERR(errno);
        }
        return reply(h->unique, 0, response, used);
    }
    case FUSE_RELEASEDIR: {
        REQUIRE(sizeof(struct fuse_release_in));
        const struct fuse_release_in* in = (const void*)body;
        if (h->nodeid != 1) {
            ERR(ENOTDIR);
        }
        if (closedir((DIR*)(uintptr_t)in->fh)) {
            ERR(errno);
        }
        OK();
    }
    case FUSE_READ: {
        REQUIRE(sizeof(struct fuse_read_in));
        const struct fuse_read_in* in = (const void*)body;
        if (in->size > MAX_IO) {
            ERR(EINVAL);
        }
        ssize_t n = pread((int)in->fh, response, in->size, in->offset);
        if (n < 0) {
            ERR(errno);
        }
        return reply(h->unique, 0, response, n);
    }
    case FUSE_WRITE: {
        REQUIRE(sizeof(struct fuse_write_in));
        const struct fuse_write_in* in = (const void*)body;
        if (in->size > len - sizeof(*in)) {
            ERR(EINVAL);
        }
        ssize_t n = pwrite((int)in->fh, body + sizeof(*in), in->size, in->offset);
        if (n < 0) {
            ERR(errno);
        }
        struct fuse_write_out out = {.size = n};
        SEND(out);
    }
    case FUSE_SETATTR: {
        REQUIRE(sizeof(struct fuse_setattr_in));
        const struct fuse_setattr_in* in = (const void*)body;
        if (in->valid & ~(FATTR_FH | FATTR_MODE | FATTR_UID | FATTR_GID | FATTR_SIZE | FATTR_LOCKOWNER)) {
            ERR(ENOSYS);
        }
        if (in->valid & FATTR_FH)
            fd = (int)in->fh;
        else {
            if (!name) {
                ERR(ENOENT);
            }
            fd = openat(backing, name, O_RDWR | O_NOFOLLOW | O_CLOEXEC);
            if (fd < 0) {
                ERR(errno);
            }
        }
        rc = 0;
        if (in->valid & FATTR_MODE)
            rc = fchmod(fd, in->mode & 0777);
        if (!rc && (in->valid & (FATTR_UID | FATTR_GID)))
            rc = fchown(fd, in->valid & FATTR_UID ? in->uid : (uid_t)-1, in->valid & FATTR_GID ? in->gid : (gid_t)-1);
        if (!rc && (in->valid & FATTR_SIZE))
            rc = ftruncate(fd, in->size);
        if (!rc)
            rc = fstat(fd, &st);
        int saved = errno;
        if (!(in->valid & FATTR_FH))
            close(fd);
        if (rc) {
            ERR(saved);
        }
        struct fuse_attr_out out = {.attr_valid = ttl, .attr = make_attr(&st)};
        SEND(out);
    }
    case FUSE_FLUSH:
        OK();
    case FUSE_RELEASE: {
        REQUIRE(sizeof(struct fuse_release_in));
        const struct fuse_release_in* in = (const void*)body;
        if (close((int)in->fh)) {
            ERR(errno);
        }
        OK();
    }
    case FUSE_FSYNC: {
        REQUIRE(sizeof(struct fuse_fsync_in));
        const struct fuse_fsync_in* in = (const void*)body;
        if (fsync((int)in->fh)) {
            ERR(errno);
        }
        OK();
    }
    case FUSE_RENAME: {
        REQUIRE(sizeof(struct fuse_rename_in) + 3);
        const struct fuse_rename_in* in = (const void*)body;
        const char* old = (const char*)(body + sizeof(*in));
        size_t remaining = len - sizeof(*in);
        if (h->nodeid != 1 || in->newdir != 1 || !name_valid(old, remaining)) {
            ERR(EINVAL);
        }
        size_t oldlen = strlen(old) + 1;
        const char* newname = old + oldlen;
        if (!name_valid(newname, remaining - oldlen)) {
            ERR(EINVAL);
        }
        if (renameat(backing, old, backing, newname)) {
            ERR(errno);
        }
        for (unsigned i = 2; i < next_node; i++) {
            if (!strcmp(names[i], newname))
                names[i][0] = 0;
            if (!strcmp(names[i], old))
                strcpy(names[i], newname);
        }
        OK();
    }
    case FUSE_UNLINK: {
        const char* child = (const char*)body;
        if (h->nodeid != 1 || !name_valid(child, len)) {
            ERR(EINVAL);
        }
        if (unlinkat(backing, child, 0)) {
            ERR(errno);
        }
        for (unsigned i = 2; i < next_node; i++)
            if (!strcmp(names[i], child))
                names[i][0] = 0;
        OK();
    }
    default:
        ERR(ENOSYS);
    }
#undef SEND
#undef ERR
#undef OK
#undef REQUIRE
}

int main(int argc, char** argv) {
    if (argc != 4)
        return 2;
    ttl = !strcmp(argv[3], "1") ? 1 : 0;
    backing = open(argv[1], O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    device = open("/dev/fuse", O_RDWR | O_CLOEXEC);
    if (backing < 0 || device < 0) {
        perror("open backing/device");
        return 1;
    }
    char options[256];
    snprintf(options, sizeof(options),
             "fd=%d,rootmode=40755,user_id=0,group_id=0,default_permissions,allow_other,max_read=%d", device, MAX_IO);
    if (mount("podish-storage-probe", argv[2], "fuse", MS_NOSUID | MS_NODEV, options)) {
        perror("mount fuse");
        return 1;
    }
    for (;;) {
        ssize_t count = read(device, request, sizeof(request));
        if (count < 0 && errno == EINTR)
            continue;
        if (count < 0 && (errno == ENODEV || errno == ENOTCONN))
            return 0;
        if (count < (ssize_t)sizeof(struct fuse_in_header)) {
            perror("read fuse");
            return 1;
        }
        struct fuse_in_header h;
        memcpy(&h, request, sizeof(h));
        if (h.len != count || serve(&h, request + sizeof(h), count - sizeof(h))) {
            perror("reply fuse");
            return 1;
        }
    }
}
