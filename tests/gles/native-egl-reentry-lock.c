// Host-side deterministic concurrency probe of the real guest EGL source.
// ANativeWindow and GPU ioctls are mocks; no GPU or Android image required.
#include <assert.h>
#include <errno.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <time.h>

#include "android-window.h"
#include "transport.h"
#include "wayland.h"
#include <EGL/egl.h>

struct fake_window {
    pthread_mutex_t mutex;
    pthread_cond_t cond;
    bool block_acquire, block_enqueue, entered, released, acquired;
    bool fail_acquire, fail_before_queue, fail_queue;
    int close_count, cancel_count, acquire_count, enqueue_count;
};

struct pg_android_window {
    struct fake_window* fake;
};

static void init_window(struct fake_window* f) {
    memset(f, 0, sizeof(*f));
    pthread_mutex_init(&f->mutex, NULL);
    pthread_cond_init(&f->cond, NULL);
}

static void dispose_window(struct fake_window* f) {
    pthread_mutex_destroy(&f->mutex);
    pthread_cond_destroy(&f->cond);
}

static atomic_int next_id = 1;
static EGLDisplay display;
static EGLConfig config = (EGLConfig)(uintptr_t)1;
static int presentation = PG_PRESENT_LINEAR | PG_PRESENT_ANDROID_LINEAR | PG_PRESENT_ANDROID_FENCE;

int pg_call(uint32_t operation, const pg_arg args[PG_WORDS]) {
    switch (operation) {
    case PG_INIT:
        *(EGLint*)(uintptr_t)args[1] = EGL_OPENGL_ES2_BIT;
        *(EGLint*)(uintptr_t)args[2] = EGL_PBUFFER_BIT | EGL_WINDOW_BIT;
        *(EGLint*)(uintptr_t)args[3] = EGL_OPENGL_ES2_BIT;
        *(EGLint*)(uintptr_t)args[4] = presentation;
        *(EGLint*)(uintptr_t)args[5] = 1;
        return PG_ABI;
    case PG_CREATE_ANDROID_WINDOW:
    case PG_CREATE_CONTEXT:
    case PG_CREATE_SURFACE:
        return atomic_fetch_add(&next_id, 1);
    default:
        return 0;
    }
}

