#include "wayland.h"

#include <android/log.h>
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <time.h>
#include <unistd.h>

#define LOG_TAG "PodishWaylandHwc"
#define FENCE_CREATE _IOR(0xb7, 1, int32_t)
#define FENCE_SIGNAL _IOW(0xb7, 2, int32_t)
#define MAX_FRAMES 8
#define MAX_FEEDBACKS 256

struct message {
    uint32_t object;
    uint32_t size_opcode;
    uint32_t words[62];
};

struct frame {
    uint32_t buffer;
    uint32_t release;
    int signal_fd;
};

// Presentation feedback may outlive wl_buffer.release; it must not hold
// a scarce BO/reuse slot while waiting for the display backend.
struct feedback {
    uint32_t id;
    uint64_t sequence;
};

struct global {
    uint32_t name;
    uint32_t version;
};

static struct {
    pthread_mutex_t lock;
    pthread_cond_t slot_available;
    int fd;
    int fence_device;
    uint64_t retry_after_ms;
    bool configured;
    bool closing;
    bool toplevel_closed;
    bool thread_started;
    bool thread_exited;
    pthread_t thread;
    uint32_t next_id;
    uint32_t registry;
    uint32_t callback;
    struct global compositor_global;
    struct global shell_global;
    struct global shm_global;
    struct global dmabuf_global;
    struct global explicit_global;
    struct global presentation_global;
    struct global retirement_global;
    uint32_t presentation;
    uint32_t retirement;
    bool monotonic_presentation_clock;
    uint64_t next_sequence;
    uint32_t surface;
    uint32_t shell;
    uint32_t xdg_surface;
    uint32_t toplevel;
    uint32_t shm;
    uint32_t dmabuf;
    uint32_t surface_sync;
    struct frame frames[MAX_FRAMES];
    struct feedback feedbacks[MAX_FEEDBACKS];
} connection = {
    .lock = PTHREAD_MUTEX_INITIALIZER, .slot_available = PTHREAD_COND_INITIALIZER, .fd = -1, .fence_device = -1};

static size_t append_string(uint32_t* words, const char* str) {
    uint32_t length = (uint32_t)strlen(str) + 1;
    size_t padded = (length + 3) / 4;
    words[0] = length;
    memset(words + 1, 0, padded * sizeof(uint32_t));
    memcpy(words + 1, str, length);
    return padded + 1;
}

static bool send_request(uint32_t id, uint16_t opcode, const uint32_t* words, size_t count, int fd) {
    struct message message;
    message.object = id;
    size_t bytes = 8 + count * 4;
    message.size_opcode = ((uint32_t)bytes << 16) | opcode;
    if (count)
        memcpy(message.words, words, count * 4);
    struct iovec iov = {.iov_base = &message, .iov_len = bytes};
    union {
        struct cmsghdr align;
        unsigned char bytes[CMSG_SPACE(sizeof(int))];
    } control = {0};
    struct msghdr header = {.msg_iov = &iov, .msg_iovlen = 1};
    if (fd >= 0) {
        header.msg_control = control.bytes;
        header.msg_controllen = sizeof(control.bytes);
        struct cmsghdr* rights = CMSG_FIRSTHDR(&header);
        rights->cmsg_level = SOL_SOCKET;
        rights->cmsg_type = SCM_RIGHTS;
        rights->cmsg_len = CMSG_LEN(sizeof(int));
        memcpy(CMSG_DATA(rights), &fd, sizeof(fd));
    }
    while (iov.iov_len) {
        ssize_t sent = sendmsg(connection.fd, &header, MSG_NOSIGNAL);
        if (sent < 0 && errno == EINTR)
            continue;
        if (sent <= 0) {
            int error = sent == 0 ? EPIPE : errno;
            // A failed write can leave an incomplete request on the stream.
            shutdown(connection.fd, SHUT_RDWR);
            connection.configured = false;
            errno = error;
            return false;
        }
        iov.iov_base = (char*)iov.iov_base + sent;
        iov.iov_len -= (size_t)sent;
        header.msg_control = NULL;
        header.msg_controllen = 0;
    }
    return true;
}

