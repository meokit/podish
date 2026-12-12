set -eu
gcc --version >/dev/null
printf 'int main(void) { return 0; }\n' >/tmp/browser-io.c
gcc -O0 /tmp/browser-io.c -o /tmp/browser-io
/tmp/browser-io
/bin/busybox sha256sum /usr/bin/gcc