void* pg_get_gl_proc(const char* name) {
    (void)name;
    return NULL;
}
void glFinish(void) {}
void glEGLImageTargetTexture2DOES(GLenum t, void* image) {
    (void)t;
    (void)image;
}
void glEGLImageTargetRenderbufferStorageOES(GLenum t, void* image) {
    (void)t;
    (void)image;
}
struct pg_wayland* pg_wayland_create(void* display, struct wl_egl_window* w, int linear) {
    (void)display;
    (void)w;
    (void)linear;
    return NULL;
}
void pg_wayland_destroy(struct pg_wayland* w) {
    (void)w;
}
int pg_wayland_size(struct pg_wayland* w, int* width, int* height) {
    (void)w;
    (void)width;
    (void)height;
    return -EINVAL;
}
int pg_wayland_present(struct pg_wayland* w, uint32_t surface, int width, int height) {
    (void)w;
    (void)surface;
    (void)width;
    (void)height;
    return -EINVAL;
}
int pg_android_image_fd(const void* native) {
    (void)native;
    return -EINVAL;
}
int pg_android_import_linear_image(const void* native) {
    (void)native;
    return -EINVAL;
}
struct pg_android_window* pg_android_window_open(void* native, int* width, int* height, int linear_format,
                                                 bool native_fence) {
    (void)linear_format;
    (void)native_fence;
    struct pg_android_window* window = malloc(sizeof(*window));
    assert(window);
    window->fake = native;
    *width = *height = 16;
    return window;
}
void pg_android_window_close(struct pg_android_window* window) {
    if (!window)
        return;
    struct fake_window* f = window->fake;
    pthread_mutex_lock(&f->mutex);
    if (f->acquired) {
        f->cancel_count++;
        f->acquired = false;
    }
    f->close_count++;
    pthread_mutex_unlock(&f->mutex);
    free(window);
}
static void maybe_block(struct fake_window* f, bool block) {
    if (!block)
        return;
    f->entered = true;
    pthread_cond_broadcast(&f->cond);
    while (!f->released)
        pthread_cond_wait(&f->cond, &f->mutex);
}
int pg_android_window_acquire(struct pg_android_window* window, uint32_t surface, int* width, int* height) {
    (void)surface;
    struct fake_window* f = window->fake;
    pthread_mutex_lock(&f->mutex);
    assert(!f->close_count);
    f->acquire_count++;
    if (!f->acquired) {
        if (f->fail_acquire) {
            f->fail_acquire = false;
            pthread_mutex_unlock(&f->mutex);
            return -EIO;
        }
        maybe_block(f, f->block_acquire);
        assert(!f->close_count);
        f->acquired = true;
    }
    // Deliberately change dimensions only on the next acquired slot.
    *width = *height = f->block_acquire ? 32 : 16;
    pthread_mutex_unlock(&f->mutex);
    return 0;
}
int pg_android_window_enqueue(struct pg_android_window* window, uint32_t surface) {
    (void)surface;
    struct fake_window* f = window->fake;
    pthread_mutex_lock(&f->mutex);
    assert(!f->close_count && f->acquired);
    if (f->fail_before_queue) {
        f->fail_before_queue = false;
        pthread_mutex_unlock(&f->mutex);
        return -EIO;
    }
    maybe_block(f, f->block_enqueue);
    assert(!f->close_count);
    f->enqueue_count++;
    f->acquired = false; // native queue consumes the acquired slot
    const bool failed = f->fail_queue;
    f->fail_queue = false;
    pthread_mutex_unlock(&f->mutex);
    return failed ? -EIO : 0;
}
int pg_android_window_swap_interval(struct pg_android_window* window, int interval) {
    (void)window;
    (void)interval;
    return 0;
}

