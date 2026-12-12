#pragma once

#include <errno.h>
#include <poll.h>
#include <stdbool.h>

/* Podish PGR1 PRIME reports loss through POLLERR. A pending fence can
 * legitimately produce no ready events, so it must not be treated as loss. */
static inline bool podish_pgr1_backing_lost(int fd) {
    if (fd < 0)
        return true;
    struct pollfd backing = {.fd = fd, .events = POLLIN | POLLOUT};
    int rc;
    do {
        rc = poll(&backing, 1, 0);
    } while (rc < 0 && errno == EINTR);
    return rc < 0 || (rc > 0 && (backing.revents & (POLLERR | POLLNVAL)));
}
