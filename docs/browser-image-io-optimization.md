# Browser immutable-image I/O optimization

## Scope and baseline

The Linux/Android Browser image path already has most of the properties of a
remote read-only filesystem: an eagerly loaded and merged OCI layer index,
128 KiB aligned managed read-ahead windows (64-window LRU), and optional
1 MiB content-addressed TAR blocks verified against `image-cache.json` and
persisted in OPFS. Network operations are driven by the page's HTTP RPC
service; neither the guest CPU nor the writable SilkFS volume needs a new
protocol. In particular, do not turn each guest `stat` or `open` into an
HTTP request.

The baseline real i386 Alpine GCC workload needs 75 distinct 1 MiB blocks
but issues 690 block reads in the page cache. In one cold baseline run it
read 644,875,174 bytes from OPFS in addition to 78,643,200 payload network
bytes; the warm run read 725,545,038 bytes from OPFS. Repeated verification,
OPFS metadata/file reads, and serial network misses are separate problems.
The old complete-image preload is not a good default for a 283 MiB TAR
working set of only 75 MiB.

## Related systems and design choices

- [CernVM-FS internals](https://cvmfs.readthedocs.io/en/latest/cpt-details/)
  separates read-only content-addressed objects, catalogs, HTTP delivery and
  local caches. Keep the prepared image index and immutable data identities.
- [NFS lookup caching](https://man7.org/linux/man-pages/man5/nfs.5.html)
  amortizes path metadata round trips at the cost of revalidation. The
  immutable merged index already avoids those lookups; parallelize the
  finite index loads instead.
- [eStargz optimization and prefetch](https://github.com/containerd/stargz-snapshotter/blob/main/docs/ctr-remote.md)
  uses observed workload access to optimize lazy image loading. Record
  first-use block order and replay a small look-ahead window, rather than
  preloading an entire image or predicting only adjacent physical blocks.
- [SquashFS](https://docs.kernel.org/filesystems/squashfs.html) and
  [seekable Zstandard format](https://github.com/facebook/zstd/tree/dev/contrib/seekable_format)
  illustrate indexed independently decompressible regions. An optional
  gzip pack is compatible with native browser decompression, existing TAR
  offsets and existing verified cache identity. There is no need to replace
  tarfs with an entirely different filesystem.
- [EBS I/O characteristics](https://docs.aws.amazon.com/ebs/latest/userguide/ebs-io-characteristics.html)
  relates operation size, latency, throughput and queue depth. A queue of
  three 1 MiB reads is enough to overlap several 100 ms waits at 8 MiB/s;
  unnecessarily increasing queue depth competes with foreground reads.
- [Cloudflare Range behavior](https://developers.cloudflare.com/cache/reference/range-requests/)
  is sensitive to HTTP content transformation. The compressed pack is an
  opaque byte-addressed object, not `Content-Encoding: gzip` over the TAR.

## Implemented policy

The same worker RPC interface and 1 MiB raw block digests are retained.
Older sidecars and missing sidecars still work.

| URL option | Behavior |
| --- | --- |
| `imageCache=off` | Original range path, no prepared-image cache |
| `imageIo=baseline` | Original serial OPFS lookup/verification strategy, without a workload profile; raw transport can be selected independently |
| `imageIo=parallel` (default) | Memory LRU, bounded ahead-of-demand index reads, and parallel blocks within the requested byte range |
| `imageCacheRamMiB=0..1024` | Session payload-byte budget, default 128 MiB; separate from persistent cache quota |
| `imageCacheTrace=1` | Bounded first-use trace (up to 2,048 distinct block addresses), opt-in local diagnostics |
| `imageCacheProfile=gcc-full` | Opt-in named block profile bound to the sidecar, not a default boot workload |
| `imageCacheCompression=off` | Force original raw TAR transport even with a packed sidecar |

The in-memory tier only retains bytes whose length and SHA-256 have already
been checked (including OPFS hits). It is a byte-budgeted LRU, not a count
budget; no mutable guest data lives here. Stream delivery copies the chunk
so consumers cannot mutate/detach retained verified bytes. Reloading a page
or worker creates a new tier and revalidates the persistent objects. The
budget counts retained payloads only; in-flight downloads, index parsing,
SAB transfers, and Wasm guest memory are additional. Full predownload still
requires actual persistence and a final storage check, never a RAM-only hit.

In parallel mode, verified TAR blocks that fit the RAM budget can reach the
reader while OPFS writes finish. At most eight deferred blocks (8 MiB) per
session may remain referenced beyond LRU eviction. Further reads wait for
their own writes when this queue fills. Preload and later misses for the same
hash and size wait for any pending publication and revalidate the stored
file. Closing the tab early can leave these optional writes incomplete.
`pendingWrites` counts outstanding deferred publications. `storedBytes`
advances only after a successful publication or verification under the lock.

One exclusive Web Lock covers up to eight queued publications. The writer
reuses a conservative free-space estimate only within that lock. It checks
the directory again before eviction and after a lock handoff. Each write
applies its own protected hashes. A failed write invalidates the estimate.

Demand never waits for a speculative queue slot. Overlap joins the existing
per-content in-flight promise; idle speculative slots are limited to three.
Indexes and explicit multi-block reads can be collected in advance without
guessing unrelated files. The adjacent-block heuristic and the memory-only
ablation mode were removed after the experiments; the serial baseline remains
for regression comparisons (select raw transport separately when needed).

For a learned workload, capture first-demand order and bind each requested
block to (store-relative TAR path, block index, raw SHA-256). The profile
contains at most 128 identities; the scheduler starts at most eight ahead
and extends that horizon only when the guest actually demands a profiled
block. If it jumps far ahead, the scheduler skips the obsolete predictions.
Only three speculative operations can be active, and abort/error handling
does not permanently poison a failed read. Learning is offline: profile
selection is explicit, there is no automatic cross-user trace upload or
unbounded predownload. Stale/hash-mismatched profiles are rejected.

The optional [gzip pack](browser-io-gzip-pack-experiment.md) contains
independent gzip members for raw blocks and a bounded offset/length table in
the existing v1 sidecar. If a member is smaller than the raw block, fetch its
exact range, decompress through the browser, bound the decoded length and
verify against the original raw block hash. Cache the original bytes under
the original key. Missing/malformed/failed packs fall back to raw, and a
failed pack is disabled for this session's blob. Clients lacking
`DecompressionStream` still use raw. Keep the original TAR and publish the
pack before the sidecar. The Andish deploy workflow now generates and
publishes packs for supporting Browser releases and verifies their Range
responses and decoded hashes. The benchmark results below apply to Linux
guests over the local shaped connection.

The page cache stats distinguish `networkBytes` (verified logical raw
metadata and block bytes) from `wireBlockBytes` (completed raw/packed block
response bodies, excluding metadata and failed fallback attempts).
`cacheBytes` counts successful OPFS lookups, not all internal OPFS
directory scans, publication checks or physical disk bytes.
`memoryBytes` counts the lengths of reused verified objects, whereas
`demandBytes` counts the actual block slices delivered to RPC consumers.
`prefetchDemandHits` indicates demand encountered an in-flight or retained
prefetched identity; it is not a measurement of saved requests or time.

## Actual guest experiments

See [workload methodology and raw result locations](browser-image-io-workloads.md).
These are real i386 Alpine guest runs in Chromium on macOS arm64, with
the source page modules under test and a published Wasm runtime. The main
repeated matrix used an existing archived runtime; a fresh current-worktree
i386 runtime independently confirms the main result below.
The principal comparison uses fixed frontend snapshots, a common immutable
fixture, the same compiler command, fresh browser contexts for cold and
new pages/workers in the same contexts for warm. Network shaping is a fixed
**100 ms application-level delay before each fixture HTTP response**, optionally
with a shared aggregate 8 MiB/s body limiter. It is not packet-level RTT,
TLS, CDN or Internet measurement. Timing is host wall time from navigation to
guest exit including CPU execution, metadata and cache processing. HTTP
payload counters exclude response headers; warm times include a sidecar
revalidation. Do not calculate percentiles from these small sample sizes.

The workload invokes GCC, compiles a C source, executes the result and hashes
the compiler. Exit status, checksum and raw block verification must succeed.
At 100 ms + shared 8 MiB/s:

| Policy | Cold ms (repeats) | Warm ms (repeats) | Cold payload requests | Cold payload bytes |
| --- | ---: | ---: | ---: | ---: |
| Raw baseline | 24,103 / 25,659 | 2,470 / 2,353 | 75 | 78,643,200 |
| Raw rolling GCC profile | 10,569 / 10,604 | 1,752 / 1,719 | 75 | 78,643,200 |
| Pack baseline | 16,648 | 2,385 | 75 | 30,523,794 |
| Pack rolling GCC profile | 6,272 / 6,588 | 1,751 / 1,799 | 75 | 30,523,794 |

All shaped samples above were serialized; warm payload requests were zero,
and compiler checksums agreed. With matching profile and pack, the median
of two samples is 6.43 s vs 24.88 s (3.87× faster), and body bytes drop
61.2%. Rolling alone is 2.35× faster without any payload savings. The
single pack-only sample is directional, not a statistical estimate.
The full layer set retains raw TARs (283.3 MiB) plus about 104.35 MiB of
compressed packs; extra hosting/storage is a tradeoff.

**Current-worktree runtime confirmation.** A fresh Release i386 publish
with the pinned shared toolchain
(`shared_toolchain.py --root ~/.podish/toolchain/browser-shared --jobs 8
publish --guest-arch i386 --out /tmp/browser-io-current-publish`)
passed the shared-memory audit (37/37 framework WASM modules) and the release
export audit. The first attempt hit a stale Vite hashed asset path from an
earlier build; retrying against the regenerated assets succeeded. Serving
the final page source against the new runtime and repeating the 100 ms +
8 MiB/s GCC comparison once:

| Policy | Cold ms | Warm ms | Cold payload bytes / requests |
| --- | ---: | ---: | ---: |
| Raw baseline | 25,003 | 2,402 | 78,643,200 / 75 |
| Pack rolling | 6,382 | 2,053 | 30,523,794 / 75 |

Both compiled and executed successfully with the same compiler checksum
as all prior trials, and zero warm payload requests. The packed 1,024-config
fixture was also rerun on this runtime with the harness's independent
`--expected-checksums-file` check (5,602 / 932 ms, all hashes verified).
Logs: `/tmp/browser-io-current-{baseline8m,packrolling8m,layout-expected}`.

**Final-policy regression.** After removing the adaptive and memory-only
policy branches and the inline converter, the same shaped GCC workload was
run again on the current i386 runtime using the cleaned-up page source.
The raw serial baseline was 25,010 / 2,690 ms (cold/warm), and the default
parallel policy with the matching profile and gzip pack was 6,467 / 1,927 ms.
The counts remained 75 raw versus 75 packed requests, with 78,643,200 versus
30,523,794 payload bytes cold and zero warm payload requests. The guest
compiler checksum matched. The first launch attempt encountered a local
HTTP connection reset while loading the page modules; a fresh rerun
completed all four guest cases.

With unlimited body bandwidth and 100 ms/request, one-sample GCC results:

| Policy (raw) | Cold ms | Warm ms | Cold payload MiB |
| --- | ---: | ---: | ---: |
| Baseline | 11,402 | 2,518 | 75 |
| Memory only | 11,498 | 1,731 | 75 |
| Parallel | 10,538 | 1,803 | 75 |
| Adaptive next block | 11,407 | 1,703 | 83 |
| Initial 32-block prefetch prototype | 9,969 | 1,749 | 75 |
| Rolling profile (75 observed blocks) | 8,815 | 1,771 | 75 |

The two profile prototype samples overlapped another experiment, so the
serialized shaped comparison is stronger evidence. Parallel's cold OPFS
payload reads decrease from 615 MiB to 16 MiB; warm from ~692 MiB to 93 MiB,
with 602 memory hits and a 32 MiB payload high-water mark. Adaptive predicted
eight unnecessary 1 MiB transfers without improving the cold sample, so
its switch and implementation were deleted. The memory-only ablation is
also retired: the effective RAM tier remains part of the default parallel
policy. Those rows are historical measurements, not available policies.
A matched known profile hides RTT even for scattered GCC
reads that adjacency prediction misses.

Other real workloads at 100 ms/request, unlimited bandwidth:

| Workload | Policy | Cold / warm ms | Cold payload requests / bytes |
| --- | --- | ---: | ---: |
| 87 actual /etc config files | off | 7,134 / 7,401 | 53 / 8,912,896 |
| 87 actual /etc config files | raw demand | 3,142 / 1,234 | 13 / 13,631,488 |
| 87 actual /etc config files | pack parallel | 2,819 / 1,136 | 13 / 6,235,606 |
| same configs (wrong GCC profile) | pack rolling | 2,439 / 1,150 | 27 / 11,704,194 |
| Python startup/imports | off | 16,917 / 16,949 | 136 / 23,199,744 |
| Python startup/imports | raw demand | 5,507 / 2,148 | 29 / 30,408,704 |
| Python startup/imports | pack parallel | 5,832 / 2,017 | 29 / 11,280,886 |
| 200 actual /usr/include headers | pack parallel | 3,505 / 1,735 | 13 / 5,989,507 |

These are exploratory single samples and some early raw tests used
earlier source snapshots. The correct conclusion for a wrong profile is
**+5,468,588 body bytes and +14 requests**, not a noisy startup-time win.
Compression saves bytes even when bandwidth is unlimited, but does not
eliminate dependent request latency, and may add decompression CPU.
Keep profile selection opt-in. The headers are a small-file workload, not
configuration files. All successful runs checked guest exit and checksums.

## Tarfs/layout experiments

[Small-file index inlining](browser-tarfs-inline-experiment.md) was tested,
not blindly enabled. 256-byte inlining of 214 real files added 35,918 index
bytes, with the same 53 raw ranges or 13 verified blocks for the 87-file
config workload; GCC's verified block count remained 75. Existing neighboring
blocks already contained the targeted data. The experimental converter and
its tests were removed from the final change; only the negative result and
evidence remain. Existing native and Browser inline-data semantics are
unchanged.

To isolate the *physical placement* effect rather than just inline size,
`tests/storage/prepare-browser-io-layout.py` creates two disposable Alpine
stores with an additional 69,509,120-byte TAR layer each. Each has exactly
the same 1,024 small configuration files (deterministic text), 64 unused
1 MiB ballast files, directory structure, modes, lengths and file content.
The packed layout places all configs consecutively; the scattered layout
interleaves one ballast file after every 16 configs. Index order is the same,
but distinct TAR hashes and correct data offsets bind each physical layout.
Only the config files are read.

Two serial cold/warm repetitions of the real guest, parallel policy,
raw transport, 100 ms/request and shared 8 MiB/s:

| Layout | Cold ms | Warm ms | All cold TAR requests / bytes | Overlay cold requests / bytes |
| --- | ---: | ---: | ---: | ---: |
| Scattered | 24,671 / 24,289 | 1,072 / 1,085 | 78 / 81,788,928 | 66 / 69,206,016 |
| Packed | 5,768 / 5,804 | 972 / 971 | 15 / 15,728,640 | 3 / 3,145,728 |

All 8 runs returned all 1,024 SHA-256 values matching the independent
fixture generator's expected values. Warm TAR requests were zero. The
packed design reduces this overlay's cold transfers by 95.5% and the
median end-to-end cold time by 4.23×. This is a **controlled synthetic
layout sensitivity test**, not a claim that repacking a real Alpine or
Android image yields that gain. It demonstrates why spatial grouping of
known startup/small-file sets is more valuable than indiscriminate inline
data. For real images, collect file-level working set order across several
programs, preserve symlinks/hard links/xattrs/whiteouts, and rebuild an
immutable layer and its complete index/manifest hashes. The fixture tool
does not implement a production OCI repacker.

Reproduce with the same base image and runtime:

```sh
python3 tests/storage/prepare-browser-io-layout.py "$IMAGE" /tmp/io-layout-fixtures
for layout in scattered packed; do
  python3 tests/storage/browser-storage-stress.py \
    --wwwroot "$WWWROOT" --image "/tmp/io-layout-fixtures/$layout" \
    --out "/tmp/io-layout-$layout" --cache-only --cache-modes on \
    --cache-repeats 2 --rtt-ms 100 --mib-sec 8 --timeout-sec 240 \
    --cache-script-file tests/storage/browser-io-layout-configs.sh \
    --min-checksums 1024 \
    --expected-checksums-file /tmp/io-layout-fixtures/expected-config-sha256.txt \
    --image-query 'imageIo=parallel&imageCacheTrace=1'
done
```

## Block granularity / extent tradeoffs

`tests/storage/browser-io-range-model.py` replays real uncached HTTP
range logs in recorded completion order against an unlimited persistent
immutable cache and byte-budgeted RAM LRU. It omits CPU, in-flight overlap,
headers, content dedup across different offsets and actual HTTP behavior.
It is a **model**, not additional guest elapsed-time samples. In the 100 ms
+ 8 MiB/s serial-network model:

| Block KiB | GCC misses / MiB | 87 configs misses / MiB | Python misses / MiB |
| ---: | ---: | ---: | ---: |
| 128 | 349 / 43.625 | 38 / 4.75 | 89 / 11.125 |
| 256 | 202 / 50.5 | 26 / 6.5 | 60 / 15 |
| 512 | 124 / 62 | 18 / 9 | 40 / 20 |
| 1,024 | 75 / 75 | 13 / 13 | 29 / 29 |
| 2,048 | 43 / 86 | 9 / 18 | 20 / 40 |
| 4,096 | 27 / 108 | 7 / 28 | 13 / 52 |

GCC's modeled serial network minimum is at 2 MiB (15.05 s vs 16.875 s
for 1 MiB). Configs have a tie at 512 KiB and 1 MiB (2.925 s), Python
prefers 512 KiB by only 25 ms. Thus retain the compatible 1 MiB granularity
for now rather than increasing transfer amplification globally.
The same model gives GCC repeat OPFS-read payload 615 / 180 / 92 / 16 MiB
for 0 / 8 / 16 / 32 MiB RAM at 1 MiB blocks. These benchmarks used a 32 MiB tier. Android startup profiling later selected a 128 MiB default.

The actual guest budget sensitivity (separate serial invocations, raw
parallel, unlimited bandwidth, 100 ms/request, one cold/warm pair each)
agrees with the replay: all three cold cases fetch exactly 75 MiB via
75 requests; all warm cases fetch zero payload from the network.

| RAM budget | Cold / warm ms | Cold / warm OPFS-read MiB |
| ---: | ---: | ---: |
| 8 MiB | 10,771 / 1,965 | 180 / 256.93 |
| 16 MiB | 10,589 / 1,852 | 92 / 168.93 |
| 32 MiB | 10,436 / 1,734 | 16 / 92.93 |

The byte effect is exact for these runs; elapsed times are directional
single samples, not precision latency measurements.

Perfect offline grouping of adjacent known blocks into at most four-block
extents would need only 25 requests for GCC, 6 for configs, 16 for Python
at 1 MiB granularity. This is not a schedulable online lower-latency result:
it assumes future knowledge and ignoring demand order. A useful subsequent
CDN experiment is coalescing adjacent *already-known missing* raw or pack
frames with verification per decoded block, preserving warm-cache
behavior and bounded foreground delay. Do not fetch intervening large gaps
merely to reduce request counts.

## Reproduction

Prepare an isolated Alpine GCC/Python image using
`Podish.Browser/build-rootfs.sh` (the package versions will vary; the measured
fixture hash is in the workload document). Publish a compatible Browser
runtime using [the shared toolchain](browser-shared-toolchain.md). Set
`WWWROOT` and `IMAGE` to the published runtime and prepared store. The
benchmark harness serves page source code from this checkout by default,
not the bundle's older Vite JS.

```sh
# Use new output directories; no persistent user profile is touched.
bench() {
  python3 tests/storage/browser-storage-stress.py \
    --wwwroot "$WWWROOT" --image "$1" --out "$2" \
    --cache-only --cache-modes on --cache-repeats 2 \
    --rtt-ms 100 --mib-sec 8 --timeout-sec 240 \
    --cache-script-file tests/storage/browser-io-gcc.sh --image-query "$3"
}
bench "$IMAGE" /tmp/io-raw-baseline 'imageIo=baseline&imageCacheTrace=1&imageCacheCompression=off'

# Work in a copy; publish immutable content before manifest, never replace a
# live content-addressed path. Capture the training trace before evaluation.
cp -R "$IMAGE" /tmp/io-pack-image
python3 Podish.Browser/scripts/add_image_prefetch_profile.py \
  /tmp/io-pack-image/image-cache.json /tmp/io-raw-baseline/results.json gcc-full
bench /tmp/io-pack-image /tmp/io-raw-profile \
  'imageIo=parallel&imageCacheProfile=gcc-full&imageCacheCompression=off'

# Regenerate optional pack descriptors, then reinstall the trace profile.
python3 Podish.Browser/scripts/build_image_cache_manifest.py \
  /tmp/io-pack-image/image.json --gzip-pack
python3 Podish.Browser/scripts/add_image_prefetch_profile.py \
  /tmp/io-pack-image/image-cache.json /tmp/io-raw-baseline/results.json gcc-full
bench /tmp/io-pack-image /tmp/io-pack-baseline 'imageIo=baseline'
bench /tmp/io-pack-image /tmp/io-pack-profile \
  'imageIo=parallel&imageCacheProfile=gcc-full'

# Transport-independent correctness tests.
cd Podish.Browser/frontend
node --test test/image-cache*.test.mjs
cd ../..
python3 -m unittest discover -s Podish.Browser/scripts -p 'test_*image*.py'
node --test Podish.Browser/cloudflare-pages/test/android-image.test.mjs
```

To model alternate block sizes, use HTTP logs from uncached
`--cache-modes off` runs:

```sh
python3 tests/storage/browser-io-range-model.py "$IMAGE/image-cache.json" \
    /tmp/io-off/cache-1-off-cold-http.json > /tmp/io-range-model.json
```

All measured page-side algorithms ran in real Chromium and read actual guest
data. The repeated archived-runtime comparison is corroborated by the fresh
i386-runtime smoke above. Full frontend build and lint pass; all 62 frontend
Node tests pass, as do the four Python generator tests and seven Pages route
tests. The existing real-browser OPFS regression passes reload, overlap,
malformed range, corruption recovery, deduplication, full predownload,
warm/EOF and quota isolation. A production release still needs dual/ARM64
qualification, browser variants/low-memory devices, large multi-layer
Android images, network faults, actual shared CDN behavior, and quota
pressure, plus longer repeated samples. No Cloudflare objects, production
image, existing device volume or user browser profile were changed.

Compact machine-readable evidence, the exact GCC first-use training trace
for the measured fixture and the replay matrix are in
[`browser-io-evidence/`](browser-io-evidence/). Full HTTP and guest logs
remain in the per-run `/tmp/browser-io-*` output directories on the
measurement machine.
