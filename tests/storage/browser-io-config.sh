set -eu
find /etc -type f | sort >/tmp/browser-io-config-paths
test -s /tmp/browser-io-config-paths
while IFS= read -r path; do
    /bin/busybox sha256sum "$path"
done </tmp/browser-io-config-paths