static bool read_bytes(int fd, void* address, size_t size) {
    char* bytes = address;
    while (size) {
        ssize_t count = read(fd, bytes, size);
        if (count < 0 && errno == EINTR)
            continue;
        if (count <= 0)
            return false;
        bytes += count;
        size -= (size_t)count;
    }
    return true;
}

static bool read_message(int fd, struct message* message) {
    if (!read_bytes(fd, message, 8))
        return false;
    uint32_t size = message->size_opcode >> 16;
    return size >= 8 && size <= sizeof(*message) && !(size & 3) && read_bytes(fd, message->words, size - 8);
}

static void signal_frame(struct frame* frame) {
    if (frame->signal_fd >= 0) {
        if (ioctl(connection.fence_device, FENCE_SIGNAL, &frame->signal_fd) != 0)
            __android_log_print(ANDROID_LOG_WARN, LOG_TAG, "Could not signal Wayland release fence: %s",
                                strerror(errno));
        close(frame->signal_fd);
        frame->signal_fd = -1;
    }
}

static void reset_connection(void) {
    for (size_t i = 0; i < MAX_FRAMES; ++i) {
        if (connection.frames[i].buffer)
            signal_frame(&connection.frames[i]);
        connection.frames[i] = (struct frame){.signal_fd = -1};
    }
    memset(connection.feedbacks, 0, sizeof(connection.feedbacks));
    connection.monotonic_presentation_clock = false;
    if (connection.fd >= 0)
        close(connection.fd);
    if (connection.fence_device >= 0)
        close(connection.fence_device);
    connection.fd = connection.fence_device = -1;
    connection.configured = false;
    connection.surface_sync = 0;
    connection.presentation = connection.retirement = 0;
    pthread_cond_broadcast(&connection.slot_available);
}

static bool event(const struct message* message) {
    uint32_t id = message->object;
    uint16_t opcode = message->size_opcode & 0xffff;
    const uint32_t* words = message->words;
    size_t count = ((message->size_opcode >> 16) - 8) / 4;
    if (id == 1 && opcode == 0) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "Wayland protocol error object=%u code=%u",
                            count > 0 ? words[0] : 0, count > 1 ? words[1] : 0);
        return false;
    }
    if (id == connection.registry && opcode == 0 && count >= 4) {
        const char* name = (const char*)(words + 2);
        size_t length = words[1];
        if (!length || length > (count - 3) * 4 || name[length - 1] != '\0')
            return false;
        uint32_t version = words[2 + (length + 3) / 4];
        struct global* global = NULL;
        if (strcmp(name, "wl_compositor") == 0)
            global = &connection.compositor_global;
        else if (strcmp(name, "wl_shm") == 0)
            global = &connection.shm_global;
        else if (strcmp(name, "xdg_wm_base") == 0)
            global = &connection.shell_global;
        else if (strcmp(name, "zwp_linux_dmabuf_v1") == 0)
            global = &connection.dmabuf_global;
        else if (strcmp(name, "zwp_linux_explicit_synchronization_v1") == 0)
            global = &connection.explicit_global;
        else if (strcmp(name, "wp_presentation") == 0)
            global = &connection.presentation_global;
        else if (strcmp(name, "podish_hwc_retirement_v1") == 0)
            global = &connection.retirement_global;
        if (global)
            *global = (struct global){words[0], version};
        return true;
    }
    if (id == connection.callback && opcode == 0) {
        connection.callback = 0;
        return true;
    }
    if (id == connection.shell && opcode == 0 && count >= 1)
        return send_request(id, 3, words, 1, -1);
    if (id == connection.xdg_surface && opcode == 0 && count >= 1) {
        connection.configured = send_request(id, 4, words, 1, -1);
        return connection.configured;
    }
    if (id == connection.toplevel && opcode == 1) {
        connection.toplevel_closed = true;
        return false;
    }
    if (id == connection.presentation && opcode == 0) {
        connection.monotonic_presentation_clock = count == 1 && words[0] == CLOCK_MONOTONIC;
        return connection.monotonic_presentation_clock;
    }
    for (size_t i = 0; i < MAX_FEEDBACKS; ++i) {
        struct feedback* feedback = &connection.feedbacks[i];
        if (feedback->id && id == feedback->id && (opcode == 1 || opcode == 2)) {
            // wp_presentation feedback is per attachment, even if its BO
            // was already released. This event is never used to free a BO.
            if (opcode == 1 && count == 7) {
                uint64_t seconds = ((uint64_t)words[0] << 32) | words[1];
                uint64_t timestamp = seconds * 1000000000ull + words[2];
                struct timespec now = {0};
                clock_gettime(CLOCK_MONOTONIC, &now);
                uint64_t received = (uint64_t)now.tv_sec * 1000000000ull + (uint64_t)now.tv_nsec;
                __android_log_print(ANDROID_LOG_DEBUG, LOG_TAG,
                                    "physical-present sequence=%llu displayed=1 timestampNs=%llu receivedNs=%llu",
                                    (unsigned long long)feedback->sequence, (unsigned long long)timestamp,
                                    (unsigned long long)received);
            } else {
                __android_log_print(ANDROID_LOG_DEBUG, LOG_TAG,
                                    "physical-present sequence=%llu displayed=0 timestampNs=0",
                                    (unsigned long long)feedback->sequence);
            }
            feedback->id = 0;
            pthread_cond_signal(&connection.slot_available);
            return true;
        }
    }
    for (size_t i = 0; i < MAX_FRAMES; ++i) {
        struct frame* frame = &connection.frames[i];
        if (id == frame->release && opcode == 1) {
            // Podish sends immediate_release after its rendering lease ends.
            signal_frame(frame);
            frame->release = 0;
            if (frame->buffer) {
                send_request(frame->buffer, 0, NULL, 0, -1);
                frame->buffer = 0;
                pthread_cond_signal(&connection.slot_available);
            }
            return true;
        }
        if (id == frame->buffer && opcode == 0) {
            // A PRIME frame uses its explicit release event. Core release
            // suffices for the separately copied SHM pool.
            if (!frame->release) {
                send_request(id, 0, NULL, 0, -1);
                frame->buffer = 0;
                pthread_cond_signal(&connection.slot_available);
            }
            return true;
        }
    }
    return true;
}

