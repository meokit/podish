# Browser storage stress and profile (Alpine, 10c95cdc)

This is the Browser part of the storage stress pass, on the previously validated
immutable-image + independent-data-volume implementation. **Real Chromium
and the ARM64 WASM emulator; no Android boot, no FUSE claim.** The service
binds an ephemeral loopback origin and creates its own fresh Chromium storage
context (or explicitly owned profile directory). No production code, existing
device volume, shared test image or published binary is changed.

## Reproduce

Use a checksum-verified Alpine minirootfs, build the C guest probe and import
a fresh disposable prepared image (same process as
[the integrated proof](storage-alpine-integration.md)):

```sh
zig cc -target aarch64-linux-musl -static -O2 -Wall -Wextra -Werror \
  tests/storage/browser-storage-stress.c -o /tmp/browser-storage-probe
python3 tests/storage/prepare-alpine.py alpine-minirootfs-3.22.0-aarch64.tar.gz \
  /tmp/alpine-storage-stress.tar \
  --sha256 74eaa1f80aceb35a69f26a7772cd22848a51921323a32b2ae057b2a4c8188fd5 \
  --probe /tmp/browser-storage-probe
# In a new disposable directory; use the existing Podish native CLI
podish --root .fiberpod import /tmp/alpine-storage-stress.tar localhost/alpine-storage-stress:3.22.0
python3 /path/to/worktree/Podish.Browser/scripts/build_image_cache_manifest.py \
  .fiberpod/oci/images/localhost_alpine-storage-stress_3.22.0/image.json
```

The probe occupies `/bin/podish-storage-probe` in this dedicated image. Then in
the worktree:

```sh
python3 tests/storage/browser-storage-stress.py \
  --wwwroot /path/to/published/wwwroot --image /path/to/prepared/image-directory \
  --out /tmp/browser-stress-main --blocks 2048 --files 256 --updates 1024 \
  --cache-repeats 2 --cache-pressure --rtt-ms 30 --mib-sec 4
# Larger bounded case: 32 MiB sequential + 16 MiB random + 1024 small files.
python3 tests/storage/browser-storage-stress.py \
  --wwwroot /path/to/published/wwwroot --image /path/to/prepared/image-directory \
  --out /tmp/browser-stress-large --blocks 8192 --files 1024 --updates 4096 \
  --storage-only
# Repeat with a real on-disk browser profile and restart the entire browser
# after abrupt worker termination. Profile directory is inside --out.
python3 tests/storage/browser-storage-stress.py \
  --wwwroot /path/to/published/wwwroot --image /path/to/prepared/image-directory \
  --out /tmp/browser-stress-persistent --storage-only --persistent-profile
# Separate sampling run so profiler overhead does not contaminate timings.
python3 tests/storage/browser-storage-stress.py \
  --wwwroot /path/to/published/wwwroot --image /path/to/prepared/image-directory \
  --out /tmp/browser-stress-cpu --storage-only --cpu-profile
```

Requirements: Python Playwright, installed Chromium (`--chrome` executable
path), Zig with AArch64 musl cross support, prepared same-origin image and
published bundle. Each run requires a new output directory; per-case guest
deadline defaults to 180s. Parameters are bounded in the harness. Use
`--cache-only` to avoid persistent data tests. No heavyweight guest package
installation, network-dependent guest service or host user files.

### Measurement and validity

- The C guest writes every 4 KiB block with deterministic content, fsyncs,
  updates a deterministic pseudorandom block sequence, fsyncs again, dirties
  a byte every seventeenth block through MAP_SHARED, and msyncs. It creates
  small files, fsyncs their directory, rewrites 64 files with individual
  fsyncs, then renames and unlinks one quarter each and syncs the directory.
  After the guest prints a durable marker, the host **terminates the dedicated
  worker without requesting graceful guest shutdown**, then a new worker
  opens the same volume. Recovery compares every byte of the full sequential
  file, random reads, all still-live small files, and removed entries.
  Guest timings are CLOCK_MONOTONIC elapsed time, not guest CPU time.
- A separate quota volume is filled to 4 MiB, grown to 6 MiB, then mounted
  at 3 MiB quota. It must reject growth but preserve existing bytes, permit
  unlink and refill to the lower limit. Failed ENOSPC writes are expected,
  not ignored; worker exit status and file lengths are asserted.
- The HTTP server disables ordinary browser HTTP caching and counts actual
  written response-body bytes on immutable fixture requests. For cache trials
  only, the loopback server delays each fixture request by 30ms and limits
  the **aggregate** fixture body stream to 4 MiB/s (not an actual remote
  TCP RTT simulation). WASM/static frontend assets are not shaped.
  Each policy/repetition uses a separate fresh context; warm runs use the
  same context and a new page/worker. Cached and uncached guest file SHA256
  outputs agree. Preload is complete-image, not trace-driven warmup.
