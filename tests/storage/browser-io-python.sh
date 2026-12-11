set -eu
/usr/bin/python3 -c 'import encodings, json, pathlib, re; print("python startup OK")'
/bin/busybox sha256sum /usr/bin/python3
