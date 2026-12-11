set -eu
find /opt/podish-io-configs -type f -name '*.conf' | sort >/tmp/browser-io-layout-paths
test "$(wc -l </tmp/browser-io-layout-paths)" -eq 1024
xargs /bin/busybox sha256sum </tmp/browser-io-layout-paths
