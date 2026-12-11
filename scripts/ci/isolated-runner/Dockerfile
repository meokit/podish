# Launcher for a dedicated KVM guest, NOT the Android build runner itself.
# BASE_IMAGE is an operator-verified Ubuntu Base rootfs imported locally.
ARG BASE_IMAGE=andish-ubuntu-base:24.04.5
FROM ${BASE_IMAGE}
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install --no-install-recommends -y \
      qemu-system-x86 qemu-utils iptables iproute2 util-linux ca-certificates \
    && rm -rf /var/lib/apt/lists/*
COPY vm-entrypoint.sh /usr/local/bin/andish-vm
RUN chmod 0755 /usr/local/bin/andish-vm
ENTRYPOINT ["/usr/local/bin/andish-vm"]
