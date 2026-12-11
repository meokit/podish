/*
 * A real libfuse3 userspace filesystem for the isolated Alpine guest tests.
 * The backing directory is guest /data/fuse-backing, never a host path.
 * It deliberately uses the standard libfuse high-level ABI, rather than
 * testing only a custom request encoder.
 */
#define _GNU_SOURCE
#define FUSE_USE_VERSION 35
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <fuse.h>
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/statvfs.h>
#include <sys/xattr.h>
#include <unistd.h>

static unsigned long long requests;
static const char backing[] = "/data/fuse-backing";

static int backing_path(const char* path, char result[PATH_MAX]) {
    ++requests;
    if (!path || path[0] != '/')
        return -EINVAL;
    for (const char* p = path; *p; ++p) {
        if (*p == '/' && p[1] == '.' && p[2] == '.' && (p[3] == '/' || p[3] == 0))
            return -EINVAL;
    }
    int n = snprintf(result, PATH_MAX, "%s%s", backing, path);
    return n >= 0 && n < PATH_MAX ? 0 : -ENAMETOOLONG;
}

#define PATH_OR_RETURN(path)                                                                                           \
    char full[PATH_MAX];                                                                                               \
    int rc = backing_path(path, full);                                                                                 \
    if (rc)                                                                                                            \
    return rc
#define RET(call) ((call) < 0 ? -errno : 0)

static void* probe_init(struct fuse_conn_info* connection, struct fuse_config* config) {
    config->entry_timeout = 0;
    config->attr_timeout = 0;
    config->negative_timeout = 0;
    config->use_ino = 1;
    fprintf(stderr, "LIBFUSE_INIT protocol=%u.%u max_write=%u capable=%x want=%x\n", connection->proto_major,
            connection->proto_minor, connection->max_write, connection->capable, connection->want);
    fflush(stderr);
    return NULL;
}

static void probe_destroy(void* ignored) {
    (void)ignored;
    fprintf(stderr, "LIBFUSE_DESTROY backing_requests=%llu\n", requests);
    fflush(stderr);
}

