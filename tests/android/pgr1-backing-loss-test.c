#include <assert.h>
#include <errno.h>
#include <poll.h>

static int next_result, next_events, calls, interrupt_once;
static int test_poll(struct pollfd* fds, nfds_t count, int timeout) {
    assert(count == 1 && timeout == 0);
    assert(fds[0].events == (POLLIN | POLLOUT));
    ++calls;
    if (interrupt_once) {
        interrupt_once = 0;
        errno = EINTR;
        return -1;
    }
    fds[0].revents = next_events;
    return next_result;
}
#define poll test_poll
#include "../../android/hwc/pgr1_backing.h"

int main(void) {
    assert(podish_pgr1_backing_lost(-1));
    next_result = 0;
    next_events = 0;
    assert(!podish_pgr1_backing_lost(5)); /* Pending is not failure. */
    next_result = 1;
    next_events = POLLIN | POLLOUT;
    assert(!podish_pgr1_backing_lost(5));
    next_events = POLLERR;
    assert(podish_pgr1_backing_lost(5));
    next_events = POLLIN | POLLERR;
    assert(podish_pgr1_backing_lost(5));
    next_events = POLLNVAL;
    assert(podish_pgr1_backing_lost(5));
    interrupt_once = 1;
    calls = 0;
    next_events = POLLERR;
    assert(podish_pgr1_backing_lost(5) && calls == 2);
    next_result = -1;
    errno = EIO;
    assert(podish_pgr1_backing_lost(5));
    return 0;
}
