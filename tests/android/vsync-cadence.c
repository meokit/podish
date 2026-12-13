// cc -std=c11 -Wall -Wextra -Werror tests/android/vsync-cadence.c -o /tmp/vsync-cadence
#include "../../android/hwc/vsync_cadence.h"
#include <assert.h>

static void check_rate(int source, int limit) {
    struct vsync_cadence c = {.period = 1000000000 / limit};
    int count = 0;
    for (int i = 0; i < source * 10; ++i) {
        int64_t edge = 1000000000LL + i * 1000000000LL / source + (i % 2) * 300000;
        if (vsync_host_edge(&c, edge + 500000, edge))
            ++count;
    }
    assert(count == 10 * limit);
}

int main(void) {
    for (int fps = 15; fps <= 60; fps *= 2) {
        check_rate(60, fps);
        check_rate(90, fps);
        check_rate(120, fps);
        check_rate(144, fps);
    }
    const int64_t p = 16666666;
    struct vsync_cadence c = {.period = p};
    assert(vsync_wait_ms(&c, 0) == 34);
    assert(!vsync_timeout(&c, p));
    assert(vsync_host_edge(&c, p, p));
    assert(!vsync_host_edge(&c, p, p));
    assert(!vsync_host_edge(&c, p, 2 * p));
    assert(!vsync_host_edge(&c, 20 * p, 2 * p));
    assert(vsync_timeout(&c, 20 * p + 1));
    assert(c.last == 20 * p);
    assert(!vsync_timeout(&c, 20 * p + 2));
    assert(!vsync_host_edge(&c, 20 * p + 3, 20 * p + 3));
    assert(!vsync_timeout(&c, 21 * p));
    assert(vsync_host_edge(&c, 21 * p + 3, 21 * p + 3));
    vsync_pause(&c);
    assert(!vsync_timeout(&c, 50 * p));
    assert(vsync_host_edge(&c, 50 * p, 50 * p));
}
