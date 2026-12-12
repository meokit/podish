# Optional gzip pack experiment

`build_image_cache_manifest.py --gzip-pack image.json` writes one immutable,
content-hash-named `packs/<sha256>.gzpack` per blob before publishing the v1
sidecar. Each `blob.pack.chunks` entry is the offset and length of an independent
gzip member for the corresponding original 1 MiB block. The original blob
size and block hashes remain authoritative. The sidecar and pack must be
published together, with the pack available before the sidecar. Old clients may
ignore the optional field. The pack is an opaque object, served without HTTP
`Content-Encoding`, with correct single-range 206 responses; configure its
immutable route and upload it before enabling the client. Failure or missing
`DecompressionStream` may fall back to the verified uncompressed blob. Cache
verified *uncompressed* blocks under the existing content keys.

The `fetchGzipPackBlock` transport verifies exact 206 and
`Content-Range`, rejects HTTP content encoding, bounds both compressed and
decompressed bytes, and verifies the original block hash. PreparedImageCache
calls it for valid optional packs and members smaller than the raw block.
Deployments must include `packs/`, and validate actual
CDN responses; Cloudflare documents that automatic content encoding can change
range behavior: https://developers.cloudflare.com/cache/reference/range-requests/.

## Local measurements

2026-12-12, local Python 3.12.7, gzip level 6, 1 MiB independent frames;
one run each. Packing time includes file reads, compression, SHA-256 and pack
write; unpack time reads the pack into memory first, then decompresses and
hashes all frames. This is not a browser or network benchmark.

| Input | Raw bytes | Packed bytes | Pack seconds | Unpack + hash seconds |
| --- | ---: | ---: | ---: | ---: |
| Alpine image TAR, 12 blocks | 11,540,480 | 4,660,630 | 0.2666 | 0.0290 |
| Repeated `key=value` text, 8 blocks | 8,388,608 | 16,648 | 0.0308 | 0.0055 |
| Random data, 8 blocks | 8,388,608 | 8,391,312 | 0.1262 | 0.0043 |

Alpine input was the local `alpine-image` blob
`c66646158c8ffe189659a4b3bfbaefa7d15c0d3ceae24906a069a2b9989149e9.tar`;
results were verified by hashing the full decompressed stream. These figures
show possible bandwidth savings and incompressible overhead, not a startup
speedup. Measure browser decompression CPU, cold and warm cache, 100 ms RTT,
bandwidth, transferred bytes, demand latency and actual startup before adoption.

## Local HTTP transfer comparison

The reproducible Node script `Podish.Browser/frontend/test/image-cache-compression-bench.mjs`
reads the first eight 1 MiB blocks of a supplied TAR, generates independent
gzip frames, then fetches and verifies each block sequentially using a local HTTP
server. It adds 100 ms response delay per request and paces payload at 8 MiB/s
per response. This is application-level delay, **not** a measured 100 ms TCP
RTT; it excludes TLS, the browser, OPFS, guest execution, image metadata,
prefetch and concurrency. CPU is total Node process user + system time for
both the server and client, including verification; compression preparation
is outside the timed interval. Payload bytes exclude HTTP headers.

One run on the first 8 MiB of the local Alpine GCC layer
`fd56a3d57002ce65dd6659a65655e281f839f18e41d4df0ed84f2e6e9b7bb784.tar`:

| Transport | Logical bytes | Payload bytes | Elapsed s | Logical MiB/s | Payload MiB/s | Process CPU s |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Raw range | 8,388,608 | 8,388,608 | 1.771 | 4.52 | 4.52 | 0.074 |
| Gzip pack | 8,388,608 | 3,911,741 | 1.300 | 6.15 | 2.87 | 0.070 |

The selected blocks and scheduling do not represent a guest working set;
these numbers demonstrate the transport tradeoff only. Repeat in a browser
with independently measured RTT and bandwidth before interpreting startup gains.
