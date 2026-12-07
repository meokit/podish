// Exercise the optional config negotiation with the existing native-window
// transport mock. Old Browser writes only renderable/presentation; no new
// ABI output is required for its existing managed single-config behavior.
#define main reentry_probe_main
#define pg_call mock_reentry_call
#include "native-egl-reentry-lock.c"
#undef main
#undef pg_call

static bool legacy_browser;
static unsigned negotiated_opaque;
static unsigned context_selector, surface_selector, window_selector;

int pg_call(uint32_t operation, const pg_arg args[PG_WORDS]) {
    if (operation == PG_INIT) {
        assert(args[0] == PG_ABI && args[6] == PG_ASYNC_FENCE_ABI);
        if (legacy_browser) {
            *(EGLint*)(uintptr_t)args[1] = EGL_OPENGL_ES2_BIT | 0x40;
            *(EGLint*)(uintptr_t)args[4] = PG_PRESENT_ANDROID_FENCE;
            return PG_ABI; // exactly the legacy Browser output set
        }
        int result = mock_reentry_call(operation, args);
        *(EGLint*)(uintptr_t)args[1] |= 0x40;
        *(EGLint*)(uintptr_t)args[7] = (EGLint)negotiated_opaque;
        return result;
    }
    if (operation == PG_CREATE_CONTEXT)
        context_selector = (unsigned)args[4];
    if (operation == PG_CREATE_SURFACE)
        surface_selector = (unsigned)args[3];
    if (operation == PG_CREATE_ANDROID_WINDOW)
        window_selector = (unsigned)args[2];
    return mock_reentry_call(operation, args);
}

static EGLint attribute(EGLConfig c, EGLint a) {
    EGLint value;
    assert(eglGetConfigAttrib(display, c, a, &value));
    return value;
}

static void assert_legacy(void) {
    EGLConfig configs[2];
    EGLint count;
    legacy_browser = true;
    assert(eglInitialize(display, NULL, NULL));
    assert(eglGetConfigs(display, NULL, 0, &count) && count == 1);
    assert(eglGetConfigs(display, configs, 2, &count) && count == 1 && configs[0] == config);
    assert(attribute(config, EGL_ALPHA_SIZE) == 8);
    assert(attribute(config, EGL_NATIVE_VISUAL_ID) == 1);
    assert(attribute(config, EGL_SURFACE_TYPE) == (EGL_WINDOW_BIT | EGL_PBUFFER_BIT));
    const EGLint request[] = {EGL_RED_SIZE, 8, EGL_ALPHA_SIZE, 0, EGL_NONE};
    assert(eglChooseConfig(display, request, configs, 2, &count) && count == 1 && configs[0] == config);
    EGLConfig opaque = (EGLConfig)(uintptr_t)2;
    EGLint a;
    assert(!eglGetConfigAttrib(display, opaque, EGL_ALPHA_SIZE, &a) && eglGetError() == EGL_BAD_CONFIG);
    EGLContext c = context();
    EGLSurface s = eglCreatePbufferSurface(display, config, NULL);
    assert(s && context_selector == 0 && surface_selector == 0);
    assert(eglDestroyContext(display, c) && eglDestroySurface(display, s));
    assert(eglTerminate(display));
}

int main(void) {
    display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    assert(display != EGL_NO_DISPLAY);
    assert_legacy();
    legacy_browser = false;
    negotiated_opaque = EGL_PBUFFER_BIT;
    assert(eglInitialize(display, NULL, NULL));
    EGLConfig configs[2];
    EGLint count;
    assert(eglGetConfigs(display, NULL, 0, &count) && count == 2);
    assert(eglGetConfigs(display, configs, 2, &count) && count == 2);
    EGLConfig opaque = configs[1];
    assert(configs[0] == config && opaque != config);
    assert(attribute(opaque, EGL_ALPHA_SIZE) == 0);
    assert(attribute(opaque, EGL_BUFFER_SIZE) == 24);
    assert(attribute(opaque, EGL_NATIVE_VISUAL_ID) == 0);
    assert(attribute(opaque, EGL_SURFACE_TYPE) == EGL_PBUFFER_BIT);
    const EGLint pbuffer[] = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_ALPHA_SIZE, 0, EGL_NONE};
    assert(eglChooseConfig(display, pbuffer, NULL, 0, &count) && count == 2);
    assert(eglChooseConfig(display, pbuffer, configs, 1, &count) && count == 1 && configs[0] == config);
    const EGLint implicit_window[] = {EGL_ALPHA_SIZE, 0, EGL_RENDERABLE_TYPE, 0x40, EGL_NONE};
    assert(eglChooseConfig(display, implicit_window, configs, 2, &count) && count == 1 && configs[0] == config);
    const EGLint exact_id[] = {EGL_CONFIG_ID, 2, EGL_NONE};
    assert(eglChooseConfig(display, exact_id, configs, 2, &count) && count == 1 && configs[0] == opaque);
    assert(eglCreateWindowSurface(display, opaque, 0, NULL) == EGL_NO_SURFACE && eglGetError() == EGL_BAD_MATCH);
    const EGLint es3[] = {EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE};
    EGLContext c = eglCreateContext(display, opaque, EGL_NO_CONTEXT, es3);
    EGLSurface s = eglCreatePbufferSurface(display, opaque, NULL);
    assert(c && s && context_selector == 1 && surface_selector == 1);
    EGLint id;
    assert(eglQueryContext(display, c, EGL_CONFIG_ID, &id) && id == 2);
    assert(eglQuerySurface(display, s, EGL_CONFIG_ID, &id) && id == 2);
    assert(eglDestroyContext(display, c) && eglDestroySurface(display, s));
    assert(eglTerminate(display));

    // Only the explicitly proven Android profile gets RGBX windows.
    negotiated_opaque = EGL_PBUFFER_BIT | EGL_WINDOW_BIT;
    assert(eglInitialize(display, NULL, NULL));
    assert(eglChooseConfig(display, implicit_window, configs, 2, &count) && count == 2);
    assert(attribute(opaque, EGL_NATIVE_VISUAL_ID) == 2);
    assert(attribute(opaque, EGL_SURFACE_TYPE) == (EGL_PBUFFER_BIT | EGL_WINDOW_BIT));
    struct fake_window f;
    init_window(&f);
    c = eglCreateContext(display, opaque, EGL_NO_CONTEXT, es3);
    s = eglCreateWindowSurface(display, opaque, (EGLNativeWindowType)&f, NULL);
    assert(c && s && context_selector == 1 && window_selector == 1);
    assert(eglQuerySurface(display, s, EGL_CONFIG_ID, &id) && id == 2);
    assert(eglMakeCurrent(display, s, s, c) && eglSwapBuffers(display, s));
    assert(eglReleaseThread());
    assert(eglDestroyContext(display, c) && eglDestroySurface(display, s));
    dispose_window(&f);
    assert(eglTerminate(display));
    assert_legacy(); // reinitialization must reset the previously negotiated capability
    puts("PASS: native opaque pbuffer selection and unchanged legacy Browser config");
    return 0;
}
