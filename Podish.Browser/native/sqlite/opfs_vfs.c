/* Exclusive worker-owned OPFS SQLite VFS. WAL uses exclusive locking mode
 * (SQLite VFS version 1 deliberately does not provide shared-memory methods). */
#include "sqlite3.h"
#include <math.h>
#include <string.h>

extern int podish_opfs_open(const char* path, int create);
extern int podish_opfs_close(const char* path);
extern int podish_opfs_read(const char* path, double offset, void* buffer, int length);
extern int podish_opfs_write(const char* path, double offset, const void* buffer, int length);
extern int podish_opfs_truncate(const char* path, double size);
extern int podish_opfs_flush(const char* path);
extern double podish_opfs_size(const char* path);
extern int podish_opfs_exists(const char* path);
extern int podish_opfs_delete(const char* path);

#define PATH_CAPACITY 256
typedef struct {
    sqlite3_file base;
    char path[PATH_CAPACITY];
    int lock;
    int delete_on_close;
} OpfsFile;

static int close_file(sqlite3_file* file) {
    OpfsFile* f = (OpfsFile*)file;
    int rc = podish_opfs_close(f->path);
    if (f->delete_on_close && podish_opfs_delete(f->path) < 0)
        rc = -1;
    return rc < 0 ? SQLITE_IOERR_CLOSE : SQLITE_OK;
}
static int read_file(sqlite3_file* file, void* buffer, int length, sqlite3_int64 offset) {
    int n = podish_opfs_read(((OpfsFile*)file)->path, (double)offset, buffer, length);
    if (n < 0 || n > length)
        return SQLITE_IOERR_READ;
    if (n == length)
        return SQLITE_OK;
    memset((char*)buffer + n, 0, (size_t)(length - n));
    return SQLITE_IOERR_SHORT_READ;
}
static int write_file(sqlite3_file* file, const void* buffer, int length, sqlite3_int64 offset) {
    int n = podish_opfs_write(((OpfsFile*)file)->path, (double)offset, buffer, length);
    if (n == -28)
        return SQLITE_FULL;
    return n == length ? SQLITE_OK : SQLITE_IOERR_WRITE;
}
static int truncate_file(sqlite3_file* file, sqlite3_int64 size) {
    int rc = podish_opfs_truncate(((OpfsFile*)file)->path, (double)size);
    if (rc == -28)
        return SQLITE_FULL;
    return rc < 0 ? SQLITE_IOERR_TRUNCATE : SQLITE_OK;
}
static int sync_file(sqlite3_file* file, int flags) {
    (void)flags;
    return podish_opfs_flush(((OpfsFile*)file)->path) < 0 ? SQLITE_IOERR_FSYNC : SQLITE_OK;
}
static int size_file(sqlite3_file* file, sqlite3_int64* size) {
    double n = podish_opfs_size(((OpfsFile*)file)->path);
    if (!isfinite(n) || n < 0 || n > 9007199254740991.0)
        return SQLITE_IOERR_FSTAT;
    *size = (sqlite3_int64)n;
    return SQLITE_OK;
}
static int lock_file(sqlite3_file* file, int lock) {
    OpfsFile* f = (OpfsFile*)file;
    if (lock > f->lock)
        f->lock = lock;
    return SQLITE_OK;
}
static int unlock_file(sqlite3_file* file, int lock) {
    ((OpfsFile*)file)->lock = lock;
    return SQLITE_OK;
}
static int check_reserved(sqlite3_file* file, int* result) {
    *result = ((OpfsFile*)file)->lock >= SQLITE_LOCK_RESERVED;
    return SQLITE_OK;
}
static int file_control(sqlite3_file* file, int op, void* arg) {
    if (op == SQLITE_FCNTL_LOCKSTATE) {
        *(int*)arg = ((OpfsFile*)file)->lock;
        return SQLITE_OK;
    }
    return SQLITE_NOTFOUND;
}
static int sector_size(sqlite3_file* file) {
    (void)file;
    return 4096;
}
static int device_characteristics(sqlite3_file* file) {
    (void)file;
    return 0;
}

static const sqlite3_io_methods methods = {.iVersion = 1,
                                           .xClose = close_file,
                                           .xRead = read_file,
                                           .xWrite = write_file,
                                           .xTruncate = truncate_file,
                                           .xSync = sync_file,
                                           .xFileSize = size_file,
                                           .xLock = lock_file,
                                           .xUnlock = unlock_file,
                                           .xCheckReservedLock = check_reserved,
                                           .xFileControl = file_control,
                                           .xSectorSize = sector_size,
                                           .xDeviceCharacteristics = device_characteristics};

static int open_file(sqlite3_vfs* vfs, const char* path, sqlite3_file* file, int flags, int* out_flags) {
    (void)vfs;
    OpfsFile* f = (OpfsFile*)file;
    memset(f, 0, sizeof(*f));
    if (!path || strlen(path) >= sizeof(f->path))
        return SQLITE_CANTOPEN;
    if (podish_opfs_open(path, (flags & SQLITE_OPEN_CREATE) != 0) < 0)
        return SQLITE_CANTOPEN;
    strcpy(f->path, path);
    f->delete_on_close = (flags & SQLITE_OPEN_DELETEONCLOSE) != 0;
    f->base.pMethods = &methods;
    if (out_flags)
        *out_flags = flags;
    return SQLITE_OK;
}
static int delete_file(sqlite3_vfs* vfs, const char* path, int sync_dir) {
    (void)vfs;
    (void)sync_dir;
    return podish_opfs_delete(path) < 0 ? SQLITE_IOERR_DELETE : SQLITE_OK;
}
static int access_file(sqlite3_vfs* vfs, const char* path, int flags, int* result) {
    (void)vfs;
    (void)flags;
    int rc = podish_opfs_exists(path);
    if (rc < 0)
        return SQLITE_IOERR_ACCESS;
    *result = rc != 0;
    return SQLITE_OK;
}
static int full_path(sqlite3_vfs* vfs, const char* path, int capacity, char* result) {
    (void)vfs;
    if ((int)strlen(path) >= capacity)
        return SQLITE_CANTOPEN;
    strcpy(result, path);
    return SQLITE_OK;
}
static sqlite3_vfs* system_vfs;
static int randomness(sqlite3_vfs* vfs, int n, char* result) {
    (void)vfs;
    return system_vfs->xRandomness(system_vfs, n, result);
}
static int sleep_us(sqlite3_vfs* vfs, int n) {
    (void)vfs;
    return system_vfs->xSleep(system_vfs, n);
}
static int time_now(sqlite3_vfs* vfs, double* result) {
    (void)vfs;
    return system_vfs->xCurrentTime(system_vfs, result);
}
static sqlite3_vfs opfs = {.iVersion = 1,
                           .szOsFile = sizeof(OpfsFile),
                           .mxPathname = PATH_CAPACITY - 1,
                           .zName = "podish-opfs",
                           .xOpen = open_file,
                           .xDelete = delete_file,
                           .xAccess = access_file,
                           .xFullPathname = full_path,
                           .xRandomness = randomness,
                           .xSleep = sleep_us,
                           .xCurrentTime = time_now};
int podish_sqlite_register_opfs(void) {
    if (sqlite3_vfs_find(opfs.zName))
        return SQLITE_OK;
    system_vfs = sqlite3_vfs_find(NULL);
    if (!system_vfs)
        return SQLITE_ERROR;
    return sqlite3_vfs_register(&opfs, 0);
}
