#!/usr/bin/env python3
"""HTTPS smoke check for an Android Pages deployment (no Tailscale credentials)."""
import argparse
from email.parser import BytesHeaderParser
import hashlib
import json
from pathlib import Path
import re
import subprocess
import tempfile
import time
from urllib.parse import urljoin, urlsplit
import zlib

from build_image_cache_manifest import BLOCK_SIZE


def response(url, *, method="GET", headers=None, max_bytes=25 * 1024 ** 2):
    # Use a standard curl HTTPS client, as used for production HTTP diagnostics.
    # Keep TLS verification enabled and never fetch a complete gigabyte-scale
    # object if a broken Range route returns 200.
    with tempfile.TemporaryDirectory() as temp:
        header_file = Path(temp) / "headers"
        body_file = Path(temp) / "body"
        command = ["curl", "--silent", "--show-error", "--connect-timeout", "15",
                   "--max-time", "45", "--dump-header", str(header_file),
                   "--output", str(body_file), "--write-out", "%{http_code}"]
        if method == "HEAD":
            command.append("--head")
        else:
            command += ["--max-filesize", str(max_bytes)]
        for key, value in (headers or {}).items():
            command += ["--header", f"{key}: {value}"]
        try:
            result = subprocess.run(command + [url], capture_output=True, text=True,
                                    timeout=50, check=False)
        except subprocess.TimeoutExpired as error:
            raise OSError(f"Request timed out: {url}") from error
        if result.returncode:
            raise OSError(f"curl {method} {url}: {result.stderr.strip()}")
        # CONNECT proxies and informational responses can emit more than one
        # header block. Parse the final HTTP response, not the proxy response.
        blocks = header_file.read_bytes().replace(b"\r\n", b"\n").split(b"\n\n")
        final = next((block for block in reversed(blocks) if block.startswith(b"HTTP/")), None)
        if final is None:
            raise ValueError(f"Missing HTTP response headers: {url}")
        info = BytesHeaderParser().parsebytes(final.partition(b"\n")[2])
        status = int(result.stdout.strip())
        if status >= 400:
            raise ValueError(f"HTTP {status}: {url}")
        if method == "HEAD":
            return status, info, b""
        with body_file.open("rb") as body:
            data = body.read(max_bytes + 1)
        require(len(data) <= max_bytes, f"Response exceeded byte limit: {url}")
        return status, info, data


def require(condition, message):
    if not condition:
        raise ValueError(message)


