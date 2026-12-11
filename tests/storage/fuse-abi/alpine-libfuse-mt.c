/* Real libfuse3 high-level multithreaded session, synthetic read-only fixture.
 * Four guest clients read distinct immutable files. Callback instrumentation
 * proves simultaneous reads on distinct daemon threads, not merely thread creation.
 */
#define _GNU_SOURCE
#define FUSE_USE_VERSION 35
#include <errno.h>
#include <fcntl.h>
#include <fuse.h>
#include <pthread.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>

static pthread_mutex_t state_lock = PTHREAD_MUTEX_INITIALIZER;
static long tids[32];
static unsigned tid_count, active, peak, reads;

static int file_number(const char* path) {
    return path && strlen(path) == 6 && !strncmp(path, "/file", 5) && path[5] >= '0' && path[5] <= '3' ? path[5] - '0'
                                                                                                       : -1;
}
static int getattr_cb(const char* path, struct stat* st, struct fuse_file_info* fi) {
    (void)fi;
    memset(st, 0, sizeof(*st));
    st->st_uid = getuid();
    st->st_gid = getgid();
    if (!strcmp(path, "/")) {
        st->st_mode = S_IFDIR | 0755;
        st->st_nlink = 2;
        st->st_ino = 1;
        return 0;
    }
    int n = file_number(path);
    if (n < 0)
        return -ENOENT;
    st->st_mode = S_IFREG | 0444;
    st->st_nlink = 1;
    st->st_size = 10;
    st->st_ino = 2 + n;
    st->st_blocks = 1;
    st->st_blksize = 4096;
    return 0;
}
static int open_cb(const char* path, struct fuse_file_info* fi) {
    if (file_number(path) < 0)
        return -ENOENT;
    if ((fi->flags & O_ACCMODE) != O_RDONLY)
        return -EROFS;
    fi->direct_io = 1;
    return 0;
}
static int read_cb(const char* path, char* out, size_t size, off_t offset, struct fuse_file_info* fi) {
    (void)fi;
    int n = file_number(path);
    if (n < 0)
        return -ENOENT;
    if (offset < 0)
        return -EINVAL;
    if (offset >= 10)
        return 0;
    long tid = syscall(SYS_gettid);
    pthread_mutex_lock(&state_lock);
    unsigned i = 0;
    for (; i < tid_count; i++)
        if (tids[i] == tid)
            break;
    if (i == tid_count && tid_count < sizeof(tids) / sizeof(tids[0]))
        tids[tid_count++] = tid;
    active++;
    if (active > peak)
        peak = active;
    reads++;
    pthread_mutex_unlock(&state_lock);
    /* Each read has a bounded scheduling point; concurrent readers should
       overlap in the libfuse thread pool. */
    usleep(100000);
    char text[16];
    int length = snprintf(text, sizeof(text), "fixture-%d\n", n);
    if (size > (size_t)(length - offset))
        size = (size_t)(length - offset);
    memcpy(out, text + offset, size);
    pthread_mutex_lock(&state_lock);
    active--;
    pthread_mutex_unlock(&state_lock);
    return (int)size;
}
static void* init_cb(struct fuse_conn_info* info, struct fuse_config* config) {
    config->entry_timeout = 0;
    config->attr_timeout = 0;
    config->negative_timeout = 0;
    fprintf(stderr, "FUSE_MT_INIT protocol=%u.%u\n", info->proto_major, info->proto_minor);
    fflush(stderr);
    return NULL;
}
static void destroy_cb(void* unused) {
    (void)unused;
    fprintf(stderr, "FUSE_MT_CALLBACKS tids=%u peak=%u reads=%u\n", tid_count, peak, reads);
    fflush(stderr);
}
static const struct fuse_operations ops = {
    .init = init_cb, .destroy = destroy_cb, .getattr = getattr_cb, .open = open_cb, .read = read_cb};
int main(int argc, char** argv) {
    return fuse_main(argc, argv, &ops, NULL);
}
