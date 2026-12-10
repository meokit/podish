// A diagnostic guest socket, not a resolver or product DNS implementation.
// Sends one ordinary A query for example.com to the configured public DNS IP.
#include <arpa/inet.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

static unsigned be16(const uint8_t* p) {
    return (unsigned)p[0] * 256 + p[1];
}
static int skip_name(const uint8_t* p, int n, int i) {
    while (i < n) {
        unsigned b = p[i++];
        if (!b)
            return i;
        if ((b & 0xc0) == 0xc0)
            return i < n ? i + 1 : -1;
        if (b > 63 || b > (unsigned)(n - i))
            return -1;
        i += b;
    }
    return -1;
}
int main(void) {
    setvbuf(stdout, NULL, _IONBF, 0);
    const uint8_t query[] = {0x50, 0x44, 1,   0,   0,   1, 0,   0,   0,   0, 0, 0, 7, 'e', 'x',
                             'a',  'm',  'p', 'l', 'e', 3, 'c', 'o', 'm', 0, 0, 1, 0, 1};
    int fd = socket(AF_INET, SOCK_DGRAM, 0);
    if (fd < 0) {
        perror("DNS_SOCKET");
        return 1;
    }
    struct sockaddr_in peer = {.sin_family = AF_INET, .sin_port = htons(53)};
    inet_pton(AF_INET, "8.8.8.8", &peer.sin_addr);
    struct timespec start, end;
    clock_gettime(CLOCK_MONOTONIC, &start);
    if (sendto(fd, query, sizeof query, 0, (void*)&peer, sizeof peer) != (ssize_t)sizeof query) {
        perror("DNS_SEND");
        close(fd);
        return 2;
    }
    struct pollfd pfd = {fd, POLLIN, 0};
    if (poll(&pfd, 1, 6000) != 1 || !(pfd.revents & POLLIN)) {
        puts("DNS_TIMEOUT from=8.8.8.8:53");
        close(fd);
        return 3;
    }
    uint8_t reply[2048];
    struct sockaddr_in src;
    socklen_t slen = sizeof src;
    int n = recvfrom(fd, reply, sizeof reply, 0, (void*)&src, &slen);
    clock_gettime(CLOCK_MONOTONIC, &end);
    close(fd);
    if (n < 12 || src.sin_addr.s_addr != peer.sin_addr.s_addr || src.sin_port != peer.sin_port ||
        be16(reply) != 0x5044 || !(reply[2] & 0x80) || (reply[3] & 15) != 0 || be16(reply + 4) != 1 ||
        !be16(reply + 6)) {
        puts("DNS_INVALID_RESPONSE");
        return 4;
    }
    // Verify the response includes the question and a valid IPv4 A answer.
    int i = skip_name(reply, n, 12);
    if (i < 0 || i + 4 > n)
        return 4;
    i += 4;
    for (unsigned a = 0; a < be16(reply + 6); a++) {
        i = skip_name(reply, n, i);
        if (i < 0 || i + 10 > n)
            return 4;
        unsigned type = be16(reply + i), cls = be16(reply + i + 2), len = be16(reply + i + 8);
        i += 10;
        if (len > (unsigned)(n - i))
            return 4;
        if (type == 1 && cls == 1 && len == 4) {
            char ip[INET_ADDRSTRLEN];
            inet_ntop(AF_INET, reply + i, ip, sizeof ip);
            double ms = (end.tv_sec - start.tv_sec) * 1000.0 + (end.tv_nsec - start.tv_nsec) / 1e6;
            printf("DNS_RESPONSE from=8.8.8.8:53 id=0x5044 rcode=0 answers=%u bytes=%d A=%s elapsedMs=%.3f\n",
                   be16(reply + 6), n, ip, ms);
            return 0;
        }
        i += len;
    }
    puts("DNS_NO_A_ANSWER");
    return 4;
}