static int probe_getattr(const char* path, struct stat* attr, struct fuse_file_info* info) {
    if (info)
        return RET(fstat((int)info->fh, attr));
    PATH_OR_RETURN(path);
    return RET(lstat(full, attr));
}
static int probe_readlink(const char* path, char* output, size_t size) {
    PATH_OR_RETURN(path);
    if (size == 0)
        return -EINVAL;
    ssize_t n = readlink(full, output, size - 1);
    if (n < 0)
        return -errno;
    output[n] = 0;
    return 0;
}
static int probe_mkdir(const char* path, mode_t mode) {
    PATH_OR_RETURN(path);
    return RET(mkdir(full, mode));
}
static int probe_mknod(const char* path, mode_t mode, dev_t device) {
    PATH_OR_RETURN(path);
    if (S_ISREG(mode)) {
        int fd = open(full, O_CREAT | O_EXCL | O_WRONLY, mode);
        if (fd < 0)
            return -errno;
        return RET(close(fd));
    }
    if (S_ISFIFO(mode))
        return RET(mkfifo(full, mode));
    return RET(mknod(full, mode, device));
}
static int probe_unlink(const char* path) {
    PATH_OR_RETURN(path);
    return RET(unlink(full));
}
static int probe_rmdir(const char* path) {
    PATH_OR_RETURN(path);
    return RET(rmdir(full));
}
static int probe_symlink(const char* target, const char* path) {
    PATH_OR_RETURN(path);
    return RET(symlink(target, full));
}
static int probe_rename(const char* old, const char* new, unsigned flags) {
    PATH_OR_RETURN(old);
    char dest[PATH_MAX];
    if ((rc = backing_path(new, dest)) != 0)
        return rc;
    if (flags)
        return -EINVAL;
    return RET(rename(full, dest));
}
static int probe_link(const char* old, const char* new) {
    PATH_OR_RETURN(old);
    char dest[PATH_MAX];
    if ((rc = backing_path(new, dest)) != 0)
        return rc;
    return RET(link(full, dest));
}
static int probe_chmod(const char* path, mode_t mode, struct fuse_file_info* info) {
    if (info)
        return RET(fchmod((int)info->fh, mode));
    PATH_OR_RETURN(path);
    return RET(chmod(full, mode));
}
static int probe_chown(const char* path, uid_t uid, gid_t gid, struct fuse_file_info* info) {
    if (info)
        return RET(fchown((int)info->fh, uid, gid));
    PATH_OR_RETURN(path);
    return RET(lchown(full, uid, gid));
}
static int probe_truncate(const char* path, off_t size, struct fuse_file_info* info) {
    if (info)
        return RET(ftruncate((int)info->fh, size));
    PATH_OR_RETURN(path);
    return RET(truncate(full, size));
}
static int probe_utimens(const char* path, const struct timespec times[2], struct fuse_file_info* info) {
    if (info)
        return RET(futimens((int)info->fh, times));
    PATH_OR_RETURN(path);
    return RET(utimensat(AT_FDCWD, full, times, AT_SYMLINK_NOFOLLOW));
}
static int probe_open(const char* path, struct fuse_file_info* info) {
    PATH_OR_RETURN(path);
    int fd = open(full, info->flags);
    if (fd < 0)
        return -errno;
    info->fh = (uint64_t)fd;
    return 0;
}
static int probe_create(const char* path, mode_t mode, struct fuse_file_info* info) {
    PATH_OR_RETURN(path);
    int fd = open(full, info->flags | O_CREAT, mode);
    if (fd < 0)
        return -errno;
    info->fh = (uint64_t)fd;
    return 0;
}
static int probe_read(const char* path, char* buf, size_t count, off_t off, struct fuse_file_info* info) {
    (void)path;
    ++requests;
    ssize_t n = pread((int)info->fh, buf, count, off);
    return n < 0 ? -errno : (int)n;
}
static int probe_write(const char* path, const char* buf, size_t count, off_t off, struct fuse_file_info* info) {
    (void)path;
    ++requests;
    ssize_t n = pwrite((int)info->fh, buf, count, off);
    return n < 0 ? -errno : (int)n;
}
static int probe_flush(const char* path, struct fuse_file_info* info) {
    (void)path;
    int fd = dup((int)info->fh);
    return fd < 0 ? -errno : RET(close(fd));
}
static int probe_release(const char* path, struct fuse_file_info* info) {
    (void)path;
    return RET(close((int)info->fh));
}
static int probe_fsync(const char* path, int datasync, struct fuse_file_info* info) {
    (void)path;
    return RET(datasync ? fdatasync((int)info->fh) : fsync((int)info->fh));
}
static int probe_statfs(const char* path, struct statvfs* result) {
    PATH_OR_RETURN(path);
    return RET(statvfs(full, result));
}
static int probe_readdir(const char* path, void* output, fuse_fill_dir_t fill, off_t off, struct fuse_file_info* info,
                         enum fuse_readdir_flags flags) {
    (void)info;
    (void)flags;
    PATH_OR_RETURN(path);
    DIR* dir = opendir(full);
    if (!dir)
        return -errno;
    if (off)
        seekdir(dir, off);
    struct dirent* entry;
    errno = 0;
    while ((entry = readdir(dir)) != NULL) {
        struct stat attr = {0};
        attr.st_ino = entry->d_ino;
        attr.st_mode = (mode_t)entry->d_type << 12;
        if (fill(output, entry->d_name, &attr, telldir(dir), 0))
            break;
    }
    int error = errno;
    closedir(dir);
    return error ? -error : 0;
}
static int probe_access(const char* path, int mask) {
    PATH_OR_RETURN(path);
    return RET(access(full, mask));
}
static int probe_setxattr(const char* path, const char* name, const char* value, size_t size, int flags) {
    PATH_OR_RETURN(path);
    return RET(lsetxattr(full, name, value, size, flags));
}
static int probe_getxattr(const char* path, const char* name, char* value, size_t size) {
    PATH_OR_RETURN(path);
    ssize_t n = lgetxattr(full, name, value, size);
    return n < 0 ? -errno : (int)n;
}
static int probe_listxattr(const char* path, char* list, size_t size) {
    PATH_OR_RETURN(path);
    ssize_t n = llistxattr(full, list, size);
    return n < 0 ? -errno : (int)n;
}
static int probe_removexattr(const char* path, const char* name) {
    PATH_OR_RETURN(path);
    return RET(lremovexattr(full, name));
}

static const struct fuse_operations operations = {.init = probe_init,
                                                  .destroy = probe_destroy,
                                                  .getattr = probe_getattr,
                                                  .readlink = probe_readlink,
                                                  .mkdir = probe_mkdir,
                                                  .mknod = probe_mknod,
                                                  .unlink = probe_unlink,
                                                  .rmdir = probe_rmdir,
                                                  .symlink = probe_symlink,
                                                  .rename = probe_rename,
                                                  .link = probe_link,
                                                  .chmod = probe_chmod,
                                                  .chown = probe_chown,
                                                  .truncate = probe_truncate,
                                                  .utimens = probe_utimens,
                                                  .open = probe_open,
                                                  .create = probe_create,
                                                  .read = probe_read,
                                                  .write = probe_write,
                                                  .flush = probe_flush,
                                                  .release = probe_release,
                                                  .fsync = probe_fsync,
                                                  .statfs = probe_statfs,
                                                  .readdir = probe_readdir,
                                                  .access = probe_access,
                                                  .setxattr = probe_setxattr,
                                                  .getxattr = probe_getxattr,
                                                  .listxattr = probe_listxattr,
                                                  .removexattr = probe_removexattr};

int main(int argc, char** argv) {
    return fuse_main(argc, argv, &operations, NULL);
}
