#include "transport.h"
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdlib.h>
#include <sys/ioctl.h>
#include <unistd.h>

static pthread_mutex_t device_lock = PTHREAD_MUTEX_INITIALIZER;
static int device = -1;
static pid_t owner;

void glEGLImageTargetRenderbufferStorageOES(GLenum target, void* image) {
    pg_gl(PG_IMAGE_RENDERBUFFER, target, pg_ptr(image));
}

void glEGLImageTargetTexture2DOES(GLenum target, void* image) {
    pg_gl(PG_IMAGE_TEXTURE, target, pg_ptr(image));
}

int pg_call(uint32_t operation, const pg_arg args[PG_WORDS]) {
    struct pg_request request = {.operation = operation};
    memcpy(request.args, args, sizeof(request.args));

    pthread_mutex_lock(&device_lock);
    if (device >= 0 && owner != getpid()) {
        close(device);
        device = -1;
    }
    if (device < 0) {
        device = open("/dev/podish-gles", O_RDWR | O_CLOEXEC);
        owner = getpid();
    }
    int fd = device;
    pthread_mutex_unlock(&device_lock);
    if (fd < 0)
        return -errno;
    if (ioctl(fd, PG_IOCTL, &request) < 0)
        return -errno;
    return (int)request.args[0];
}

#if defined(PODISH_ANDROID_WINDOW)
enum {
    PG_STRING_BYTES = 1024,
    PG_EXTENSIONS_BYTES = 64 * 1024,
    PG_INDEXED_STRING_BYTES = 256,
    PG_MAX_EXTENSIONS = 4096,
    PG_STRING_CACHE_BYTES = 1024 * 1024,
};

struct pg_string_entry {
    struct pg_string_entry* next;
    GLubyte value[];
};

struct pg_string_cache {
    struct pg_string_entry* entries;
    size_t used;
    size_t capacity;
    GLubyte* reply;
};

static pthread_once_t strings_once = PTHREAD_ONCE_INIT;
static pthread_key_t strings_key;
static int strings_key_ready;

static void free_strings(void* pointer) {
    struct pg_string_cache* cache = pointer;
    while (cache->entries) {
        struct pg_string_entry* entry = cache->entries;
        cache->entries = entry->next;
        free(entry);
    }
    free(cache->reply);
    free(cache);
}

static void create_strings_key(void) {
    strings_key_ready = pthread_key_create(&strings_key, free_strings) == 0;
}

static struct pg_string_cache* get_string_cache(size_t capacity) {
    pthread_once(&strings_once, create_strings_key);
    if (!strings_key_ready)
        return NULL;
    struct pg_string_cache* cache = pthread_getspecific(strings_key);
    if (!cache) {
        cache = calloc(1, sizeof(*cache));
        if (!cache)
            return NULL;
        if (pthread_setspecific(strings_key, cache) != 0) {
            free(cache);
            return NULL;
        }
    }
    if (capacity > cache->capacity) {
        GLubyte* reply = realloc(cache->reply, capacity);
        if (!reply)
            return NULL;
        cache->reply = reply;
        cache->capacity = capacity;
    }
    memset(cache->reply, 0xff, capacity);
    return cache;
}

static const GLubyte* save_string(struct pg_string_cache* cache, size_t capacity) {
    const GLubyte* end = memchr(cache->reply, 0, capacity);
    if (!end)
        return NULL;
    const size_t length = end - cache->reply + 1;
    // A later query or a different context must not overwrite a returned string.
    for (const struct pg_string_entry* entry = cache->entries; entry; entry = entry->next)
        if (strcmp((const char*)entry->value, (const char*)cache->reply) == 0)
            return entry->value;

    const size_t bytes = sizeof(struct pg_string_entry) + length;
    if (bytes > PG_STRING_CACHE_BYTES - cache->used)
        return NULL;
    struct pg_string_entry* entry = malloc(bytes);
    if (!entry)
        return NULL;
    memcpy(entry->value, cache->reply, length);
    entry->next = cache->entries;
    cache->entries = entry;
    cache->used += bytes;
    return entry->value;
}

const GLubyte* pg_string(uint32_t operation, GLenum name) {
    const size_t capacity = name == GL_EXTENSIONS ? PG_EXTENSIONS_BYTES : PG_STRING_BYTES;
    struct pg_string_cache* cache = get_string_cache(capacity);
    if (!cache || pg_gl(operation, name, pg_ptr(cache->reply), capacity) != 0)
        return NULL;
    return save_string(cache, capacity);
}

const GLubyte* pg_string_index(uint32_t operation, GLenum name, GLuint index) {
    if (index >= PG_MAX_EXTENSIONS) {
        pg_gl(operation, name, index, 0, 0);
        return NULL;
    }
    struct pg_string_cache* cache = get_string_cache(PG_INDEXED_STRING_BYTES);
    if (!cache || pg_gl(operation, name, index, pg_ptr(cache->reply), PG_INDEXED_STRING_BYTES) != 0)
        return NULL;
    return save_string(cache, PG_INDEXED_STRING_BYTES);
}
#else
const GLubyte* pg_string(uint32_t operation, GLenum name) {
    static _Thread_local GLubyte strings[5][512];
    unsigned slot;
    switch (name) {
    case GL_VENDOR:
        slot = 0;
        break;
    case GL_RENDERER:
        slot = 1;
        break;
    case GL_VERSION:
        slot = 2;
        break;
    case GL_EXTENSIONS:
        slot = 3;
        break;
    case GL_SHADING_LANGUAGE_VERSION:
        slot = 4;
        break;
    default:
        slot = 4;
        break;
    }
    if (pg_gl(operation, name, pg_ptr(strings[slot]), sizeof(strings[slot])) < 0)
        return NULL;
    return strings[slot];
}

const GLubyte* pg_string_index(uint32_t operation, GLenum name, GLuint index) {
    static _Thread_local GLubyte strings[4][64];
    if (index >= sizeof(strings) / sizeof(strings[0])) {
        pg_gl(operation, name, index, 0, 0);
        return NULL;
    }
    if (pg_gl(operation, name, index, pg_ptr(strings[index]), sizeof(strings[index])) != 0)
        return NULL;
    return strings[index];
}
#endif