static bool pump(int timeout_ms) {
    struct pollfd socket = {.fd = connection.fd, .events = POLLIN};
    struct message message;
    return poll(&socket, 1, timeout_ms) == 1 && (socket.revents & POLLIN) && read_message(connection.fd, &message) &&
           event(&message);
}

static uint32_t bind_global(struct global global, const char* name, uint32_t version) {
    if (!global.name || global.version < version)
        return 0;
    uint32_t words[32] = {global.name};
    size_t next = 1 + append_string(words + 1, name);
    words[next++] = version;
    uint32_t id = connection.next_id++;
    words[next++] = id;
    return send_request(connection.registry, 0, words, next, -1) ? id : 0;
}

static void* read_events(void* arg) {
    int fd = (int)(intptr_t)arg;
    struct message message;
    while (read_message(fd, &message)) {
        pthread_mutex_lock(&connection.lock);
        bool ok = connection.fd == fd && event(&message);
        pthread_mutex_unlock(&connection.lock);
        if (!ok)
            break;
    }
    pthread_mutex_lock(&connection.lock);
    if (connection.fd == fd) {
        shutdown(fd, SHUT_RDWR);
        reset_connection();
        connection.thread_exited = true;
        if (!connection.closing)
            __android_log_print(ANDROID_LOG_WARN, LOG_TAG, "Wayland connection ended");
    }
    pthread_mutex_unlock(&connection.lock);
    return NULL;
}

