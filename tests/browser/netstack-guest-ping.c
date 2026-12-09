// A minimal real AArch64 guest socket test, not a substitute for Android ping.
#include <arpa/inet.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <unistd.h>
int main(void) {
    setvbuf(stdout, 0, _IONBF, 0);
    int fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_ICMP);
    if (fd < 0) {
        perror("ping socket");
        return 1;
    }
    struct sockaddr_in peer = {.sin_family = AF_INET};
    inet_pton(AF_INET, "10.88.0.1", &peer.sin_addr);
    puts("TUNNEL_PROBE_SHELL_READY");
    for (int i = 1; i <= 3; i++) {
        uint8_t request[] = {8, 0, 0, 0, 0, 0, 0, (uint8_t)i, 'p', 'o', 'd', 'i', 's', 'h'};
        if (sendto(fd, request, sizeof request, 0, (void*)&peer, sizeof peer) != sizeof request) {
            perror("ping sendto");
            return 2;
        }
        struct pollfd pfd = {fd, POLLIN, 0};
        if (poll(&pfd, 1, 5000) != 1) {
            puts("ping timeout");
            return 3;
        }
        uint8_t reply[128];
        struct sockaddr_in from;
        socklen_t len = sizeof from;
        int n = recvfrom(fd, reply, sizeof reply, 0, (void*)&from, &len);
        if (n != sizeof request || reply[0] || reply[7] != i || memcmp(reply + 8, request + 8, sizeof request - 8) ||
            from.sin_addr.s_addr != peer.sin_addr.s_addr) {
            puts("invalid echo reply");
            return 4;
        }
        printf("TUNNEL_PROBE_PING_REPLY seq=%d bytes=%d\n", i, n);
    }
    puts("TUNNEL_PROBE_PING_EXIT=0");
    puts("TUNNEL_PROBE_WAITING_FOR_HOST");
    char buf[16];
    read(0, buf, sizeof buf);
    puts("TUNNEL_PROBE_SHELL_RESUMED");
    close(fd);
    return 0;
}