- For instrumentation, the harness serves a test-only wrapper on the
  existing published `podish-data-volume.mjs` module. It delegates to the
  exact baseline access imports and records actual SyncAccessHandle
  read/write/flush counts, returned bytes, sum/max duration and errno
  returns; a cumulative snapshot is emitted on flush and before close.
  The most recent flush snapshot survives a worker kill in the page log.
  No managed runtime or guest code is modified by the wrapper beyond
  running the test image. JS duration includes the host call but not
  managed COW processing and P/Invoke overhead. Instrumentation itself
  adds overhead; do not compare with uninstrumented numbers as if exact.
- Backing length is browser-visible `getFile().size` (high-water bytes),
  **not** actual physical allocated disk space or user quota. Guest data
  volume and immutable image cache lengths are reported separately. CDP
  CPU time is summed across currently visible browser processes and process
  RSS is an instantaneous host `ps` sum (shared pages can be double-counted);
  this is neither peak nor guest-only. Persistent profile API does not expose
  the browser-level session, so CPU/RSS are unavailable there, not zero.
- Optional `--cpu-profile` attaches CDP V8 Profiler only to the owned
  Podish worker, 1000 microsecond sampling, saves raw Chrome .cpuprofile.
  This is sampled host worker time, not fully symbolized managed code.

## Actual results

Host: macOS ARM64, Apple M5 Max; Google Chrome 158.0.8127.108 headless.
Baseline publish `/private/tmp/podish-storage-parallel.NabtsW/browser-delivery/wwwroot`
(`10c95cdc` code, unchanged WASM, tested build had R2R disabled).
`dotnet.native.a03ca5290z.wasm` SHA256
`3a78881b84cbbb5330bd7aacad7eab324937bc7759cbf9ea1599d46f9241eb17`.
Prepared Alpine TAR 9,932,800 bytes, SHA256
`3b5e8137a505568fe3393faee3a54e2d654bc652a65791abe968e6905a2bb4d9`.
All runs are small bounded diagnostic samples, not Android performance or a
controlled standalone machine benchmark (other implementation jobs may run).

### Volume pressure + restart recovery

All tiers passed the actual abrupt-worker/full-byte verification.

| Workload | Initial write/crash wall ms | Reopen/verify wall ms | 64 individual fsyncs (guest elapsed ms) | Backing length at crash bytes |
|---|---:|---:|---:|---:|
| 2 MiB / 1 MiB random / 64 files (smoke) | 2444 | 988 | 1415 | 3,168,658 |
| 8 MiB / 4 MiB random / 256 files | 7170 | 1833 | 5053 | 12,644,754 |
| 32 MiB / 16 MiB random / 1024 files | 28124 | 5858 | 20279 | 50,540,946 |
| 8 MiB / 256 files, on-disk Chromium profile, actual browser close/relaunch | 7265 | 1398 | 5390 | 12,644,754 |

The persistent-profile case terminates the worker after its durable marker,
closes Chromium, restarts using the same private profile and loopback origin,
and rechecks all content. TAR requests on browser restart were zero; the
sidecar was revalidated. This is process lifecycle/recovery evidence, not an
OS power-failure guarantee. The other cases use ephemeral isolated browser
contexts, which can have different storage backing and timing behavior.

Guest phase timing (ms; main / large ephemeral runs):

| Phase | 8 MiB / 256 files | 32 MiB / 1024 files |
|---|---:|---:|
| Sequential write | 252 | 1018 |
| Sequential fsync | 313 | 1249 |
| Random write | 106 | 429 |
| Random fsync | 171 | 709 |
| mmap dirty + msync | 161 | 620 |
| Small-file create + directory fsync | 302 | 2511 |
| Rewrite + fsync each of 64 files | 5053 | 20279 |
| Rename/unlink + namespace fsync | 93 | 373 |
| Sequential verification | 603 | 2746 |
| Random verification | 302 | 1414 |
| Small-file verification | 84 | 390 |

Actual OPFS counters (the final snapshot per worker, before close/kill):

| Case | OPFS write bytes / call count | Write call sum ms | Flush calls / sum ms | Reopen read bytes / call count | Read call sum ms |
|---|---:|---:|---:|---:|---:|
| 8 MiB / 256 files | 19,113,058 / 3970 | 479 | 215 / 0.355 | 26,785,810 / 6531 | 458 |
| 32 MiB / 1024 files | 75,500,386 / 15037 | 1810 | 215 / 0.620 | 107,141,266 / 26115 | 2261 |
| 8 MiB / on-disk profile | 19,113,058 / 3970 | 31.4 | 215 / 197.7 | 26,785,810 / 6531 | 8.2 |

The ephemeral contexts have near-zero measured flush call latency. Do not
use that as a disk performance claim. The on-disk profile shows the expected
nonzero ~0.92ms mean flush cost, still small relative to total per-file fsync
elapsed time. Guest logical writes are ~13.25 MiB (main), ~52.25 MiB (large),
plus a small mapped dirty byte count; backing writes are ~1.38× those totals.
The read probe requests 12.75 MiB / 51 MiB (sequential + random + live small
files); actual backing reads are about 2×. These are application-to-storage
byte ratios, **not** a hardware flash write-amplification measurement.

