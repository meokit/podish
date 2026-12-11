#ifndef PODISH_ANDROID_WAYLAND_H
#define PODISH_ANDROID_WAYLAND_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

bool podish_wayland_ready(void);
bool podish_wayland_has_dmabuf(void);
bool podish_wayland_present_shm(int fd, uint32_t width, uint32_t height, uint32_t stride);
int podish_wayland_present_dmabuf(int fd, uint32_t width, uint32_t height, uint32_t stride, uint32_t offset,
                                  uint32_t format, int acquire_fence);
int podish_wayland_present_hwc_dmabuf(int fd, uint32_t width, uint32_t height, uint32_t stride, uint32_t offset,
                                      uint32_t format, int acquire_fence);
void podish_wayland_close(void);
#ifdef PODISH_VK_STOCK_PRESENT
bool podish_wayland_test_roundtrip(void);
#endif

#endif
