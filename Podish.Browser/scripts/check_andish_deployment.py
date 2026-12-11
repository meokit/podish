#!/usr/bin/env python3
"""HTTPS smoke check for an Android Pages deployment (no Tailscale credentials)."""
import argparse
import hashlib
import json
from pathlib import Path
import time
from urllib.request import Request, urlopen
from urllib.parse import urljoin, urlsplit


def response(url, *, method="GET", headers=None, max_bytes=25 * 1024 ** 2):
    with urlopen(Request(url, method=method, headers=headers or {}), timeout=30) as req:
        # Never download a complete gigabyte-scale object if a broken Range
        # route returns 200. Bound smoke-test memory and network use.
        return req.status, req.headers, req.read(max_bytes + 1)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def check(origin: str, expected_image: bytes):
    status, headers, page = response(origin + "/")
    require(status == 200, "Unexpected page status")
    require(headers.get("Cross-Origin-Opener-Policy") == "same-origin", "Missing COOP")
    require(headers.get("Cross-Origin-Embedder-Policy") == "require-corp", "Missing COEP")
    require(b'<meta name="podish-product" content="android">' in page, "Android entry marker absent")
    image_url = origin + "/android/image.json"
    status, _, image = response(image_url)
    require(status == 200 and image == expected_image, "Image differs from this release")
    manifest = json.loads(image)
    status, _, sidecar = response(origin + "/android/image-cache.json")
    cache = json.loads(sidecar)
    require(status == 200 and cache["image"]["sha256"] == hashlib.sha256(image).hexdigest(),
            "Image cache sidecar is not bound to this release")
    require(manifest["Architecture"] == "arm64", "Not an ARM64 Android image")
    require(len(manifest["Layers"]) == len(cache["layers"]) > 0, "Layer counts differ")
    for layer, entry in zip(manifest["Layers"], cache["layers"]):
        blob = layer["BlobPath"]
        require(entry["blob"]["path"] == blob, "Sidecar references different image blob")
        blob_url = urljoin(image_url, blob)
        require(blob_url.startswith(origin + "/android/blobs/"), "Unexpected blob URL")
        size = layer["Size"]
        status, headers, _ = response(blob_url, method="HEAD")
        require(status == 200 and int(headers.get("Content-Length", "-1")) == size, "R2 object size mismatch")
        # Check the exact bytes of the first cache block, not only the status.
        end = min(cache["blockSize"], size) - 1
        status, headers, body = response(blob_url, headers={"Range": f"bytes=0-{end}"}, max_bytes=end + 1)
        require(status == 206 and headers.get("Content-Range") == f"bytes 0-{end}/{size}", "Bad R2 range")
        require(len(body) == end + 1 and hashlib.sha256(body).hexdigest() == entry["blob"]["blocks"][0],
                "R2 first block checksum mismatch")
        index_url = urljoin(image_url, layer["IndexPath"])
        require(index_url.startswith(origin + "/android/indexes/"), "Unexpected index URL")
        status, _, index = response(index_url)
        require(status == 200 and hashlib.sha256(index).hexdigest() == entry["index"]["sha256"],
                "R2 index checksum mismatch")
    print(f"OK {origin}: Android entry, COOP/COEP, release manifest and R2 ranges")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("origin")
    parser.add_argument("--expected-image", required=True, type=Path)
    parser.add_argument("--wait-seconds", type=int, default=0)
    args = parser.parse_args()
    origin = args.origin.rstrip("/")
    url = urlsplit(origin)
    if (url.scheme != "https" or not url.netloc or url.username or url.password
            or url.path or url.query or url.fragment):
        parser.error("origin must be an HTTPS origin without path/query/fragment")
    expected = args.expected_image.read_bytes()
    deadline = time.monotonic() + args.wait_seconds
    while True:
        try:
            check(origin, expected)
            return
        except (OSError, ValueError, KeyError) as error:
            if time.monotonic() >= deadline:
                raise SystemExit(f"Deployment smoke failed: {error}") from error
            print(f"Waiting for deployment: {error}", flush=True)
            time.sleep(min(15, max(0, deadline - time.monotonic())))


if __name__ == "__main__":
    main()
