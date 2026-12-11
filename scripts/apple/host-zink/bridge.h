#pragma once

#include <stdbool.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define PODISH_ZINK_EXPORT __attribute__((visibility("default")))

/* Exclusive direct EGL lease. Returns initialized surfaceless EGLDisplay.
 * Host must destroy all EGL objects before releasing the lease. */
PODISH_ZINK_EXPORT void* podish_zink_initialize_direct(void* vk_get_instance_proc_addr);
PODISH_ZINK_EXPORT void podish_zink_shutdown_direct(void);
/* Host package revision for the ASTC PBO block-copy path, not a GPU feature. */
PODISH_ZINK_EXPORT uint32_t podish_zink_astc_pbo_block_copy_revision(void);

/* Trusted host backing import. Keep the lease and EGL display alive until
 * destroy; copies return zero only after real GPU completion. */
PODISH_ZINK_EXPORT uint64_t podish_zink_linear_alignment(void);
PODISH_ZINK_EXPORT uint32_t podish_zink_linear_android_format(void* config);
PODISH_ZINK_EXPORT void* podish_zink_import_draw_linear(void* pointer, uint64_t size);
PODISH_ZINK_EXPORT int podish_zink_destroy_draw_linear(void* imported);
PODISH_ZINK_EXPORT int podish_zink_copy_draw_linear(void* imported, uint32_t width, uint32_t height, uint32_t pitch,
                                                    uint32_t* format);

PODISH_ZINK_EXPORT uint32_t podish_zink_linear_read_formats(void);
PODISH_ZINK_EXPORT void* podish_zink_import_read_linear(void* pointer, uint64_t size);
PODISH_ZINK_EXPORT int podish_zink_copy_linear_to_texture(void* opaque, uint32_t texture, uint32_t width,
                                                          uint32_t height, uint32_t pitch, uint32_t format);

PODISH_ZINK_EXPORT int podish_zink_submit_linear_to_texture(void* opaque, uint32_t texture, uint32_t width,
                                                            uint32_t height, uint32_t pitch, uint32_t format);

PODISH_ZINK_EXPORT void* podish_zink_capture_write_texture(uint32_t texture, uint32_t width, uint32_t height);
PODISH_ZINK_EXPORT void podish_zink_destroy_write_texture(void* source);
PODISH_ZINK_EXPORT int podish_zink_copy_write_linear(void* import, void* source, uint32_t width, uint32_t height,
                                                     uint32_t pitch, uint32_t* format);

PODISH_ZINK_EXPORT int podish_zink_finish_read_linear(void);

/* Borrowed MTLTexture while the shared GL texture remains alive. */
PODISH_ZINK_EXPORT void* podish_zink_export_texture(uint32_t texture);

PODISH_ZINK_EXPORT int podish_zink_submit_draw_linear(void* imported, uint32_t width, uint32_t height, uint32_t pitch,
                                                      uint32_t* format);
PODISH_ZINK_EXPORT int podish_zink_submit_write_linear(void* imported, void* source, uint32_t width, uint32_t height,
                                                       uint32_t pitch, uint32_t* format);
PODISH_ZINK_EXPORT int podish_zink_wait_linear(void* imported);
PODISH_ZINK_EXPORT int podish_zink_poll_linear(void* imported);
PODISH_ZINK_EXPORT void* podish_zink_submit_fence(void);
PODISH_ZINK_EXPORT int podish_zink_wait_fence(void* opaque);
PODISH_ZINK_EXPORT int podish_zink_poll_fence(void* opaque);
#ifdef __cplusplus
}
#endif
