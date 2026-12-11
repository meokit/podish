// Small real AArch64 userspace probe; no external targets.
#include <arpa/inet.h>
#include <stdio.h>
#include <sys/socket.h>
#include <unistd.h>

#ifndef FIXTURE_PEER
#error "Compile only with the isolated fixture's peer IPv4"
#endif

int main(void) {
    setvbuf(stdout, 0, _IONBF, 0);
    int fd = socket(AF_INET, SOCK_DGRAM, 0);
    if (fd < 0)
        return 1;
    struct sockaddr_in peer = {.sin_family = AF_INET, .sin_port = htons(9000)};
    if (inet_pton(AF_INET, FIXTURE_PEER, &peer.sin_addr) != 1)
        return 2;
    puts("LIVE_GUEST_READY");
    for (;;) {
        char marker = 'p';
        sendto(fd, &marker, 1, 0, (void*)&peer, sizeof peer);
        puts("LIVE_GUEST_TICK");
        usleep(400000);
    }
}
