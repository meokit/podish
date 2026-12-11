#ifndef PODISH_ANDROID_EGL_WINDOW_H
#define PODISH_ANDROID_EGL_WINDOW_H

#include <stdbool.h>
#include <stdint.h>

struct pg_android_window;
struct pg_android_window* pg_android_window_open(void* native, int* width, int* height, int linear_format,
                                                 bool native_fence);
void pg_android_window_close(struct pg_android_window* window);
int pg_android_window_acquire(struct pg_android_window* window, uint32_t surface, int* width, int* height);
int pg_android_window_enqueue(struct pg_android_window* window, uint32_t surface);
int pg_android_window_swap_interval(struct pg_android_window* window, int interval);
int pg_android_image_fd(const void* native);
int pg_android_import_linear_image(const void* native);

#endif