Host process CPU sum at workload completion (from CDP) was ~8.64s for main
write / 2.65s for recover; ~31.04s / 7.11s for large. Host instantaneous RSS
sum was ~988/970 MiB and ~1114/1060 MiB respectively (includes Chrome
processes and shared mappings). WASM heap in the large profile snapshot
was 512 MiB. It is not a direct measurement of guest resident pages.

**Quota:** real 4→6→3 MiB logical quota cases all passed, with backing lengths
4,235,461 → 6,355,141 → 9,475,270 bytes. The smaller logical quota does not
truncate data automatically. After removal and refill, this implementation
does not shrink its physical backing high-water mark. This confirms the
need for eventual physical capacity accounting/reclamation, not fake statfs
capacity.

### Actual host worker sampling

Separate 8 MiB profile recovers normally after the sampled run. Raw
`stress-crash.cpuprofile` contains 5,097 V8 samples over ~7.50s.
The most prominent *leaf* frame is stripped `wasm-function[1312]` in
`dotnet.native.a03ca5290z.wasm` (~6.10s weighted sample time, ~81%);
the OPFS JS transfer closure accounts for ~0.53s. Other frames are mostly
stripped WASM frame names. This proves where coarse host sampling spends its
time, but the published WASM lacks useful symbolization for mapping that
function index to a managed method. Do not claim a specific CPU function
from the index alone. The workload used a profiling baseline build, not a
final tuned/R2R performance result.

### Immutable image cache under bandwidth/latency

Two repeats, actual Alpine command reading and hashing three files.
Wall time from page creation/navigation to guest exit; HTTP no-store.
Cache budget default 2048 MiB unless specified.

| Policy | Cold wall ms (rep1 / rep2) | Warm wall ms (rep1 / rep2) | Cold TAR requests / bytes | Warm TAR requests / bytes | Retained OPFS cache bytes |
|---|---:|---:|---:|---:|---:|
| off | 5572 / 5574 | 5788 / 5652 | 45 / 8,593,408 | 45 / 8,593,408 | 0 |
| demand | 2672 / 2811 | 1232 / 1384 | 4 / 3,641,344 | 0 / 0 | 3,832,103 |
| full preload | 3754 / 3894 | 1248 / 1371 | 10 / 9,932,800 | 0 / 0 | 10,123,559 |

Demand cold transfer avoids repeated ranges; preload pays for bytes not
required by this workload. Both warm cached modes still fetch the 1,196-byte
cache sidecar once; image metadata and indexes come from verified cache.
The warm data is correct but this does not mean offline startup is supported.
Compared with off at this network shape, the warm cache improves end-to-end
wall time by ~4.4×. No Android speedup claim.

Separate 2 MiB image-cache pressure trial: actual demand cold/warm 4726/4683ms,
10 TAR requests and 9,932,800 bytes each, with exactly 2,097,152 cache
bytes resident at both exits. Useful data is being evicted and downloaded
again; small budget thrashes on this workload. Full preload with the same
budget correctly failed with "preload would exceed image cache budget" before
any TAR payload request, rather than claiming success.

## Next optimization/profile decisions

1. Highest-value storage optimization: incremental metadata/checkpoint
   serialization with dirty inode/page index tracking and an efficient
   allocator; 64 per-file fsyncs cost 1.41s → 5.05s → 20.28s as volume size
   increases by 4× each tier, despite the number of fsyncs staying fixed.
   Need verify crash-safe incremental metadata and real statfs integration.
2. The roughly 2× backing reads on recovery require a more granular page
   cache / backend-read profile and possibly batching/coalescing. Check
   counters first, do not change guest semantics based on timing only.
3. Physical compaction/reclaim and browser origin quota coordination remain
   necessary. Logical quota resize is not physical allocation/eviction.
4. Cache demand vs preload should be workload-aware. With ordinary cache
   budget the warm read path still consumes repeated verified blocks:
   about 46 MB cacheBytes versus ~3.8 MB unique entries for this guest.
   Explore session-local verified immutable block memory cache with a
   strict RAM budget, keeping integrity verification and device isolation.
5. Symbolized WASM/managed sampling, actual R2R build benchmarks, multiple
   persistent profiles/browser versions, sustained origin storage pressure
   and real OS crash/fault injection are still required before product claims.

## Artifacts

All real raw data is outside git in
`/private/tmp/podish-browser-profile.GNzkA9/`. Each run contains results.json
with host/page/OPFS/network counters, per-phase guest console logs, per-case
HTTP request logs, per-flush OPFS snapshot JSON, and the generated test-only
profiled module; the CPU run also includes .cpuprofile. The root contains the
verified prepared test store and C probe binary.

- `smoke/`, `main/`, `large/`: correctness pressure tiers
- `persistent-profile/`: actual browser restart and owned Chromium profile
- `cache-baseline/`: two-repeat off/demand/preload table
- `cache-pressure/`: 2 MiB demand and preload refusal
- `cpu-profile/`: actual raw CDP CPU sample
- `final-harness/`: final checked-in harness smoke + cache matrix including
  guest checksum equality and zero warm payload/metadata/index assertions,
  2 MiB pressure and preload refusal; every case PASS
