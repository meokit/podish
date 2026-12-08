/* Test-only namespaced wrapper: Emscripten's WebGL JS library also defines
 * glGetError. Do not export that name directly as a Module API. */
extern unsigned int glGetError(void);

int podish_static_probe_gl_error(void) {
    return (int)glGetError();
}