static bool init(void) {
    const char* path = getenv("PODISH_HWC_WAYLAND_SOCKET");
    if (!path || path[0] != '/')
        path = "/run/wayland-0";
    struct sockaddr_un address = {.sun_family = AF_UNIX};
    if (strlen(path) >= sizeof(address.sun_path)) {
        errno = ENAMETOOLONG;
        return false;
    }
    strcpy(address.sun_path, path);
    connection.fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (connection.fd < 0)
        return false;
    if (connect(connection.fd, (struct sockaddr*)&address, sizeof(address)) != 0)
        return false;

    connection.registry = 2;
    connection.callback = 3;
    connection.next_id = 4;
    connection.compositor_global = (struct global){0};
    connection.shell_global = (struct global){0};
    connection.shm_global = (struct global){0};
    connection.dmabuf_global = (struct global){0};
    connection.explicit_global = (struct global){0};
    connection.presentation_global = (struct global){0};
    connection.retirement_global = (struct global){0};
    connection.presentation = connection.retirement = 0;
    if (!send_request(1, 1, &connection.registry, 1, -1) || !send_request(1, 0, &connection.callback, 1, -1))
        return false;
    while (connection.callback && pump(2000)) {
    }
    if (connection.callback)
        return false;

    uint32_t compositor = bind_global(connection.compositor_global, "wl_compositor", 1);
    connection.shell = bind_global(connection.shell_global, "xdg_wm_base", 1);
    connection.shm = bind_global(connection.shm_global, "wl_shm", 1);
    connection.dmabuf = bind_global(connection.dmabuf_global, "zwp_linux_dmabuf_v1", 3);
    uint32_t explicit_sync = bind_global(connection.explicit_global, "zwp_linux_explicit_synchronization_v1", 1);
    connection.presentation = bind_global(connection.presentation_global, "wp_presentation", 1);
    connection.retirement = bind_global(connection.retirement_global, "podish_hwc_retirement_v1", 1);
    if (!compositor || !connection.shell || !connection.shm)
        return false;

    connection.surface = connection.next_id++;
    connection.xdg_surface = connection.next_id++;
    connection.toplevel = connection.next_id++;
    uint32_t xdg_args[] = {connection.xdg_surface, connection.surface};
    uint32_t title[16];
    size_t title_count = append_string(title, "Android");
    if (!send_request(compositor, 0, &connection.surface, 1, -1) ||
        !send_request(connection.shell, 2, xdg_args, 2, -1) ||
        !send_request(connection.xdg_surface, 1, &connection.toplevel, 1, -1) ||
        !send_request(connection.toplevel, 2, title, title_count, -1) ||
        !send_request(connection.surface, 6, NULL, 0, -1))
        return false;
    while (!connection.configured && pump(2000)) {
    }
    if (!connection.configured)
        return false;
    if ((connection.dmabuf && explicit_sync) || connection.retirement) {
        connection.fence_device = open("/dev/podish-gpu", O_RDWR | O_CLOEXEC);
        if (connection.fence_device >= 0 && connection.dmabuf && explicit_sync) {
            connection.surface_sync = connection.next_id++;
            uint32_t sync_args[] = {connection.surface_sync, connection.surface};
            if (!send_request(explicit_sync, 1, sync_args, 2, -1))
                return false;
        }
    }

    int rc = pthread_create(&connection.thread, NULL, read_events, (void*)(intptr_t)connection.fd);
    if (rc != 0) {
        errno = rc;
        return false;
    }
    connection.thread_started = true;
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "Wayland connected, dma-buf=%d", connection.surface_sync != 0);
    return true;
}

bool podish_wayland_ready(void) {
    struct timespec now = {0};
    clock_gettime(CLOCK_MONOTONIC, &now);
    uint64_t now_ms = (uint64_t)now.tv_sec * 1000 + (uint64_t)now.tv_nsec / 1000000;
    pthread_mutex_lock(&connection.lock);
    if (!connection.closing && connection.thread_exited) {
        // The reader has released the lock for the last time.
        pthread_join(connection.thread, NULL);
        connection.thread_started = connection.thread_exited = false;
    }
    if (!connection.closing && !connection.toplevel_closed && connection.fd < 0 &&
        now_ms >= connection.retry_after_ms) {
        if (!init()) {
            connection.retry_after_ms = now_ms + 500;
            __android_log_print(ANDROID_LOG_WARN, LOG_TAG, "Wayland initialization failed: %s", strerror(errno));
            reset_connection();
        }
    }
    bool ready = connection.configured;
    pthread_mutex_unlock(&connection.lock);
    return ready;
}

bool podish_wayland_has_dmabuf(void) {
    pthread_mutex_lock(&connection.lock);
    bool supported = connection.configured && connection.surface_sync != 0;
    pthread_mutex_unlock(&connection.lock);
    return supported;
}