def check_pack(origin: str, blob: dict, blob_size: int) -> None:
    pack = blob["pack"]
    digest = pack["sha256"]
    path = f"packs/{digest}.gzpack"
    require(pack["encoding"] == "gzip" and re.fullmatch(r"[0-9a-f]{64}", digest)
            and pack["path"] == path, "Unexpected gzip pack descriptor")
    pack_size = pack["size"]
    chunks = pack["chunks"]
    require(len(chunks) == (blob_size + BLOCK_SIZE - 1) // BLOCK_SIZE, "Wrong gzip pack block count")
    offset = 0
    for chunk in chunks:
        require(chunk["offset"] == offset and 0 < chunk["length"] <= BLOCK_SIZE + 65536,
                "Invalid gzip pack chunk")
        offset += chunk["length"]
    require(offset == pack_size, "Wrong gzip pack size in sidecar")

    url = f"{origin}/android/{path}"
    status, headers, _ = response(url, method="HEAD")
    require(status == 200 and headers.get("Content-Length") == str(pack_size), "Wrong gzip pack object size")
    # Cover a nonzero offset and the final block length when the pack spans
    # multiple blocks, while keeping the smoke check independent of image size.
    for i in sorted({0, len(chunks) - 1}):
        start, length = chunks[i]["offset"], chunks[i]["length"]
        end = start + length - 1
        status, headers, encoded = response(url, headers={"Range": f"bytes={start}-{end}"}, max_bytes=length)
        require(status == 206 and headers.get("Content-Range") == f"bytes {start}-{end}/{pack_size}"
                and headers.get("Content-Encoding") is None and len(encoded) == length, "Bad gzip pack range")
        block_size = min(BLOCK_SIZE, blob_size - i * BLOCK_SIZE)
        decoder = zlib.decompressobj(wbits=31)
        try:
            raw = decoder.decompress(encoded, block_size + 1)
        except zlib.error as error:
            raise ValueError("Invalid gzip pack member") from error
        require(decoder.eof and not decoder.unused_data and len(raw) == block_size
                and hashlib.sha256(raw).hexdigest() == blob["blocks"][i], "Gzip pack block checksum mismatch")


def check_startup_snapshot(origin: str, expected_manifest: bytes, package: Path) -> None:
    status, _, served = response(origin + "/android/startup-snapshots.json")
    require(status == 200 and served == expected_manifest, "Startup manifest differs from this release")
    manifest = json.loads(expected_manifest)
    entries = manifest.get("snapshots")
    require(manifest.get("formatVersion") == 1 and isinstance(entries, list) and len(entries) == 1,
            "Invalid startup manifest")
    entry = entries[0]
    digest = entry.get("sha256")
    require(isinstance(digest, str) and re.fullmatch(r"[0-9a-f]{64}", digest),
            "Invalid startup snapshot digest")
    path = f"/android/snapshots/{digest}.podish-snapshot"
    require(entry.get("id") == digest and entry.get("url") == path, "Invalid startup snapshot identity")
    size = package.stat().st_size
    require(size > 0 and entry.get("byteLength") == size, "Startup snapshot local length mismatch")
    with package.open("rb") as stream:
        actual_digest = hashlib.file_digest(stream, "sha256").hexdigest()
    require(actual_digest == digest, "Startup snapshot local digest mismatch")
    url = origin + path
    status, headers, _ = response(url, method="HEAD")
    require(status == 200 and headers.get("Content-Length") == str(size)
            and headers.get("Content-Encoding") is None
            and "no-transform" in headers.get("Cache-Control", "").lower(),
            "Bad startup snapshot HEAD")
    chunk_size = min(BLOCK_SIZE, size)
    with package.open("rb") as stream:
        for start in sorted({0, size - chunk_size}):
            stream.seek(start)
            local = stream.read(chunk_size)
            end = start + chunk_size - 1
            status, headers, body = response(url, headers={"Range": f"bytes={start}-{end}"},
                                             max_bytes=chunk_size)
            require(status == 206 and headers.get("Content-Range") == f"bytes {start}-{end}/{size}"
                    and headers.get("Content-Length") == str(chunk_size)
                    and headers.get("Content-Encoding") is None
                    and "no-transform" in headers.get("Cache-Control", "").lower()
                    and len(body) == chunk_size
                    and hashlib.sha256(body).digest() == hashlib.sha256(local).digest(),
                    "Bad startup snapshot range or checksum")


def check(origin: str, expected_image: bytes, *, expected_cache: bytes | None = None,
          expected_startup: bytes | None = None, startup_package: Path | None = None):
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
    if expected_cache is not None:
        require(sidecar == expected_cache, "Image cache sidecar differs from this release")
    cache = json.loads(sidecar)
    require(status == 200 and cache["image"]["sha256"] == hashlib.sha256(image).hexdigest(),
            "Image cache sidecar is not bound to this release")
    require(manifest["Architecture"] == "arm64", "Not an ARM64 Android image")
    require(cache["blockSize"] == BLOCK_SIZE, "Unexpected cache block size")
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
        if "pack" in entry["blob"]:
            check_pack(origin, entry["blob"], size)
        index_url = urljoin(image_url, layer["IndexPath"])
        require(index_url.startswith(origin + "/android/indexes/"), "Unexpected index URL")
        status, _, index = response(index_url)
        require(status == 200 and hashlib.sha256(index).hexdigest() == entry["index"]["sha256"],
                "R2 index checksum mismatch")
    if expected_startup is not None:
        require(startup_package is not None, "Missing local startup package")
        check_startup_snapshot(origin, expected_startup, startup_package)
    print(f"OK {origin}: Android entry, COOP/COEP, release manifest and R2 ranges")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("origin")
    parser.add_argument("--expected-image", required=True, type=Path)
    parser.add_argument("--expected-cache", type=Path, help="Exact staged image-cache.json")
    parser.add_argument("--expected-startup", type=Path, help="Exact staged startup-snapshots.json")
    parser.add_argument("--startup-package", type=Path, help="Local package to verify startup object ranges")
    parser.add_argument("--wait-seconds", type=int, default=0)
    args = parser.parse_args()
    origin = args.origin.rstrip("/")
    url = urlsplit(origin)
    if (url.scheme != "https" or not url.netloc or url.username or url.password
            or url.path or url.query or url.fragment):
        parser.error("origin must be an HTTPS origin without path/query/fragment")
    if bool(args.expected_startup) != bool(args.startup_package):
        parser.error("--expected-startup and --startup-package must be supplied together")
    expected_startup = args.expected_startup.read_bytes() if args.expected_startup else None
    expected = args.expected_image.read_bytes()
    expected_cache = args.expected_cache.read_bytes() if args.expected_cache else None
    deadline = time.monotonic() + args.wait_seconds
    while True:
        try:
            check(origin, expected, expected_cache=expected_cache,
                  expected_startup=expected_startup, startup_package=args.startup_package)
            return
        except (OSError, ValueError, KeyError) as error:
            if time.monotonic() >= deadline:
                raise SystemExit(f"Deployment smoke failed: {error}") from error
            print(f"Waiting for deployment: {error}", flush=True)
            time.sleep(min(15, max(0, deadline - time.monotonic())))


if __name__ == "__main__":
    main()
