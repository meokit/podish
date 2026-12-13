#include "vsync.h"
#include "vsync_cadence.h"

#include <android/log.h>
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdlib.h>
#include <sys/eventfd.h>
#include <sys/system_properties.h>
#include <time.h>
#include <unistd.h>

// One primary display, like the stock ReDroid HWC. Keep the original callback
// object intact: HWC2On1Adapter uses its address to find the owning adapter.
static int ticks = -1, control;
static pthread_t thread;
static int64_t period;
static atomic_bool enabled, stopping;
static _Atomic(const hwc_procs_t*) callbacks;
static void (*stock_register)(hwc_composer_device_1_t*, const hwc_procs_t*);
static int (*stock_event)(hwc_composer_device_1_t*, int, int, int);

static int64_t now_ns(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return ts.tv_sec * 1000000000LL + ts.tv_nsec;
}

static void wake(void) {
    while (eventfd_write(control, 1) < 0 && errno == EINTR) {
    }
}

static void register_procs(hwc_composer_device_1_t* device, const hwc_procs_t* procs) {
    stock_register(device, procs);
    atomic_store(&callbacks, procs);
    wake();
}

static int event_control(hwc_composer_device_1_t* device, int display, int event, int value) {
    if (display != HWC_DISPLAY_PRIMARY || event != HWC_EVENT_VSYNC)
        return stock_event(device, display, event, value);
    if (value != 0 && value != 1)
        return -EINVAL;
    if (atomic_exchange(&enabled, value != 0) != (value != 0))
        wake();
    return 0;
}

static void* run(void* unused) {
    (void)unused;
    pthread_setname_np(pthread_self(), "PodishVSync");
    struct vsync_cadence cadence = {.period = period};
    bool logged = false;
    while (!atomic_load(&stopping)) {
        const hwc_procs_t* procs = atomic_load(&callbacks);
        bool active = atomic_load(&enabled) && procs && procs->vsync;
        int timeout = -1;
        if (active)
            timeout = vsync_wait_ms(&cadence, now_ns());
        else
            vsync_pause(&cadence);
        struct pollfd fds[] = {{control, POLLIN, 0}, {active ? ticks : -1, POLLIN, 0}};
        int result = poll(fds, 2, timeout);
        if (result < 0 && errno == EINTR)
            continue;
        if (result < 0 || (fds[1].revents & (POLLERR | POLLHUP | POLLNVAL)))
            break;
        if (fds[0].revents) {
            eventfd_t value;
            eventfd_read(control, &value);
            continue;
        }
        int64_t timestamp;
        if (fds[1].revents & POLLIN) {
            if (read(ticks, &timestamp, sizeof(timestamp)) != sizeof(timestamp))
                continue;
            if (!vsync_host_edge(&cadence, now_ns(), timestamp))
                continue;
            if (!logged) {
                __android_log_print(ANDROID_LOG_INFO, "PodishWaylandHwc", "Host vsync active, period %lld ns",
                                    (long long)period);
                logged = true;
            }
        } else if (!vsync_timeout(&cadence, now_ns())) {
            continue;
        }
        if (atomic_load(&enabled) && !atomic_load(&stopping))
            procs->vsync(procs, HWC_DISPLAY_PRIMARY, cadence.last);
    }
    return NULL;
}

void podish_vsync_start(hwc_composer_device_1_t* device) {
    if (!device->registerProcs || !device->eventControl)
        return;
    ticks = open("/dev/podish-vsync", O_RDONLY | O_NONBLOCK | O_CLOEXEC);
    if (ticks < 0)
        return; // Older runtime: leave ReDroid's software timer intact.
    control = eventfd(0, EFD_CLOEXEC | EFD_NONBLOCK);
    char fps[PROP_VALUE_MAX] = "";
    __system_property_get("ro.boot.redroid_fps", fps);
    int hz = atoi(fps);
    period = 1000000000LL / (hz > 0 && hz <= 240 ? hz : 60);
    atomic_store(&enabled, false);
    atomic_store(&stopping, false);
    atomic_store(&callbacks, NULL);
    if (control < 0 || pthread_create(&thread, NULL, run, NULL)) {
        if (control >= 0)
            close(control);
        close(ticks);
        ticks = -1;
        return;
    }
    stock_register = device->registerProcs;
    stock_event = device->eventControl;
    device->registerProcs = register_procs;
    device->eventControl = event_control;
}

void podish_vsync_stop(hwc_composer_device_1_t* device) {
    if (ticks < 0)
        return;
    atomic_store(&stopping, true);
    wake();
    pthread_join(thread, NULL);
    device->registerProcs = stock_register;
    device->eventControl = stock_event;
    close(control);
    close(ticks);
    ticks = -1;
}