static struct frame* unused_frame(void) {
    for (size_t i = 0; i < MAX_FRAMES; ++i)
        if (!connection.frames[i].buffer)
            return &connection.frames[i];
    return NULL;
}

static struct feedback* unused_feedback(void) {
    for (size_t i = 0; i < MAX_FEEDBACKS; ++i)
        if (!connection.feedbacks[i].id)
            return &connection.feedbacks[i];
    return NULL;
}

// The HWC2-on-1 adapter hands the previous retire fence to SurfaceFlinger
// even when this present fails. Dropping a replacement at capacity leaves
// that fence waiting forever. Let the reader drain releases under the lock.
static struct frame* wait_for_hwc_frame(struct feedback** feedback) {
    struct timespec deadline = {0};
    int rc = 0;
    while (connection.configured && !connection.closing && connection.retirement && connection.presentation &&
           connection.monotonic_presentation_clock) {
        struct frame* frame = unused_frame();
        if (frame && (*feedback = unused_feedback()))
            return frame;
        if (rc) {
            // Disconnect so the host can retire the last imported buffer
            // after GPU use ends. Never synthesize a successful fence here.
            __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "Waiting for HWC release: %s", strerror(rc));
            shutdown(connection.fd, SHUT_RDWR);
            connection.configured = false;
            return NULL;
        }
        if (!deadline.tv_sec) {
            clock_gettime(CLOCK_MONOTONIC, &deadline);
            deadline.tv_sec += 2;
        }
        rc = pthread_cond_clockwait(&connection.slot_available, &connection.lock, CLOCK_MONOTONIC, &deadline);
    }
    return NULL;
}

static bool attach(uint32_t buffer, uint32_t width, uint32_t height) {
    uint32_t attachment[] = {buffer, 0, 0};
    uint32_t damage[] = {0, 0, width, height};
    return send_request(connection.surface, 1, attachment, 3, -1) &&
           send_request(connection.surface, 2, damage, 4, -1) && send_request(connection.surface, 6, NULL, 0, -1);
}

bool podish_wayland_present_shm(int fd, uint32_t width, uint32_t height, uint32_t stride) {
    pthread_mutex_lock(&connection.lock);
    bool ok = false;
    struct frame* frame = connection.configured ? unused_frame() : NULL;
    if (frame) {
        uint32_t pool = connection.next_id++;
        uint32_t buffer = connection.next_id++;
        uint32_t pool_args[] = {pool, stride * height};
        uint32_t buffer_args[] = {buffer, 0, width, height, stride, 1}; // WL_SHM_FORMAT_XRGB8888.
        ok = send_request(connection.shm, 0, pool_args, 2, fd) && send_request(pool, 0, buffer_args, 6, -1) &&
             send_request(pool, 1, NULL, 0, -1) && attach(buffer, width, height);
        if (ok)
            *frame = (struct frame){.buffer = buffer, .signal_fd = -1};
    }
    pthread_mutex_unlock(&connection.lock);
    return ok;
}