static EGLContext context(void) {
    EGLint attrs[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
    EGLContext value = eglCreateContext(display, config, EGL_NO_CONTEXT, attrs);
    assert(value != EGL_NO_CONTEXT);
    return value;
}
static EGLSurface surface(struct fake_window* f) {
    EGLSurface value = eglCreateWindowSurface(display, config, (EGLNativeWindowType)f, NULL);
    assert(value != EGL_NO_SURFACE);
    return value;
}

struct pair {
    EGLContext context;
    EGLSurface surface;
    struct fake_window* block_after_initial;
    bool done;
    bool result;
    int error;
};

static pthread_mutex_t completion_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t completion_cond = PTHREAD_COND_INITIALIZER;
static void complete(struct pair* p) {
    pthread_mutex_lock(&completion_lock);
    p->done = true;
    pthread_cond_broadcast(&completion_cond);
    pthread_mutex_unlock(&completion_lock);
}

static void* swap_thread(void* arg) {
    struct pair* p = arg;
    assert(eglMakeCurrent(display, p->surface, p->surface, p->context));
    if (p->block_after_initial) {
        assert(eglSwapBuffers(display, p->surface));
        pthread_mutex_lock(&p->block_after_initial->mutex);
        p->block_after_initial->block_acquire = true;
        pthread_mutex_unlock(&p->block_after_initial->mutex);
    }
    p->result = eglSwapBuffers(display, p->surface);
    p->error = eglGetError();
    assert(eglReleaseThread());
    complete(p);
    return NULL;
}

static struct timespec deadline(void) {
    struct timespec ts;
    clock_gettime(CLOCK_REALTIME, &ts);
    ts.tv_sec += 2;
    return ts;
}

static void await_entered(struct fake_window* f) {
    struct timespec limit = deadline();
    pthread_mutex_lock(&f->mutex);
    while (!f->entered)
        assert(pthread_cond_timedwait(&f->cond, &f->mutex, &limit) == 0);
    pthread_mutex_unlock(&f->mutex);
}

static void unblock(struct fake_window* f) {
    pthread_mutex_lock(&f->mutex);
    f->released = true;
    pthread_cond_broadcast(&f->cond);
    pthread_mutex_unlock(&f->mutex);
}

static bool await_done(struct pair* p) {
    struct timespec limit = deadline();
    pthread_mutex_lock(&completion_lock);
    while (!p->done) {
        int rc = pthread_cond_timedwait(&completion_cond, &completion_lock, &limit);
        if (rc == ETIMEDOUT)
            break;
        assert(rc == 0);
    }
    bool done = p->done;
    pthread_mutex_unlock(&completion_lock);
    return done;
}

// A game window waits on a bounded-by-test BufferQueue dependency. Its peer
// must still finish a real independent EGL swap before that release.
static int independent_swap(bool acquire) {
    struct fake_window a, b;
    init_window(&a);
    init_window(&b);
    a.block_enqueue = !acquire;
    struct pair game = {context(), surface(&a), acquire ? &a : NULL, false, false, EGL_SUCCESS};
    struct pair hwui = {context(), surface(&b), NULL, false, false, EGL_SUCCESS};
    // For acquire case allow initial make-current/first swap then block on
    // the next acquire, matching native's deferred-next-slot contract.
    pthread_t t1, t2;
    assert(!pthread_create(&t1, NULL, swap_thread, &game));
    await_entered(&a);
    assert(!pthread_create(&t2, NULL, swap_thread, &hwui));
    bool peer_finished = await_done(&hwui);
    unblock(&a);
    assert(!pthread_join(t1, NULL));
    assert(!pthread_join(t2, NULL));
    assert(game.result && hwui.result);
    assert(eglDestroySurface(display, game.surface));
    assert(eglDestroySurface(display, hwui.surface));
    assert(eglDestroyContext(display, game.context));
    assert(eglDestroyContext(display, hwui.context));
    assert(a.close_count == 1 && b.close_count == 1);
    dispose_window(&a);
    dispose_window(&b);
    if (!peer_finished) {
        fprintf(stderr, "independent HWUI swap blocked behind game %s\n", acquire ? "acquire" : "enqueue");
        return 1;
    }
    return 0;
}

struct mutation {
    struct pair completion;
    struct pair* game;
    EGLSurface spare;
    EGLContext spare_context;
    bool terminate;
};

static void* mutate_thread(void* arg) {
    struct mutation* m = arg;
    // A competing MakeCurrent must not acquire or mutate the in-flight
    // window before host context ownership is validated, as either draw or
    // distinct read surface.
    assert(!eglMakeCurrent(display, m->game->surface, m->game->surface, m->spare_context));
    assert(eglGetError() == EGL_BAD_ACCESS);
    assert(!eglMakeCurrent(display, m->spare, m->game->surface, m->spare_context));
    assert(eglGetError() == EGL_BAD_ACCESS);
    EGLint width;
    assert(eglQuerySurface(display, m->game->surface, EGL_WIDTH, &width) && width == 16);
    if (m->terminate) {
        assert(eglTerminate(display));
        assert(eglInitialize(display, NULL, NULL));
    } else {
        assert(eglDestroySurface(display, m->game->surface));
        assert(!eglQuerySurface(display, m->game->surface, EGL_WIDTH, &width));
        assert(eglGetError() == EGL_BAD_SURFACE);
    }
    complete(&m->completion);
    return NULL;
}

static void destroy_during_swap(bool acquire, bool terminate) {
    struct fake_window game_window, spare_window;
    init_window(&game_window);
    init_window(&spare_window);
    game_window.block_enqueue = !acquire;
    struct pair game = {context(), surface(&game_window), acquire ? &game_window : NULL, false, false, EGL_SUCCESS};
    struct mutation m = {
        .game = &game,
        .spare = surface(&spare_window),
        .spare_context = context(),
        .terminate = terminate,
    };
    pthread_t t1, t2;
    assert(!pthread_create(&t1, NULL, swap_thread, &game));
    await_entered(&game_window);
    int calls = game_window.acquire_count;
    assert(!pthread_create(&t2, NULL, mutate_thread, &m));
    bool finished = await_done(&m.completion);
    // There is still an active native operation; even an explicit destroy
    // must not close/free its ANativeWindow or cancel a slot under its feet.
    assert(finished);
    pthread_mutex_lock(&game_window.mutex);
    assert(game_window.close_count == 0);
    assert(game_window.acquire_count == calls);
    assert(game_window.cancel_count == 0);
    pthread_mutex_unlock(&game_window.mutex);
    assert(spare_window.acquire_count == 0);
    unblock(&game_window);
    assert(!pthread_join(t1, NULL));
    assert(!pthread_join(t2, NULL));
    assert(!game.result);
    assert(game.error == (terminate ? EGL_NOT_INITIALIZED : EGL_BAD_SURFACE));
    assert(game_window.close_count == 1);
    // Acquire completes with a new slot in this mock, simulating a host bind
    // that won just before concurrent destruction. Revalidation must not
    // enqueue it; final close cancels it exactly once. In contrast an enqueue
    // that has started owns the queued slot/fence, never cancel a second time.
    assert(game_window.enqueue_count == 1);
    assert(game_window.cancel_count == (acquire ? 1 : 0));
    if (!terminate) {
        assert(eglDestroyContext(display, game.context));
        assert(eglDestroySurface(display, m.spare));
        assert(eglDestroyContext(display, m.spare_context));
    }
    assert(spare_window.close_count == 1);
    dispose_window(&game_window);
    dispose_window(&spare_window);
}

static void browser_eager_acquire(void) {
    // Keep the managed (non-PGR1) profile's pre-existing eager next-buffer
    // contract. Native fix must not silently apply lazy acquisition there.
    assert(eglTerminate(display));
    presentation = PG_PRESENT_ANDROID_FENCE;
    assert(eglInitialize(display, NULL, NULL));
    struct fake_window f;
    init_window(&f);
    EGLContext c = context();
    EGLSurface s = surface(&f);
    assert(eglMakeCurrent(display, s, s, c));
    assert(eglSwapBuffers(display, s));
    assert(f.acquire_count == 2 && f.enqueue_count == 1 && f.acquired);
    assert(eglReleaseThread());
    assert(eglDestroySurface(display, s) && eglDestroyContext(display, c));
    assert(f.close_count == 1 && f.cancel_count == 1);
    dispose_window(&f);
}

static void native_failure_retry(void) {
    struct fake_window f;
    init_window(&f);
    EGLContext c = context();
    EGLSurface s = surface(&f);
    assert(eglMakeCurrent(display, s, s, c));
    assert(eglSwapBuffers(display, s));
    // Acquire failure leaves no acquired slot. A failed producer operation
    // before queue leaves the existing slot for retry, whereas a queue error
    // after the transfer consumes it. In all three cases the reservation
    // must be cleared and must not cause a duplicate cancel.
    f.fail_acquire = true;
    assert(!eglSwapBuffers(display, s) && eglGetError() == EGL_BAD_ACCESS);
    assert(!f.acquired);
    f.fail_before_queue = true;
    assert(!eglSwapBuffers(display, s) && eglGetError() == EGL_BAD_ACCESS);
    assert(f.acquired);
    f.fail_queue = true;
    assert(!eglSwapBuffers(display, s) && eglGetError() == EGL_BAD_ACCESS);
    assert(!f.acquired);
    assert(eglSwapBuffers(display, s));
    assert(eglReleaseThread());
    assert(eglDestroySurface(display, s) && eglDestroyContext(display, c));
    assert(f.close_count == 1 && f.cancel_count == 0 && f.enqueue_count == 3);
    dispose_window(&f);
}

int main(void) {
    display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    assert(display != EGL_NO_DISPLAY && eglInitialize(display, NULL, NULL));
    int failed = independent_swap(true);
    failed |= independent_swap(false);
    if (!failed) {
        destroy_during_swap(true, false);
        destroy_during_swap(false, false);
        destroy_during_swap(true, true);
        destroy_during_swap(false, true);
        native_failure_retry();
        browser_eager_acquire();
    }
    assert(eglTerminate(display));
    return failed;
}
