// Exercise the real guest EGL frontend with the restored device's wire error.
#define main reentry_probe_main
#define pg_call mock_reentry_call
#include "native-egl-reentry-lock.c"
#undef main
#undef pg_call

static bool lost;

int pg_call(uint32_t operation, const pg_arg args[PG_WORDS]) {
    if (lost && (operation == PG_INIT || operation == PG_SWAP))
        return -EGL_CONTEXT_LOST;
    return mock_reentry_call(operation, args);
}

static void* read_error_from_another_thread(void* unused) {
    (void)unused;
    assert(eglGetError() == EGL_SUCCESS);
    return NULL;
}

int main(void) {
    display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    assert(display != EGL_NO_DISPLAY);

    lost = true;
    assert(!eglInitialize(display, NULL, NULL));
    assert(eglGetError() == EGL_CONTEXT_LOST);
    assert(eglGetError() == EGL_SUCCESS);

    lost = false;
    assert(eglInitialize(display, NULL, NULL));
    EGLContext ctx = context();
    const EGLint attrs[] = {EGL_WIDTH, 16, EGL_HEIGHT, 16, EGL_NONE};
    EGLSurface surf = eglCreatePbufferSurface(display, config, attrs);
    assert(surf && eglMakeCurrent(display, surf, surf, ctx));
    assert(eglSwapBuffers(display, surf));

    lost = true;
    assert(!eglSwapBuffers(display, surf));
    pthread_t other;
    assert(pthread_create(&other, NULL, read_error_from_another_thread, NULL) == 0);
    assert(pthread_join(other, NULL) == 0);
    assert(eglGetError() == EGL_CONTEXT_LOST);
    assert(eglGetError() == EGL_SUCCESS);
    assert(eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    assert(eglDestroyContext(display, ctx));
    assert(eglDestroySurface(display, surf));
    assert(eglTerminate(display));

    lost = false; // simulate the backend accepting a fresh display session
    assert(eglInitialize(display, NULL, NULL));
    EGLContext fresh = context();
    assert(fresh != ctx);
    assert(eglDestroyContext(display, fresh) && eglTerminate(display));
    return 0;
}