static int present_dmabuf(int fd, uint32_t width, uint32_t height, uint32_t stride, uint32_t offset, uint32_t format,
                          int acquire_fence, bool hwc_retire) {
    pthread_mutex_lock(&connection.lock);
    int result = -1;
    struct feedback* feedback_slot = NULL;
    struct frame* frame = NULL;
    if (connection.configured && connection.surface_sync)
        frame = hwc_retire ? wait_for_hwc_frame(&feedback_slot) : unused_frame();
    if (frame) {
        int signal_fd = -1;
        int retire_fd = -1;
        int ready_fd = -1;
        uint32_t feedback = 0;
        if (ioctl(connection.fence_device, FENCE_CREATE, &signal_fd) != 0)
            goto finish;
        if (hwc_retire && ioctl(connection.fence_device, FENCE_CREATE, &retire_fd) != 0)
            goto finish;
        result = fcntl(hwc_retire ? retire_fd : signal_fd, F_DUPFD_CLOEXEC, 0);
        if (result < 0)
            goto finish;
        if (acquire_fence < 0) {
            if (ioctl(connection.fence_device, FENCE_CREATE, &ready_fd) != 0 ||
                ioctl(connection.fence_device, FENCE_SIGNAL, &ready_fd) != 0)
                goto finish;
            acquire_fence = ready_fd;
        }
        uint32_t params = connection.next_id++;
        uint32_t buffer = connection.next_id++;
        uint32_t release = connection.next_id++;
        uint32_t plane_args[] = {0, offset, stride, 0, 0}; // plane zero, linear modifier
        uint32_t buffer_args[] = {buffer, width, height, format, 0};
        if (hwc_retire) {
            feedback = connection.next_id++;
            uint32_t feedback_args[] = {connection.surface, feedback};
            if (!send_request(connection.presentation, 1, feedback_args, 2, -1) ||
                !send_request(connection.retirement, 1, &connection.surface, 1, retire_fd))
                goto finish;
        }
        if (send_request(connection.dmabuf, 1, &params, 1, -1) && send_request(params, 1, plane_args, 5, fd) &&
            send_request(params, 3, buffer_args, 5, -1) && send_request(params, 0, NULL, 0, -1) &&
            send_request(connection.surface_sync, 1, NULL, 0, acquire_fence) &&
            send_request(connection.surface_sync, 2, &release, 1, -1) && attach(buffer, width, height)) {
            *frame = (struct frame){.buffer = buffer, .release = release, .signal_fd = signal_fd};
            if (feedback_slot)
                *feedback_slot = (struct feedback){.id = feedback, .sequence = ++connection.next_sequence};
            signal_fd = -1;
        }
    finish:
        if (signal_fd >= 0) {
            close(signal_fd);
            if (result >= 0)
                close(result);
            result = -1;
        }
        if (ready_fd >= 0)
            close(ready_fd);
        if (retire_fd >= 0)
            close(retire_fd);
    }
    pthread_mutex_unlock(&connection.lock);
    return result;
}

// Stock-window probes depend on the explicit buffer reuse contract.
int podish_wayland_present_dmabuf(int fd, uint32_t width, uint32_t height, uint32_t stride, uint32_t offset,
                                  uint32_t format, int acquire_fence) {
    return present_dmabuf(fd, width, height, stride, offset, format, acquire_fence, false);
}

// HWC1 needs the previous attachment's actual replacement + safe reuse,
// not the immediate release fence that is returned to the direct probes.
int podish_wayland_present_hwc_dmabuf(int fd, uint32_t width, uint32_t height, uint32_t stride, uint32_t offset,
                                      uint32_t format, int acquire_fence) {
    return present_dmabuf(fd, width, height, stride, offset, format, acquire_fence, true);
}

#ifdef PODISH_VK_STOCK_PRESENT
// Test-only barrier: wl_display.sync is processed after the preceding
// surface commit has obtained its host consumer lease.
bool podish_wayland_test_roundtrip(void) {
    pthread_mutex_lock(&connection.lock);
    uint32_t callback = connection.next_id++;
    connection.callback = callback;
    bool sent = connection.configured && send_request(1, 0, &callback, 1, -1);
    pthread_mutex_unlock(&connection.lock);
    if (!sent)
        return false;
    for (unsigned i = 0; i < 500; ++i) {
        pthread_mutex_lock(&connection.lock);
        bool done = connection.callback == 0;
        bool valid = connection.configured;
        pthread_mutex_unlock(&connection.lock);
        if (!valid || done)
            return valid && done;
        usleep(10000);
    }
    return false;
}
#endif

void podish_wayland_close(void) {
    pthread_mutex_lock(&connection.lock);
    if (connection.closing) {
        pthread_mutex_unlock(&connection.lock);
        return;
    }
    connection.closing = true;
    connection.configured = false;
    pthread_cond_broadcast(&connection.slot_available);
    bool join = connection.thread_started;
    pthread_t thread = connection.thread;
    if (connection.fd >= 0)
        shutdown(connection.fd, SHUT_RDWR);
    pthread_mutex_unlock(&connection.lock);
    if (join)
        pthread_join(thread, NULL);

    pthread_mutex_lock(&connection.lock);
    reset_connection();
    connection.closing = connection.toplevel_closed = false;
    connection.thread_started = connection.thread_exited = false;
    pthread_mutex_unlock(&connection.lock);
}
