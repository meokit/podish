#include <EGL/egl.h>
#include <GLES3/gl3.h>
#include <fcntl.h>
#include <linux/fb.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>
#if defined(__aarch64__)
#include <sys/mman.h>
#ifndef MAP_FIXED_NOREPLACE
#define MAP_FIXED_NOREPLACE 0x100000
#endif
#endif

#define EGL_OPENGL_ES3_BIT_KHR 0x0040
#define EGL_CONTEXT_MINOR_VERSION_KHR 0x30FB

#define CHECK(expr)                                                                                                    \
    do {                                                                                                               \
        if (!(expr)) {                                                                                                 \
            fprintf(stderr, "line %d: %s (EGL 0x%x, GL 0x%x)\n", __LINE__, #expr, eglGetError(), glGetError());        \
            exit(1);                                                                                                   \
        }                                                                                                              \
    } while (0)

static GLuint shader(GLenum type, const char* source) {
    GLuint id = glCreateShader(type);
    glShaderSource(id, 1, &source, NULL);
    glCompileShader(id);
    GLint ok = 0;
    glGetShaderiv(id, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        char log[1024] = {0};
        glGetShaderInfoLog(id, sizeof(log), NULL, log);
        fprintf(stderr, "%s\n", log);
    }
    CHECK(ok);
    return id;
}

static GLuint renderer(void) {
    GLuint vs = shader(GL_VERTEX_SHADER, "#version 300 es\n"
                                         "layout(location=0) in ivec2 xy;\n"
                                         "void main(){gl_Position=vec4(vec2(xy),0.,1.);}\n");
    GLuint fs = shader(GL_FRAGMENT_SHADER, "#version 300 es\n"
                                           "precision mediump float; precision mediump sampler3D;\n"
                                           "uniform sampler3D image; uniform mat2x3 weights; out vec4 color;\n"
                                           "void main(){color=texelFetch(image,ivec3(1,1,1),0)*weights[1].y;}\n");
    GLuint program = glCreateProgram();
    glAttachShader(program, vs);
    glAttachShader(program, fs);
    glLinkProgram(program);
    GLint linked = 0;
    glGetProgramiv(program, GL_LINK_STATUS, &linked);
    CHECK(linked);
    glDeleteShader(vs);
    glDeleteShader(fs);
    glUseProgram(program);
    GLfloat matrix[] = {2, 3, 4, 5, 1, 6}, copy[6] = {0};
    GLint location = glGetUniformLocation(program, "weights");
    glUniformMatrix2x3fv(location, 1, GL_FALSE, matrix);
    glGetUniformfv(program, location, copy);
    CHECK(memcmp(matrix, copy, sizeof(copy)) == 0);
    const char* names[] = {"image", "weights"};
    GLuint indices[2] = {GL_INVALID_INDEX, GL_INVALID_INDEX};
    GLint types[2] = {0};
#if defined(__aarch64__)
    void* hint = (void*)(uintptr_t)UINT64_C(0x100040000);
    char* high = mmap(hint, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    CHECK(high == hint);
    const char** high_names = (const char**)high;
    strcpy(high + 64, names[0]);
    strcpy(high + 128, names[1]);
    high_names[0] = high + 64;
    high_names[1] = high + 128;
    GLuint* high_indices = (GLuint*)(high + 256);
    high_indices[0] = high_indices[1] = GL_INVALID_INDEX;
    glGetUniformIndices(program, 2, high_names, high_indices);
    memcpy(indices, high_indices, sizeof(indices));
    CHECK(munmap(high, 4096) == 0);
#else
    glGetUniformIndices(program, 2, names, indices);
#endif
    CHECK(indices[0] != GL_INVALID_INDEX && indices[1] != GL_INVALID_INDEX);
    glGetActiveUniformsiv(program, 2, indices, GL_UNIFORM_TYPE, types);
    CHECK(types[0] == GL_SAMPLER_3D && types[1] == GL_FLOAT_MAT2x3);
    return program;
}

static void transform_feedback(void) {
    GLint attribs = -1, separate = -1, interleaved = -1;
    glGetIntegerv(GL_MAX_TRANSFORM_FEEDBACK_SEPARATE_ATTRIBS, &attribs);
    glGetIntegerv(GL_MAX_TRANSFORM_FEEDBACK_SEPARATE_COMPONENTS, &separate);
    glGetIntegerv(GL_MAX_TRANSFORM_FEEDBACK_INTERLEAVED_COMPONENTS, &interleaved);
    CHECK(glGetError() == GL_NO_ERROR);
    GLuint vs =
        shader(GL_VERTEX_SHADER, "#version 300 es\n"
                                 "out float capture; void main(){capture=0.25; gl_Position=vec4(0.,0.,0.,1.);}");
    GLuint fs = shader(GL_FRAGMENT_SHADER, "#version 300 es\n"
                                           "precision mediump float; out vec4 color; void main(){color=vec4(1.);}");
    GLuint program = glCreateProgram();
    glAttachShader(program, vs);
    glAttachShader(program, fs);
    const char* varyings[] = {"capture"};
    GLuint tf = 0, buffer = 0;
    glGenBuffers(1, &buffer);
    GLsizei length = -1, size = -1;
    GLenum type = 0;
    char name[32] = {0};
    if (getenv("PODISH_EXPECT_NO_TF")) {
        CHECK(attribs == 0 && separate == 0 && interleaved == 0);
#define TF_ERROR(call)                                                                                                 \
    do {                                                                                                               \
        call;                                                                                                          \
        CHECK(glGetError() == GL_INVALID_OPERATION);                                                                   \
        CHECK(glGetError() == GL_NO_ERROR);                                                                            \
    } while (0)
        TF_ERROR(glTransformFeedbackVaryings(program, 1, varyings, GL_INTERLEAVED_ATTRIBS));
        TF_ERROR(glGetTransformFeedbackVarying(program, 0, sizeof(name), &length, &size, &type, name));
        TF_ERROR(glGenTransformFeedbacks(1, &tf));
        CHECK(tf == 0);
        TF_ERROR(glBindTransformFeedback(GL_TRANSFORM_FEEDBACK, 0));
        TF_ERROR(glDeleteTransformFeedbacks(1, &tf));
        TF_ERROR(CHECK(glIsTransformFeedback(0) == GL_FALSE));
        TF_ERROR(glBeginTransformFeedback(GL_POINTS));
        TF_ERROR(glPauseTransformFeedback());
        TF_ERROR(glResumeTransformFeedback());
        TF_ERROR(glEndTransformFeedback());
        TF_ERROR(glBindBuffer(GL_TRANSFORM_FEEDBACK_BUFFER, buffer));
        TF_ERROR(glBindBufferBase(GL_TRANSFORM_FEEDBACK_BUFFER, 0, buffer));
        TF_ERROR(glBindBufferRange(GL_TRANSFORM_FEEDBACK_BUFFER, 0, buffer, 0, 4));
        float data = 0.25f;
        TF_ERROR(glBufferData(GL_TRANSFORM_FEEDBACK_BUFFER, sizeof(data), &data, GL_STATIC_DRAW));
        TF_ERROR(glBufferSubData(GL_TRANSFORM_FEEDBACK_BUFFER, 0, sizeof(data), &data));
        TF_ERROR(glCopyBufferSubData(GL_TRANSFORM_FEEDBACK_BUFFER, GL_ARRAY_BUFFER, 0, 0, sizeof(data)));
        TF_ERROR(glCopyBufferSubData(GL_ARRAY_BUFFER, GL_TRANSFORM_FEEDBACK_BUFFER, 0, 0, sizeof(data)));
        TF_ERROR(CHECK(glMapBufferRange(GL_TRANSFORM_FEEDBACK_BUFFER, 0, sizeof(data), GL_MAP_READ_BIT) == NULL));
        TF_ERROR(glFlushMappedBufferRange(GL_TRANSFORM_FEEDBACK_BUFFER, 0, sizeof(data)));
        TF_ERROR(CHECK(glUnmapBuffer(GL_TRANSFORM_FEEDBACK_BUFFER) == GL_FALSE));
        void* ptr = NULL;
        GLint parameter = -1;
        GLint64 parameter64 = -1;
        TF_ERROR(glGetBufferPointerv(GL_TRANSFORM_FEEDBACK_BUFFER, GL_BUFFER_MAP_POINTER, &ptr));
        TF_ERROR(glGetBufferParameteriv(GL_TRANSFORM_FEEDBACK_BUFFER, GL_BUFFER_SIZE, &parameter));
        TF_ERROR(glGetBufferParameteri64v(GL_TRANSFORM_FEEDBACK_BUFFER, GL_BUFFER_SIZE, &parameter64));
        TF_ERROR(glGetIntegeri_v(GL_TRANSFORM_FEEDBACK_BUFFER_BINDING, 0, &parameter));
        TF_ERROR(glGetInteger64i_v(GL_TRANSFORM_FEEDBACK_BUFFER_START, 0, &parameter64));
        GLuint query;
        glGenQueries(1, &query);
        TF_ERROR(glBeginQuery(GL_TRANSFORM_FEEDBACK_PRIMITIVES_WRITTEN, query));
        TF_ERROR(glGetQueryiv(GL_TRANSFORM_FEEDBACK_PRIMITIVES_WRITTEN, GL_CURRENT_QUERY, &parameter));
        TF_ERROR(glEndQuery(GL_TRANSFORM_FEEDBACK_PRIMITIVES_WRITTEN));
        glDeleteQueries(1, &query);
        // Rasterizer discard is independently usable without TF.
        GLboolean enabled = GL_FALSE;
        glEnable(GL_RASTERIZER_DISCARD);
        glGetBooleanv(GL_RASTERIZER_DISCARD, &enabled);
        CHECK(enabled && glGetError() == GL_NO_ERROR);
        glDisable(GL_RASTERIZER_DISCARD);
#undef TF_ERROR
        puts("PASS: absent TF limits are zero; all ten TF APIs and TF buffer/query targets reject");
    } else {
        CHECK(attribs > 0 && separate > 0 && interleaved > 0);
        glTransformFeedbackVaryings(program, 1, varyings, GL_INTERLEAVED_ATTRIBS);
    }
    glLinkProgram(program);
    GLint linked = 0;
    glGetProgramiv(program, GL_LINK_STATUS, &linked);
    CHECK(linked && glGetError() == GL_NO_ERROR);
    if (!getenv("PODISH_EXPECT_NO_TF")) {
        glGetTransformFeedbackVarying(program, 0, sizeof(name), &length, &size, &type, name);
        CHECK(size == 1 && type == GL_FLOAT && !strcmp(name, "capture"));
        glGenTransformFeedbacks(1, &tf);
        glBindTransformFeedback(GL_TRANSFORM_FEEDBACK, tf);
        CHECK(glIsTransformFeedback(tf));
        glBindBuffer(GL_TRANSFORM_FEEDBACK_BUFFER, buffer);
        glBufferData(GL_TRANSFORM_FEEDBACK_BUFFER, sizeof(float), NULL, GL_STATIC_READ);
        glBindBufferBase(GL_TRANSFORM_FEEDBACK_BUFFER, 0, buffer);
        glUseProgram(program);
        glEnable(GL_RASTERIZER_DISCARD);
        glBeginTransformFeedback(GL_POINTS);
        glPauseTransformFeedback();
        glResumeTransformFeedback();
        glDrawArrays(GL_POINTS, 0, 1);
        glEndTransformFeedback();
        glDisable(GL_RASTERIZER_DISCARD);
        float* value = glMapBufferRange(GL_TRANSFORM_FEEDBACK_BUFFER, 0, sizeof(float), GL_MAP_READ_BIT);
        CHECK(value && *value == 0.25f);
        CHECK(glUnmapBuffer(GL_TRANSFORM_FEEDBACK_BUFFER));
        glBindTransformFeedback(GL_TRANSFORM_FEEDBACK, 0);
        glDeleteTransformFeedbacks(1, &tf);
        CHECK(!glIsTransformFeedback(tf));
        puts("PASS: native TF varying capture, pause/resume and mapped result");
    }
    glUseProgram(0);
    glDeleteBuffers(1, &buffer);
    glDeleteProgram(program);
    glDeleteShader(vs);
    glDeleteShader(fs);
    CHECK(glGetError() == GL_NO_ERROR);
}

static void uniform_buffer_sampler(void) {
    GLuint vs =
        shader(GL_VERTEX_SHADER, "#version 300 es\n"
                                 "void main(){gl_Position=vec4(gl_VertexID==1?3.:-1.,gl_VertexID==2?3.:-1.,0.,1.);}");
    GLuint fs =
        shader(GL_FRAGMENT_SHADER,
               "#version 300 es\n"
               "precision mediump float; uniform sampler2D image; layout(std140) uniform Weights { vec4 weight; };"
               "out vec4 color; void main(){color=texture(image,vec2(0.5))*weight;}");
    GLuint program = glCreateProgram();
    glAttachShader(program, vs);
    glAttachShader(program, fs);
    glLinkProgram(program);
    GLint linked = 0;
    glGetProgramiv(program, GL_LINK_STATUS, &linked);
    CHECK(linked);
    GLuint block = glGetUniformBlockIndex(program, "Weights");
    CHECK(block != GL_INVALID_INDEX);
    GLuint ubo, texture, sampler;
    glGenBuffers(1, &ubo);
    glBindBuffer(GL_UNIFORM_BUFFER, ubo);
    const float weights[] = {0, 1, 0, 1};
    glBufferData(GL_UNIFORM_BUFFER, sizeof(weights), weights, GL_STATIC_DRAW);
    glUniformBlockBinding(program, block, 0);
    glBindBufferBase(GL_UNIFORM_BUFFER, 0, ubo);
    glGenTextures(1, &texture);
    glBindTexture(GL_TEXTURE_2D, texture);
    const unsigned char white[] = {255, 255, 255, 255};
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, white);
    glGenSamplers(1, &sampler);
    glSamplerParameteri(sampler, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glSamplerParameteri(sampler, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glBindSampler(0, sampler);
    glUseProgram(program);
    glViewport(0, 0, 8, 8);
    glDrawArraysInstanced(GL_TRIANGLES, 0, 3, 2);
    unsigned char pixel[4] = {0};
    glReadPixels(1, 1, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    CHECK(glGetError() == GL_NO_ERROR && pixel[0] == 0 && pixel[1] == 255 && pixel[2] == 0 && pixel[3] == 255);
    glBindSampler(0, 0);
    glUseProgram(0);
    glDeleteSamplers(1, &sampler);
    glDeleteTextures(1, &texture);
    glDeleteBuffers(1, &ubo);
    glDeleteProgram(program);
    glDeleteShader(vs);
    glDeleteShader(fs);
    CHECK(glGetError() == GL_NO_ERROR);
    puts("PASS: ESSL300 UBO, sampler2D, sampler object and instanced draw");
}

static void draw(void) {
    GLuint vao, buffers[2], texture;
    glGenVertexArrays(1, &vao);
    glBindVertexArray(vao);
    CHECK(glIsVertexArray(vao));
    glGenBuffers(2, buffers);
    glBindBuffer(GL_ARRAY_BUFFER, buffers[0]);
    static const GLint vertices[] = {99, -1, -1, 3, -1, -1, 3};
    glBufferData(GL_ARRAY_BUFFER, sizeof(vertices), vertices, GL_STATIC_DRAW);
    glVertexAttribIPointer(0, 2, GL_INT, 0, (void*)sizeof(GLint));
    glEnableVertexAttribArray(0);
    void* pointer = NULL;
    glGetVertexAttribPointerv(0, GL_VERTEX_ATTRIB_ARRAY_POINTER, &pointer);
    CHECK(pointer == (void*)sizeof(GLint));
#if defined(__aarch64__)
    glVertexAttribIPointer(0, 2, GL_INT, 0, (void*)(uintptr_t)UINT64_C(0x100000004));
    pointer = NULL;
    glGetVertexAttribPointerv(0, GL_VERTEX_ATTRIB_ARRAY_POINTER, &pointer);
    CHECK((uintptr_t)pointer == UINT64_C(0x100000004) && glGetError() == GL_NO_ERROR);
    glVertexAttribIPointer(0, 2, GL_INT, 0, (void*)sizeof(GLint));
#endif
    glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, buffers[1]);
    static const GLuint indices[] = {99, 0, 1, 2};
    glBufferData(GL_ELEMENT_ARRAY_BUFFER, sizeof(indices), indices, GL_STATIC_DRAW);

    glGenTextures(1, &texture);
    glBindTexture(GL_TEXTURE_3D, texture);
    glTexStorage3D(GL_TEXTURE_3D, 1, GL_RGBA8, 2, 2, 2);
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    unsigned char pixels[4 * 4 * 4 * 3] = {0};
    size_t last = (2 * 4 * 4 + 2 * 4 + 2) * 4;
    pixels[last + 1] = pixels[last + 3] = 255;
    glPixelStorei(GL_UNPACK_ROW_LENGTH, 4);
    glPixelStorei(GL_UNPACK_IMAGE_HEIGHT, 4);
    glPixelStorei(GL_UNPACK_SKIP_IMAGES, 1);
    glPixelStorei(GL_UNPACK_SKIP_ROWS, 1);
    glPixelStorei(GL_UNPACK_SKIP_PIXELS, 1);
    glTexSubImage3D(GL_TEXTURE_3D, 0, 0, 0, 0, 2, 2, 2, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    CHECK(glGetError() == GL_NO_ERROR);

    GLuint program = renderer();
    glViewport(0, 0, 8, 8);
    glDrawElementsInstanced(GL_TRIANGLES, 3, GL_UNSIGNED_INT, (void*)sizeof(GLuint), 2);
    unsigned char pixel[4] = {0};
    glReadPixels(1, 1, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    CHECK(pixel[0] == 0 && pixel[1] == 255 && pixel[2] == 0 && pixel[3] == 255);

    glBindVertexArray(0);
    glBindBuffer(GL_ARRAY_BUFFER, 0);
    glVertexAttribIPointer(0, 2, GL_INT, 0, vertices + 1);
    glEnableVertexAttribArray(0);
    glClearColor(0, 0, 0, 0);
    glClear(GL_COLOR_BUFFER_BIT);
    glDrawRangeElements(GL_TRIANGLES, 0, 2, 3, GL_UNSIGNED_INT, indices + 1);
    glReadPixels(1, 1, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    CHECK(glGetError() == GL_NO_ERROR && pixel[1] == 255);
    glDisableVertexAttribArray(0);
    glDeleteProgram(program);
    glDeleteTextures(1, &texture);
    glDeleteBuffers(2, buffers);
    glDeleteVertexArrays(1, &vao);
}

static void pixel_buffer_and_mapping(void) {
    GLuint buffers[2];
    glGenBuffers(2, buffers);
    glBindBuffer(GL_PIXEL_PACK_BUFFER, buffers[0]);
    unsigned char initial[64];
    memset(initial, 0x55, sizeof(initial));
    glBufferData(GL_PIXEL_PACK_BUFFER, sizeof(initial), initial, GL_STREAM_READ);
    glPixelStorei(GL_PACK_ROW_LENGTH, 4);
    glPixelStorei(GL_PACK_SKIP_ROWS, 1);
    glPixelStorei(GL_PACK_SKIP_PIXELS, 1);
    glReadPixels(1, 1, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, (void*)4);
    GLint64 bytes = 0;
    glGetBufferParameteri64v(GL_PIXEL_PACK_BUFFER, GL_BUFFER_SIZE, &bytes);
    CHECK(bytes == sizeof(initial));
    unsigned char* map = glMapBufferRange(GL_PIXEL_PACK_BUFFER, 0, sizeof(initial), GL_MAP_READ_BIT);
    CHECK(map && map[23] == 0x55 && map[24] == 0 && map[25] == 255 && map[26] == 0 && map[27] == 255 &&
          map[28] == 0x55);
    void* pointer = NULL;
    glGetBufferPointerv(GL_PIXEL_PACK_BUFFER, GL_BUFFER_MAP_POINTER, &pointer);
    CHECK(pointer == map);
#if defined(__aarch64__)
    void* hint = (void*)(uintptr_t)UINT64_C(0x100060000);
    void** high = mmap(hint, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    CHECK((void*)high == hint);
    *high = (void*)(uintptr_t)UINT64_C(0xaaaaaaaaaaaaaaaa);
    glGetBufferPointerv(GL_PIXEL_PACK_BUFFER, GL_BUFFER_MAP_POINTER, high);
    CHECK(*high == map && munmap(high, 4096) == 0);
#endif
    CHECK(glUnmapBuffer(GL_PIXEL_PACK_BUFFER));
    glGetBufferPointerv(GL_PIXEL_PACK_BUFFER, GL_BUFFER_MAP_POINTER, &pointer);
    CHECK(pointer == NULL);
#if defined(__aarch64__)
    CHECK(!glMapBufferRange(GL_PIXEL_PACK_BUFFER, (GLintptr)UINT64_C(0x100000004), 4, GL_MAP_READ_BIT));
    CHECK(glGetError() == GL_INVALID_VALUE);
    CHECK(!glMapBufferRange(GL_PIXEL_PACK_BUFFER, 0, (GLsizeiptr)UINT64_C(0x100000004), GL_MAP_READ_BIT));
    CHECK(glGetError() == GL_OUT_OF_MEMORY);
#endif

    glBindBuffer(GL_COPY_WRITE_BUFFER, buffers[1]);
    glBufferData(GL_COPY_WRITE_BUFFER, sizeof(initial), initial, GL_DYNAMIC_COPY);
    map = glMapBufferRange(GL_COPY_WRITE_BUFFER, 8, 16, GL_MAP_WRITE_BIT | GL_MAP_FLUSH_EXPLICIT_BIT);
    CHECK(map);
    map[0] = 0x11;
    map[5] = 0x22;
    glFlushMappedBufferRange(GL_COPY_WRITE_BUFFER, 4, 4);
    CHECK(glUnmapBuffer(GL_COPY_WRITE_BUFFER));
    map = glMapBufferRange(GL_COPY_WRITE_BUFFER, 8, 16, GL_MAP_READ_BIT);
    CHECK(map && map[0] == 0x55 && map[4] == 0x55 && map[5] == 0x22 && map[6] == 0x55);
    glBufferData(GL_COPY_WRITE_BUFFER, sizeof(initial), initial, GL_DYNAMIC_COPY);
    glGetBufferPointerv(GL_COPY_WRITE_BUFFER, GL_BUFFER_MAP_POINTER, &pointer);
    CHECK(pointer == NULL);
    glDeleteBuffers(1, &buffers[1]);
    // Leave a pack buffer and non-default pixel-store state bound across swap.
    CHECK(glGetError() == GL_NO_ERROR);
}

static void sync_objects(void) {
    GLsync fence = glFenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
    CHECK(fence && glIsSync(fence));
#if defined(__aarch64__)
    GLsync forged = (GLsync)((uintptr_t)fence | UINT64_C(0x100000000));
    CHECK(!glIsSync(forged) && glIsSync(fence));
#endif
    GLint size = 0, type = 0;
    glGetSynciv(fence, GL_SYNC_CONDITION, 1, &size, &type);
    CHECK(size == 1 && type == GL_SYNC_GPU_COMMANDS_COMPLETE);
    glWaitSync(fence, 0, GL_TIMEOUT_IGNORED);
    GLenum status = glClientWaitSync(fence, GL_SYNC_FLUSH_COMMANDS_BIT, UINT64_C(5000000000));
    CHECK(status == GL_ALREADY_SIGNALED || status == GL_CONDITION_SATISFIED);
    glDeleteSync(fence);
    CHECK(!glIsSync(fence) && glGetError() == GL_NO_ERROR);
}

static void share_objects(EGLDisplay display, EGLConfig config, EGLSurface surface, EGLContext context,
                          const EGLint* attributes) {
    EGLContext shared = eglCreateContext(display, config, context, attributes);
    CHECK(shared != EGL_NO_CONTEXT);
    GLuint buffer;
    glGenBuffers(1, &buffer);
    glBindBuffer(GL_ARRAY_BUFFER, buffer);
    unsigned char initial[4] = {1, 2, 3, 4};
    glBufferData(GL_ARRAY_BUFFER, sizeof(initial), initial, GL_DYNAMIC_DRAW);
    unsigned char* map = glMapBufferRange(GL_ARRAY_BUFFER, 0, sizeof(initial), GL_MAP_WRITE_BIT);
    CHECK(map);
    map[0] = 42;
    GLsync fence = glFenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
    CHECK(fence && eglMakeCurrent(display, surface, surface, shared));
    CHECK(glIsSync(fence));
    glDeleteSync(fence);
    glBindBuffer(GL_ARRAY_BUFFER, buffer);
    void* pointer = NULL;
    glGetBufferPointerv(GL_ARRAY_BUFFER, GL_BUFFER_MAP_POINTER, &pointer);
    CHECK(pointer == map && glUnmapBuffer(GL_ARRAY_BUFFER));
    map = glMapBufferRange(GL_ARRAY_BUFFER, 0, sizeof(initial), GL_MAP_READ_BIT);
    CHECK(map && map[0] == 42 && memcmp(map + 1, initial + 1, sizeof(initial) - 1) == 0);
    glDeleteBuffers(1, &buffer);
    CHECK(glGetError() == GL_NO_ERROR && eglMakeCurrent(display, surface, surface, context));
    CHECK(!glIsSync(fence) && eglDestroyContext(display, shared));
}

// Standard GLES3 reversed-destination blit used by offscreen-rendered games.
static void reversed_blit_orientation(void) {
    GLuint texture, fbo;
    glGenTextures(1, &texture);
    glBindTexture(GL_TEXTURE_2D, texture);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, 8, 8, 0, GL_RGBA, GL_UNSIGNED_BYTE, NULL);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glGenFramebuffers(1, &fbo);
    glBindFramebuffer(GL_FRAMEBUFFER, fbo);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);
    CHECK(glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    glClearColor(0, 1, 0, 1);
    glClear(GL_COLOR_BUFFER_BIT);
    glEnable(GL_SCISSOR_TEST);
    glScissor(0, 0, 8, 4);
    glClearColor(1, 0, 0, 1);
    glClear(GL_COLOR_BUFFER_BIT);
    glDisable(GL_SCISSOR_TEST);
    glReadBuffer(GL_COLOR_ATTACHMENT0);
    glBindFramebuffer(GL_DRAW_FRAMEBUFFER, 0);
    glBlitFramebuffer(0, 0, 8, 8, 0, 8, 8, 0, GL_COLOR_BUFFER_BIT, GL_NEAREST);
    glBindFramebuffer(GL_READ_FRAMEBUFFER, 0);
    unsigned char pixel[4];
    glReadPixels(1, 1, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    CHECK(glGetError() == GL_NO_ERROR && pixel[0] == 0 && pixel[1] == 255 && pixel[2] == 0);
    glReadPixels(1, 6, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
    CHECK(glGetError() == GL_NO_ERROR && pixel[0] == 255 && pixel[1] == 0 && pixel[2] == 0);
    glBindTexture(GL_TEXTURE_2D, 0);
    glDeleteFramebuffers(1, &fbo);
    glDeleteTextures(1, &texture);
    CHECK(glGetError() == GL_NO_ERROR);
    puts("PASS: GLES3 reversed blit default framebuffer orientation");
}

static void check_framebuffer(void) {
    int fd = open("/dev/fb0", O_RDONLY);
    struct fb_fix_screeninfo fixed;
    struct fb_var_screeninfo variable;
    CHECK(fd >= 0 && ioctl(fd, FBIOGET_FSCREENINFO, &fixed) == 0 && ioctl(fd, FBIOGET_VSCREENINFO, &variable) == 0 &&
          variable.bits_per_pixel == 32);
    uint32_t pixel;
    off_t offset = (variable.yres - 2) * fixed.line_length + 4;
    CHECK(lseek(fd, offset, SEEK_SET) == offset && read(fd, &pixel, sizeof(pixel)) == sizeof(pixel));
    CHECK((pixel & 0x00ffffff) == 0x0000ff00);
    close(fd);
}

int main(void) {
    EGLDisplay display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    CHECK(display != EGL_NO_DISPLAY && eglInitialize(display, NULL, NULL));
    EGLint surface_type = getenv("PODISH_TEST_FBDEV") ? EGL_WINDOW_BIT : EGL_PBUFFER_BIT;
    const EGLint config_attrs[] = {EGL_SURFACE_TYPE, surface_type, EGL_RENDERABLE_TYPE,
                                   EGL_OPENGL_ES2_BIT | EGL_OPENGL_ES3_BIT_KHR, EGL_NONE};
    EGLConfig config;
    EGLint count = 0, version = 0;
    CHECK(eglChooseConfig(display, config_attrs, &config, 1, &count) && count == 1);
    const EGLint attributes[] = {EGL_CONTEXT_CLIENT_VERSION, 3, EGL_CONTEXT_MINOR_VERSION_KHR, 0, EGL_NONE};
    EGLContext context = eglCreateContext(display, config, EGL_NO_CONTEXT, attributes);
    CHECK(context != EGL_NO_CONTEXT);
    CHECK(eglQueryContext(display, context, EGL_CONTEXT_CLIENT_VERSION, &version) && version == 3);
    const EGLint surface_attrs[] = {EGL_WIDTH, 8, EGL_HEIGHT, 8, EGL_NONE};
    EGLSurface surface = surface_type == EGL_WINDOW_BIT ? eglCreateWindowSurface(display, config, 0, NULL)
                                                        : eglCreatePbufferSurface(display, config, surface_attrs);
    CHECK(surface != EGL_NO_SURFACE && eglMakeCurrent(display, surface, surface, context));

    const char* gl_version = (const char*)glGetString(GL_VERSION);
    CHECK(gl_version && strstr(gl_version, "OpenGL ES 3.0"));
    GLint major = 0, minor = -1, extensions = -1;
    glGetIntegerv(GL_MAJOR_VERSION, &major);
    glGetIntegerv(GL_MINOR_VERSION, &minor);
    glGetIntegerv(GL_NUM_EXTENSIONS, &extensions);
    CHECK(major == 3 && minor == 0);
    // The ordinary native context used by this probe previously exposed no
    // extensions. ASTC LDR is the only newly allowed name, and only if the
    // actual compressed-format inventory contains all 28 ASTC LDR formats.
    GLint format_count = 0;
    glGetIntegerv(GL_NUM_COMPRESSED_TEXTURE_FORMATS, &format_count);
    CHECK(format_count >= 0 && format_count <= 1024);
    GLint formats[1024] = {0};
    glGetIntegerv(GL_COMPRESSED_TEXTURE_FORMATS, formats);
    uint32_t astc = 0;
    for (int i = 0; i < format_count; ++i) {
        if (formats[i] >= 0x93b0 && formats[i] <= 0x93bd)
            astc |= 1u << (formats[i] - 0x93b0);
        if (formats[i] >= 0x93d0 && formats[i] <= 0x93dd)
            astc |= 1u << (14 + formats[i] - 0x93d0);
    }
    const char* extension_string = (const char*)glGetString(GL_EXTENSIONS);
    CHECK(extension_string != NULL);
    if (astc == ((1u << 28) - 1)) {
        CHECK(extensions == 1 && strcmp(extension_string, "GL_KHR_texture_compression_astc_ldr") == 0);
        const char* indexed = (const char*)glGetStringi(GL_EXTENSIONS, 0);
        CHECK(indexed && strcmp(indexed, extension_string) == 0);
    } else {
        CHECK(extensions == 0 && extension_string[0] == '\0');
    }
    CHECK(eglGetProcAddress("glTexSubImage3D") && eglGetProcAddress("glFenceSync"));
    CHECK(glGetStringi(GL_EXTENSIONS, (GLuint)extensions) == NULL && glGetError() == GL_INVALID_VALUE);

    transform_feedback();
    uniform_buffer_sampler();
    reversed_blit_orientation();
    draw();
    pixel_buffer_and_mapping();
    sync_objects();
    share_objects(display, config, surface, context, attributes);
    GLuint framebuffers[2];
    glGenFramebuffers(2, framebuffers);
    glBindFramebuffer(GL_READ_FRAMEBUFFER, framebuffers[0]);
    glBindFramebuffer(GL_DRAW_FRAMEBUFFER, framebuffers[1]);
    GLint pack_buffer = 0, row_length = 0, skip_rows = 0, skip_pixels = 0, read_fbo = 0, draw_fbo = 0;
    CHECK(eglSwapBuffers(display, surface));
    glGetIntegerv(GL_PIXEL_PACK_BUFFER_BINDING, &pack_buffer);
    glGetIntegerv(GL_PACK_ROW_LENGTH, &row_length);
    glGetIntegerv(GL_PACK_SKIP_ROWS, &skip_rows);
    glGetIntegerv(GL_PACK_SKIP_PIXELS, &skip_pixels);
    glGetIntegerv(GL_READ_FRAMEBUFFER_BINDING, &read_fbo);
    glGetIntegerv(GL_DRAW_FRAMEBUFFER_BINDING, &draw_fbo);
    CHECK(pack_buffer != 0 && row_length == 4 && skip_rows == 1 && skip_pixels == 1);
    CHECK(read_fbo == (GLint)framebuffers[0] && draw_fbo == (GLint)framebuffers[1]);
    CHECK(glGetError() == GL_NO_ERROR);
    if (surface_type == EGL_WINDOW_BIT)
        check_framebuffer();
    CHECK(eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT));
    CHECK(eglDestroyContext(display, context) && eglDestroySurface(display, surface) && eglTerminate(display));
#if defined(__aarch64__)
    puts("PASS: AArch64 high-address uniform arrays, full VBO offset, map output, sync token and timeout");
#endif
    puts("GLES 3.0 probe passed");
    return 0;
}
