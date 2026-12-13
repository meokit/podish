#pragma once
#include <stdbool.h>
#include <stdint.h>

// All times use the guest CLOCK_MONOTONIC domain. Keep the phase across
// irregular host callbacks instead of adding a period to every arrival.
struct vsync_cadence {
    int64_t period;
    int64_t last;
    int64_t next;
    int64_t deadline;
    bool fallback;
};

static inline void vsync_pause(struct vsync_cadence* c) {
    c->next = c->deadline = 0;
    c->fallback = false;
}

static inline int vsync_wait_ms(struct vsync_cadence* c, int64_t now) {
    if (!c->deadline)
        c->deadline = now + 2 * c->period;
    return c->deadline > now ? (int)((c->deadline - now + 999999) / 1000000) : 0;
}

static inline bool vsync_host_edge(struct vsync_cadence* c, int64_t now, int64_t timestamp) {
    if (timestamp <= c->last || timestamp > now || now - timestamp > 2 * c->period)
        return false;
    if (c->fallback) {
        // A resumed window can deliver its first edge just after a synthetic
        // one. Re-lock to the display even when that edge is too early to send.
        c->fallback = false;
        c->deadline = timestamp + 2 * c->period;
        c->next = c->last + c->period;
    }
    // Bound the early tolerance in real time. A quarter of a 15 Hz period
    // would otherwise accept a whole 60 Hz host tick too early.
    const int64_t tolerance = c->period / 4 < 4000000 ? c->period / 4 : 4000000;
    if (timestamp + tolerance < c->next)
        return false;
    if (!c->next || timestamp > c->next + c->period / 2)
        c->next = timestamp;
    c->next += c->period;
    c->last = timestamp;
    c->deadline = timestamp + 2 * c->period;
    return true;
}

// Hidden windows and background tabs may stop delivering display edges.
// Never replay missed periods when a sleeping guest begins running again.
static inline bool vsync_timeout(struct vsync_cadence* c, int64_t now) {
    if (!c->deadline || now < c->deadline)
        return false;
    c->last = c->deadline + (now - c->deadline) / c->period * c->period;
    c->deadline = c->last + c->period;
    c->fallback = true;
    return true;
}
