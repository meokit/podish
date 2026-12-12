set -eu
find /usr/include -type f | sort | head -n 200 >/tmp/browser-io-header-paths
test "$(wc -l </tmp/browser-io-header-paths)" -eq 200
while IFS= read -r path; do
    /bin/busybox sha256sum "$path"
done </tmp/browser-io-header-paths
