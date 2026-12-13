# Browser AArch64 grouped JIT and shared host control

The grouped Wasm JIT succeeds the single-block synchronous JIT described
in [Android boot profiling](browser-android-boot-profile.md). It is the
Android default in both AArch64-only and dual Browser builds. All Browser
guests use the synchronous RunSlice scheduler.

## Motivation and architecture

The production-image diagnostic on 2026-12-11 (64 MiB/address-space and
384 MiB global decoded cache) showed the 1024-slot JIT table monopolized by
one address space even after other Android processes became hot. For
example, at T+40s Zygote and SurfaceFlinger had no JIT entries and
thousands of denied installations. The decoded-cache byte budget is a
different resource from this Wasm function table.

[v86's JIT](https://github.com/copy/v86/blob/master/src/rust/jit.rs) groups
multiple entry blocks into one page-based module, has a 900-entry table
(including a reserved index), and clears the cache when no slots remain.
Its [JS bridge](https://github.com/copy/v86/blob/master/src/cpu.js)
instantiates asynchronously. The initial Podish experiment uses:

| policy | value |
| --- | --- |
| maximum live/reserved modules per owner Worker | 1024 |
| maximum decoded blocks per module | 32, same virtual and backing page |
| hot threshold | 512 block entries |
| outstanding compilation receipts | 4 |
| replacement policy | global full-table clear, including pending modules |

The measurements below predate the [SMP and CLOCK changes](browser-smp.md).
The current batch table evicts one cold module under pressure. An entry
hit gives the entire module a second chance. Pending jobs are skipped.
Parallel guest lanes use separate tables for standalone modules.

Each batch reserves a contiguous range of 32 function-table entries.
The Android default of 4,096 modules therefore reserves 131,072 entries
in the owner Worker, including unused space in short batches. Parallel
lanes use the same `WasmJitBatchSlots` value for their separate
single-block tables, with 4,096 entries per lane on Android. The
[capacity sweep](browser-dispatch-study.md#browser-smp-lane-capacity)
compares this setting with the former fixed 1,024 entries.

After validating a compilation ticket the owner supplies the first table
index as the immutable `batchBase` import. An active element segment
installs the block functions in member order during instantiation.
Function 0 is the first block. A guest branch can enter any member
directly, and intra-module tail calls use the same zero-based ordinals.
The profiler subtracts the member ordinal from its entry to recover the
module base. Only historical ordinal-dispatch builds should use
`summarize-browser-cpu-profile.py --grouped-jit`.

Native ownership remains authoritative. Invalidation of any member
retires the group and restores valid siblings to interpreted entries.
Arena destruction cancels its tickets before the block backing is released.
Cancelled compiling sources remain allocated until their terminal
receipt; a late Module cannot publish into a reused slot.

### Direct-entry Settings scroll check

Two Chrome 158 runs per layout used the same managed and ANGLE binaries
on top of `35c0d78d`, with two vCPUs, WebGPU and the Android 8k linked
cache. Run `tests/browser/smp/android_boot.py SITE IMAGE OUT --settings
--cpu-profile scroll --trace-stalls`. Each session measured eight drags
after two warmups, then six more with V8 sampling.

| Layout | Scroll FPS by session | Intervals over 50 ms | Sampled main vCPU ms/frame | First frame (s) | Desktop (s) |
| --- | --- | --- | --- | --- | --- |
| Ordinal dispatch | 25.04, 29.72 | 28, 18 | 23.99, 22.22 | 74.85, 69.42 | 141.03, 119.30 |
| Direct entries | 28.80, 31.08 | 19, 17 | 22.04, 21.71 | 71.35, 81.52 | 135.63, 128.30 |

Counting the dispatcher as JIT work, sampled main vCPU JIT time fell
from 8.25 to 7.82 ms per submission across the two sessions. The
second pair improved scroll FPS by 4.6%. Boot times varied and some
boots overlapped other builds. These runs establish no startup win.
Separately, increasing the parallel lanes to 4,096 slots yielded
24.33 FPS in one run, so the lane capacity remains unchanged.

## Shared linear-memory control ABI

The Worker ready handshake publishes a byte-offset descriptor into the
native statically allocated region of CoreCLR's shared WebAssembly memory.
The five aligned little-endian 32-bit atomic words are:

| index | owner/protocol |
| --- | --- |
| 0 | IRQ sequence; increment then notify |
| 1 | coalesced IRQ bits, masked compare/exchange take |
| 2 | JIT ready sequence (compiler posted result) |
| 3 | JIT received sequence (owner JS received result) |
| 4 | independent compiler active |

The first two words preserve the existing IRQ ABI. JS page, nested GPU
and compiler Workers use the descriptor instead of assuming offset zero.
A fixed native offset in the original shared-memory prefix remains valid
after memory growth; job buffers in newly grown pages use the current
backing view. Scheduler poll, signal and wait use native atomics;
`emscripten_atomic_wait_u32` and `emscripten_atomic_notify` compile to
`memory.atomic.wait32` and `memory.atomic.notify`. Scheduler idle waits use the
remaining RunSlice budget and the next guest timer deadline. The native
wait helpers recheck pending bits after at most 100 ms. GPU and OPFS
mailboxes also recheck their completion word on a bounded wait if a
notification fails to wake the owner. The bootstrap
and test hosts retain their original JS IRQ interface.

Owner C++ moves its generated byte vector into an outstanding-ticket
allocation and sends the shared backing plus its bounded offset/length
to the compiler Worker. There is no payload copy during postMessage.
The compiler compiles the shared view (one local copy only if an engine
rejects a shared BufferSource), returns a structured-cloned
`WebAssembly.Module`, and atomically signals the shared control region
**after** posting the receipt. Only the guest owner can instantiate and
install the function-table entries. Native polling avoids JS calls until
the received sequence changes. This is the same pin/receipt lifetime
pattern as existing resident GPU input/output leases. The terminal, log,
frame state, HTTP request descriptors and tunnel rings occupy bounded
regions of the same backing. Tailnet control and DERP allocate their
regions when opened. HTTP publishes a pinned Wasm destination for each
read. The page writes the received or verified cache view there in one
turn and publishes completion before the owner releases the pin.
Persistent Android file payloads use that Wasm backing directly in the
OPFS worker, with a 16-byte completion mailbox per open volume.

## Synchronous RunSlice scheduling

The owning JavaScript Worker calls the synchronous `RunSchedulerSlice`
export with an 8 ms budget. On an ordinary yield, the Worker uses
`scheduler.yield()` or a `MessageChannel` turn to service its queue.
A queued compiler result can end a slice early. The Worker then waits
for the receipt before reentering the scheduler and installing the module.
The guest loop uses one timestamp per iteration for its deadline and timer
wheel, and reads the clock again before a blocking idle wait to cap it.
The budget is checked at scheduler boundaries, so a single guest step or
synchronous host operation can finish after the deadline.

The scheduler restores the container's captured ExecutionContext on each
entry. The managed session awaits the driver once for the whole run. At
each yield the managed call returns and the guest state stays on the
scheduler. The [JSPI research notes](scheduler-jspi-feasibility.md) retain
the prior stack-suspension design and measurements.

The independent shared-driver browser fixture blocked the owner
event loop, grew shared memory, compiled bytes in the new page, received
a JIT IRQ before any JS callback ran in the owner, then yielded and
received the Module (returned 42). It verifies ready-versus-received
ordering and the shared-memory offset contract.

## Reproducibility

```
python3 Podish.Browser/scripts/shared_toolchain.py --root "$HOME/.podish/toolchain/browser-shared" \
  --jobs 8 publish --guest-arch aarch64 --boot-profile --hot-profile \
  --out /tmp/andish-run-slice-profile
```

Use the same formal Android image and local HTTP range server for comparisons.
Run one benchmark browser at a time. The following measurements use the
historical builds named in each section.

Evidence from the development run is under the ignored
`artifacts/android-browser-profile/` directory (raw result JSON and
boot-observation logs). No production site is changed by these local tests.

## Formal-image results and tuning

All three diagnostic runs used the same Android image, the same pinned
shared CoreCLR runtime/toolchain, Chrome 158 on the Apple M5 Max host,
and the same 64/384 MiB decoded-cache budget. The two grouped variants
use the independent compiler Worker and exclusive JSPI owner. Reported
first frame is a Wayland delivery milestone, not proof of a visible
Launcher. The init action is observed directly in guest kmsg, not a
separate getprop measurement.

| metric | legacy 1024 single-block | initial 1024 grouped, threshold 512 | tuned 4096 grouped, threshold 2048 + direct links |
| --- | ---: | ---: | ---: |
| first Wayland frame | 173.571 s | 185.038 s | 149.817 s |
| init action on sys.boot_completed=1 | 196.806 s | 215.075 s | 174.172 s |
| renderer peak RSS, sampled through ~301 s | 3741 MiB | 3634 MiB | 3766 MiB |
| live JIT arenas around T+20 s | 1 | 16 | 42 |
| modules published by T+20 s | n/a | 4110 | 2342 |
| full JIT clears through T+240 s | n/a | 52 | 4 |

The initial grouping alone did not speed boot; repeatedly clearing the
small table and compiling cold neighboring blocks was expensive. The
tuned policy expands the **global Worker module cap** to 4096
(`WasmJitBatchSlots`, default 1024 when not specified), raises the
per-block heat threshold to 2048, selects only already entered neighbors,
and reuses the checked fixed-link branch dispatch path on generated
taken direct branches instead of always leaving for outer dispatch.
The module pool's configured capacity is fixed at its first allocation
for the lifetime of the device's Worker; the 4096 module count is not a
decoded-cache byte budget. The 32-block group cap and four pending jobs
remain. This is a combined tuning experiment, not an isolated causal
comparison of each individual knob.

In the first measured interval ending around T+40 s, servicemanager
retired 308.3M guest instructions per accounted guest slice-second,
versus 235.8M in the legacy baseline (~31% improvement). The next
several intervals were consistent, and that thread's JIT-entry share
was about 83%. Thread counters are cumulative; compute deltas between
successive samples before dividing by the interval's slice time.
Other application threads do not uniformly speed up, and these
workload samples are not a user-interaction latency benchmark.

The tuned run observed the Launcher wallpaper and search widget in
`canvas-0301.png` (legacy visual evidence at `canvas-0325.png`).
T+271 still showed a gray transition frame, so there is no exact
Launcher-arrival timestamp. At T+300 the tuned table held 2451 modules
and 64,422 live grouped blocks across 22 arenas, with 31,243 lifetime
module publications, six capacity clears, zero compile failures.
The observer explicitly requested stop after the observation window;
its temporary guest's exit status is not an unexpected boot crash.

The native host IRQ protocol works independently of the scheduler driver.
Object disassembly confirmed actual
`memory.atomic.wait32`, `memory.atomic.notify`, and native atomic
load/CAS/OR/add instructions in the host-control functions.

## Owner Worker CPU profile without per-instruction hot counters

A separate local build kept boot reporting and grouped JSPI JIT, but
disabled `PODISH_AARCH64_HOT_PROFILE`. The observer collected four 20 s
CDP CPU profiles from the guest owner Worker, plus short macOS native
samples. The analysis weights samples by their actual V8 `timeDeltas`
and resolves native Wasm function indices against the matching build's
symbol map. It does not measure the other Worker isolates, browser
page/driver work or background V8 optimization threads.

| owner Wall time category | T+15–35 s | T+70–90 s | T+160–180 s | T+245–265 s |
| --- | ---: | ---: | ---: | ---: |
| threaded AArch64 interpreter | 37.3% | 34.8% | 37.8% | 38.2% |
| generated guest JIT | 21.6% | 18.0% | 22.0% | 21.6% |
| atomic IRQ wait | 14.5% | 22.0% | 0.0% | 0.0% |
| native branch/link | 5.3% | 3.3% | 3.4% | 3.2% |
| managed R2R (unattributed methods) | 5.2% | 5.6% | 10.3% | 10.4% |
| outer CPU dispatch | 3.9% | 3.1% | 8.5% | 9.5% |
| JS | 3.3% | 3.6% | 3.8% | 4.3% |
| decoder/cache | 1.0% | 1.8% | 1.6% | 1.5% |
| native CPU/MMU | 2.4% | 1.7% | 3.6% | 3.2% |
| CLR GC | 2.0% | 2.8% | 4.6% | 2.9% |

Removing idle/wait samples, the interpreter consumes about 38–45% of
owner work, and generated guest JIT 22–25%. A threaded handler already
inlines its operation logic; its self time is **not** entirely dispatch
overhead. Nor is generated JIT self time the latency of compiling or
publishing a module. The independently compiled Wasm bodies and stripped
R2R methods require additional attribution. The no-hot-counter run
observed the first Wayland frame at 143.910 s and the init
`sys.boot_completed=1` action at 167.134 s; do not attribute its difference
from the counter-enabled run solely to an optimization.

Reproduce the attribution with:

```sh
python3 tests/android/summarize-browser-cpu-profile.py \
  --grouped-jit --symbols artifacts/android-browser-profile/jspi-no-hot-native.symbols \
  artifacts/android-browser-profile/no-hot-cpu-profile/owner-*.cpuprofile
```


## IRQ wait attribution

The separate boot-profile-only wait experiment records the wall time of
`waitForInterrupt` calls by caller and returned interrupt mask; it does
not include earlier polling. The native timed wait returns zero on its
deadline (`0x0`), HTTP RPC is `0x40`, and JIT module ready is `0x4000`.
A returned flag identifies what ended a wait, not necessarily the full
dependency chain or the exclusive cause of the time before that wake.

| interval | scheduler-idle HTTP wake | scheduler-idle deadline | scheduler-idle JIT ready |
| --- | ---: | ---: | ---: |
| 0–20 s | 2278 / 2283.7 ms | 129 / 1907.8 ms | 12 / 2.0 ms |
| 20–40 s | 2327 / 1930.7 ms | 356 / 1202.8 ms | 8 / 5.4 ms |
| 40–60 s | 2888 / 2675.9 ms | 778 / 2786.1 ms | 15 / 1.4 ms |
| 60–80 s | 2140 / 1903.8 ms | 729 / 2526.2 ms | 8 / 1.5 ms |
| 80–100 s | 3020 / 2367.2 ms | 498 / 1721.0 ms | 8 / 5.7 ms |
| total | 12653 / 11161.3 ms | 2490 / 10143.9 ms | 51 / 16.0 ms |

The separate synchronous HTTP-RPC wait caller contributed 96 waits and
78.0 ms. The maximum deadline-ended wait was 819.1 ms in the first
interval; subsequent waiting was mostly short, with maxima below 5 ms.
The observed scheduler idle time in this run was 21.620 s in the first
100 s, of which 21.321 s was measured at the wait primitive. The separate
full no-hot-counter run had 22.743 s scheduler idle through T+120 s, only
60 ms during T+120–180 s, and about 2 ms during T+180–280 s. The
100-second experiment deliberately stopped before the first frame.

Artifacts: `wait-observation.log` and `wait-observation/final.png`.


## Parallel investigation: next independent experiments

### Image IO and shared host driver

The tuned full session issued 31,223 OPFS hits and 927 misses, with
30.48 GiB of block bytes retrieved and verified at the persistent cache
and only 925.9 MiB of network bytes. The no-hot session was similar
(31,431 hits, 927 misses, 30.69 GiB OPFS, 925.92 MiB network). This is
logical reading/verification volume, not a measurement of physical disk
traffic. `PreparedImageCache.lookup` deduplicates in-flight work but
`OpfsImageStore.get` re-reads and hashes the full 1 MiB validated block on
every subsequent hit. The managed HTTP layer has a 64-window cache with
128 KiB minimum alignment and length-sensitive keys, so overlapping
windows need not hit the same entry. Cold OPFS writes also enumerate
existing files under the Web Lock before writing; with 927 sequential
unique insertions into an empty store (no evictions), the enumeration
would make about 429,201 existing-file visits. This latter number is a
complexity estimate, not yet a measured count.

1. Measure and compare a session-local verified 64/128/256 MiB byte-capped
   LRU, keeping all network and first persistent-read SHA-256 checks,
   correct descriptor identities, immutable bytes, disposal, and durable
   preload acknowledgements. Explicitly distinguish RAM and OPFS hit
   bytes and record read/hash/put times; avoid preloading polluting the
   LRU.
2. Count cold write enumeration and experiment with batched/locked
   capacity accounting and a bounded background persistence queue.
   Preserve cross-tab quota/eviction semantics and required preload
   persistence.
3. Compare a bounded-range open+first-chunk RPC with the current two
   stage handshake, remove redundant read kicks, and measure pending
   retry/fanout before changing the broadcast HTTP waiter wake to
   per-request completion. Compare fixed aligned 128/512/1024 KiB
   managed windows under a byte budget and deduplicate concurrent reads.
4. Only then use direct shared-memory destinations for the payload if
   the copy cost justifies it. Require the request generation, pinned
   buffer lease until terminal acknowledgement, release/acquire
   publication, memory-growth view refresh, and non-reentry. Keep
   other runnable guest tasks running during guest async IO.

### Interpreter/dispatch and helper codegen

Excluding wait samples, integer logic accounts for
24.0/24.7/17.2/18.8% of owner work across the four profile windows,
load/store logic 10.7/10.9/11.6/11.7%, and outer `aarch64::Run`
4.54/4.00/8.44/9.40%. Immediate load/store is consistently the largest
instruction-family cost. The exact native Wasm disassembly shows that
the generic immediate-offset scalar LDR64 and LDR32 handlers are 185
bytes each. LDR64 has 99 static Wasm instructions and no ordinary call
or linear-stack frame, ending in `return_call_indirect`. Its tail
dispatch instruction sequence is only a small part of the complete
handler. Do not infer a dispatch-only cost from its profile samples.

One concrete codegen defect is the 64-bit LSLV
`IntegerLogic<DataTwoSource,64,8>` handler: 491-byte body, 221 static
instructions, 160-byte linear-stack frame per operation, and a normal
call to a 441-byte generic data-two-source lambda with dynamic opcode
selection. The caller owner work share is 2.36% and 2.69% in the first two
windows, plus 2.14% and 2.02% for the outlined lambda across its
callers. The combined DataTwoSource family accounts for about 5% of
early owner work. The summarizer now attributes that runtime helper
to the interpreter rather than to decode/cache. First eliminate the captured lambda in
`libfibercpu/src/aarch64/builder_integer.h` so specialization can fold
the opcode and avoid stack materialization. Verify generated code and
shift/divide/CRC correctness, comparing the exact same interpreter-only
instruction sequences. Separately test common scalar LDR operand
specialization and predecoded offsets, preserving 64-bit virtual page
tags, cross-page and SP-alignment checks, and shared/slow/replay paths.
The Browser auto specialization configuration currently omits the
offline baked handlers; evaluate that independently of helper changes.

### JIT latency, actual coverage and generated code quality

In the grouped runtime, dynamic Wasm function 0 is the ordinal
dispatcher and functions 1..N are the compiled block bodies
(`CompileArmWasmBatch`). Splitting dynamic Wasm leaf time shows:

| owner wall time | T+15–35 s | T+70–90 s | T+160–180 s | T+245–265 s |
| --- | ---: | ---: | ---: | ---: |
| generated JIT total | 21.56% | 18.05% | 22.01% | 21.64% |
| grouped dispatcher alone | 8.17% | 5.88% | 6.78% | 6.03% |
| block bodies | 13.39% | 12.16% | 15.23% | 15.61% |
| native JIT direct+indirect branch helpers | 5.28% | 3.20% | 3.13% | 2.89% |

About 28–38% of generated Wasm self time is in the grouped dispatcher
rather than the block bodies. A relatively clean A/B is to retain the
same module budget, hot threshold, group membership, async compilation
and full-clear policy, but give every compiled body its own table
entry. The maximum entry count for 4096 modules of up to 32 blocks is
131072, separate from the module budget. Measure table install/uninstall
cost and memory; then experiment with direct intra-module tail calls
on validated edges, preserving budget, validity, replay and
self-modifying-code semantics. Keep grouping for compile granularity.

Entry-share statistics do not measure retired instructions. In the
interval ending T+40 s, servicemanager executes the same top ten
instruction-word hashes across the three variants. The baseline retires
235.8 M instructions/s of guest slice time (0% JIT entries), the initial
grouped mode 234.9 M (~83% JIT entries), and the tuned mode 308.3 M
(~83% JIT entries). Other threads differ: a bulk-loop system_server
thread around T+140 s increases from 412.5 M to 1213.2 M and 1311.4 M
instructions/s in the initial and tuned runtimes. This indicates some
long compiled blocks are already very effective, while short blocks
and entry/edge transitions have room to improve.

Measure per-ticket candidate-to-enqueue, compile start/end, receipt and
publication latency independently (including queue delay and cancelled
jobs), emitted/accepted prefixes and actual retired JIT instructions,
per-member use, lifetime, clear reason and recompile waste. Current
owner CPU samples cannot quantify background compilation latency, and
JIT-ready wait time is not ticket latency. Keep compile/group settings
constant when measuring entry-dispatch changes; subsequently sweep
group size, global module slots and member-table limits separately.

A first-op-kind sample is not instruction coverage, but it identifies
where to investigate next. In the tuned servicemanager sample at T+40,
95.9% of non-JIT entry samples start with `Kind::System` (46.2% for
SurfaceFlinger). Inspect actual instruction words before adding System
emitters; `FindEmitter` currently lacks System/Exclusive/Atomic support.
Later Java worker samples often start with already-supported integer
or memory kinds instead, so measure heat/invalidations and unsupported
suffixes rather than assuming missing opcode support. The grouped
builder currently discards `ArmWasmCompileStats`. Preserve prefix
length and stop word in diagnostic builds, and measure actual retired
JIT instructions including self-loops and replay.

Instrument ticket latency with the same time origin across Workers:
native candidate/build start/end, submit, compiler receive and
`WebAssembly.compile` start/end, module transfer, owner receipt, native
poll, instantiation/table installation, block publication and first
execution. Report p50/p95/p99 by bytes, members and boot stage, pending
depth, cancellation and recompile reasons. Keep sufficiently cheap
diagnostics sampled or opt-in to avoid distorting the baseline.


## P0 implementation and qualification

The P0 work measured three changes.

- The image cache has a 128 MiB per-session verified block LRU
  (`imageCacheRamMiB=0` disables it). It retains immutable internal
  bytes, exposes only copies, caps resident bytes, and does not bypass
  fresh session or required-preload persistent checking. Per-session
  metrics distinguish RAM, OPFS, network, hashing, inventory scans
  and writes. The independent write-batching trial is recorded below.
  Async times may overlap; RAM and OPFS logical hit bytes are not
  physical disk or copy traffic.
- The native DataTwoSource builder avoids a captured lambda, keeping
  the fixed width/op visible to the compiler. In isolated A/B
  translation-unit compilation with the same Emscripten SDK Clang and
  exact compile flags, LSLV shrank from 514 to 148 bytes, 228 to 75
  static instructions; CRC32CX from 514 to 220 bytes, 228 to 116
  instructions. Both lost the ordinary helper call and 160-byte
  linear-stack frame. The 49 outlined DataTwoSource lambdas disappeared.
  28 new deterministic shift/divide/CRC regressions and existing
  randomized comparisons passed. See `p0-helper-codegen/`.
- The retired independent-entry experiment assigned per-body table
  entries with a fixed 32-entry stride. It reserved up to 131072 entries
  for 4096 modules and detached every block before clearing its module.
  The old experiment's test log remains in `direct-entries-native/ctest.log`.

The integrated verification also passed 58 front-end tests, 37 managed
device/IRQ tests, and the real Chrome OPFS integrity test against a
locally generated deterministic 6 MiB indexed TAR fixture (range,
overlap, corruption/reload, predownload, warm/EOF, and quota isolation).
The benchmark observer now supports explicit query parameters and a
dedicated persistent test profile; it refuses to launch unrelated
saved or persistent-data devices. Reuse the same profile and origin to
measure warm OPFS, and use a fresh profile for cold measurements.

### Initial integrated cold-session result

Same formal Android image (SHA-256 of image manifest
`bc5ff6b86f760a680cbad4d1225c1b3920e6ee236dffc181534615bf76def67e`),
boot-profile-only build, headless Chrome 158, fresh dedicated Chrome
profiles and localhost range server:

| metric | prior grouped dispatcher | new native helper + 128 MiB RAM LRU + direct entries |
| --- | ---: | ---: |
| first Wayland frame | 142.859 s | 120.841 s |
| init boot_completed action | 164.386 s | 139.661 s |
| first 100 s scheduler-idle IRQ wait | 22.381 s | 14.122 s |
| first 100 s HTTP-ended scheduler wait | 11.714 s | 3.029 s |
| first 100 s deadline-ended scheduler wait | 10.656 s | 11.091 s |

The combined first-frame and init-action milestones improve by 15.4%
and 15.0%, respectively. This is one cold run per combined variant, not
independent attribution or a repeated-run confidence bound. The new
run captured the Launcher wallpaper/search widget at T+243 s
(previous T+212 canvas was grey). It was explicitly stopped at T+278.
The browser observed a direct pool grow of 131072 entries in 1.01 ms,
from 81495 to 212567 total entries. The full image cache session
recorded 28,127 RAM hits (27.46 GiB of logical block hit bytes), 3535 OPFS
hits (3.45 GiB, vs 29.18 GiB in the prior shorter 211 s session), and
928 network misses. 128 MiB was the exact RAM cache peak. The predicted
cold-write enumeration was observed: 929 scans, 430,128 files
visited, 33.95 s aggregate scan elapsed; 928 put calls/batches, 51.08 s
aggregate put elapsed. These are overlapping operation latencies, not
owner CPU time. Sampled renderer peak RSS was about 4134 MiB over
the longer direct run, versus 3535 MiB over the shorter prior run;
the memory tradeoff must be assessed on matched workloads.

Artifacts: `p0-baseline-cold.log`, `p0-direct-ram128-cold.log`,
`p0-direct-ram128-cold/result.json` (full cache and table metrics), and
`p0-direct-ram128-cold/canvas-0243.png`.


### Retired entry-layout A/B

The same newly built runtime, 128 MiB LRU and dedicated warmed profile
were used; only the direct-entry query changed:

| metric | dispatcher | direct entries |
| --- | ---: | ---: |
| first Wayland frame | 110.743 s | 110.959 s |
| init boot_completed action | 128.943 s | 130.477 s |
| network misses | 0 | 31 (31 MiB) |
| pool growth | 4096 | 131072 |

The warm direct run encountered 31 additional blocks around T+40–80 s,
whose OPFS puts took 2.41 s aggregate including capacity scans. The
warm pair showed equivalent first-frame times. The direct-entry layout
was removed. The interpreter results are in the
[Browser dispatch study](browser-dispatch-study.md).

### Retired cold write batching A/B

With the same direct-entry layout and RAM LRU, a second fresh Chrome
profile tested `imageCacheWriteBatch=8`.

| metric | batch=1 | batch=8 |
| --- | ---: | ---: |
| first frame | 120.841 s | 122.016 s |
| init boot_completed action | 139.661 s | 142.140 s |
| persisted put requests | 928 | 925 |
| put batches | 928 | 854 |
| file enumeration visits | 430,128 | 399,333 |
| aggregate put elapsed | 51.08 s | 43.93 s |
| aggregate inventory scan elapsed | 33.95 s | 32.31 s |

Batching reduces metadata work somewhat, but most range writes are not
concurrent enough to fill eight-write batches and this run did not
improve wall-clock boot. The batching queue and its switch were removed.
The measurement
reinforces the need for a better cold-store capacity-accounting design
(e.g. a cross-tab, lock-protected durable accounting protocol with
explicit recovery), rather than disabling validation or imposing
a write queue's wait on foreground IO. The aggregate async times
overlap; the sessions have different durations (278 and 174 s) and
slightly different accessed blocks.

### Warm RAM LRU A/B (dispatcher layout)

The same integrated native runtime and dispatcher layout were tested
using the already warmed dedicated Chrome profile, with
`imageCacheRamMiB=0` vs `128`. Both runs fetched zero network bytes.

| metric | 0 MiB | 128 MiB |
| --- | ---: | ---: |
| first frame | 126.177 s | 110.743 s |
| init boot_completed action | 146.249 s | 128.943 s |
| first 80 s HTTP-ended scheduler wait | 9.141 s | 1.425 s |
| OPFS hit bytes | 29.92 GiB | 4.06 GiB |
| verified OPFS reads | 30653 | 4164 |
| aggregate OPFS read elapsed | 38.814 s | 3.712 s |
| aggregate OPFS SHA elapsed | 12.461 s | 1.743 s |
| sampled peak renderer RSS | 2975 MiB | 3169 MiB |

Single-run warm A/B shows 12.2% first-frame and 11.8% init-action
improvement, with a 194 MiB sampled renderer peak tradeoff. These
are observations, not confidence bounds; session scheduling,
cache contents and observation durations are not identical, but
both had zero network traffic. The verified 128 MiB LRU stays on
by default. The direct-entry and write-batching experiments were removed.
The interpreter helper fix is unconditional and was independently verified at codegen and
architectural semantics level.

All local qualification browsers stopped explicitly. The user-facing
production sites and LAN services were not changed.

## Warm owner profile by boot phase

The follow-up used the same AArch64 Android image, software renderer,
960×540 display, 1536 MiB guest memory, 128 MiB RAM image cache and
grouped JSPI JIT. Local regions were disabled. Chrome 158 ran with a
dedicated profile containing the previously verified OPFS data. The
runtime requested zero network image bytes. Sampling used the owner
Worker without per-instruction counters. The Wasm from the symbol-map
rebuild matched the profiled Wasm outside the 16-byte build ID.

| Owner wall time | 15–35 s | 70–90 s | 126–146 s | 235–255 s |
| --- | ---: | ---: | ---: | ---: |
| Threaded interpreter handlers | 41.3% | 38.2% | 41.1% | 45.2% |
| Generated guest JIT | 29.6% | 24.9% | 22.5% | 19.4% |
| Grouped JIT ordinal dispatcher | 10.2% | 6.5% | 5.6% | 4.5% |
| Outer guest run and block dispatch | 4.8% | 6.0% | 8.8% | 9.0% |
| Guest branch and link dispatch | 5.8% | 3.9% | 3.2% | 2.4% |
| Atomic IRQ wait | 1.9% | 0.5% | 0.0% | 0.0% |

The scalar 64-bit offset load accounted for 2.9–3.8% of wall samples.
The scalar 32-bit offset load accounted for 1.6–1.8%. `FPArithmetic`
rose to 8.2% in the fourth window as vector handlers also became more
prominent. The samples cover the owner isolate. Page-side OPFS work and
background compilation require separate measurements. The first frame
came at 122.3 s and the init action on `sys.boot_completed=1` at 140.1 s.
The fourth window describes post-boot activity. The canvas showed the
status bar and the observer did not verify Launcher3 or input latency.

In the first five scheduler reports (approximately 0–100 s), waits
ended by HTTP RPC totaled 1.60 s, deadlines totaled 2.20 s and JIT-ready
notifications totaled 2.5 ms. The returned flag identifies the wake event.
Compilation latency requires measurements from the compiler Worker and
owner publication.

The first global decoded-cache reclaim occurred at 150.6 s. Four global
reclaims freed approximately 225 MiB cumulatively by 271 s. Four local
flush messages were also recorded. Peak sampled renderer RSS was
3789 MiB. Measure post-boot churn independently of first-frame latency.

For subsequent experiments, hold image hashes, Chrome version, viewport,
guest/JIT settings and RAM cache budget fixed. Collect the four CPU windows
in a separate diagnostic run using `--profile-dir` and
`--cpu-profile-windows 15:35,70:90,126:146,235:255` together. Preserve the
Wasm and its symbol map from that build. Then alternate baseline and
candidate with CPU sampling disabled, use a fresh profile per cold run
and reuse a dedicated profile per warm run, and record frame, init, visible
Launcher, cache/IRQ counters and host RSS. Capture a repeatable input
sequence after Launcher is visible for steady-state comparisons.

```sh
python3 tests/android/browser-android-boot-observe.py \
  --url http://127.0.0.1:8105 --image /android/image.json \
  --chrome '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome' \
  --profile-dir artifacts/android-browser-profile/p0-direct-ram128-profile \
  --out artifacts/android-browser-profile/profile-rounds-warm \
  --query imageCacheRamMiB=128 --profile-host \
  --cpu-profile-windows 15:35,70:90,126:146,235:255 \
  --timeout 270 --after-frame 170 --require-init-boot-completed

python3 tests/android/summarize-browser-cpu-profile.py --grouped-jit \
  --symbols artifacts/android-browser-profile/profile-rounds-native.symbols \
  artifacts/android-browser-profile/profile-rounds-warm/owner-*.cpuprofile
```

Two later candidates were retired after local Chrome measurements.

- Decode-time specialization for ordinary-register 32/64-bit immediate
  loads cut the scaled load handler from 184 to 141 Wasm bytes. The mixed
  SP/ZR trace took 4.4% less time under default Chrome tiering, while the
  aligned LDR32 and LDR64 traces took 20.0% and 13.0% more time. A
  Liftoff-only run improved the pure loads by around 7%; optimized-only
  timing regressed by 22–25%. This narrow interpreter benchmark did not
  warrant a full Android A/B.
- Four Android boots alternated global decoded-cache caps in
  384/512/512/384 MiB order with the 64 MiB per-address-space limit fixed.
  At 512 MiB, global reclaims fell from five to one per run through
  T+245 s, and the first reclaim moved from T+138 s to T+200–203 s. The
  renderer RSS peak rose by 86 MiB on average. Screenshots confirmed the
  home screen in every run, with no measured latency improvement at
  512 MiB. One run fetched 13 MiB of image ranges from localhost while
  the other three loaded all image bytes from cache.

Raw timings and logs are under the ignored `scalar-load-exp/` and
`cache-capacity-abba/` artifact directories. Direct intra-module JIT
edges are covered separately below.

### Cold OPFS metadata reads

Each capacity check still inventories actual file sizes and modification
times under the original cross-tab Web Lock. The candidate issues up to
32 `getFile()` calls concurrently inside that lock and waits for the
batch to settle. Cache integrity, format, quota accounting and write
publication rules are identical. A strict inventory still aborts on
an unreadable object.

Four cold trials used the same image, Wasm, Chrome and local origin.
The frontend variants ran in the order concurrent, serial, serial,
concurrent, with a fresh Chrome user-data directory and a 170 s window
for each. Times below are seconds from navigation. Inventory and put
times are cumulative asynchronous timings.

| Variant | First frame | Init boot completed action | Files visited | Inventory (s) | OPFS put (s) |
| --- | ---: | ---: | ---: | ---: | ---: |
| Serial A1 | 137.90 | 160.33 | 419986 | 34.49 | 50.63 |
| Serial A2 | 126.16 | 146.42 | 426426 | 32.97 | 49.82 |
| Concurrent B1 | 120.70 | 141.02 | 426426 | 10.59 | 15.80 |
| Concurrent B2 | 115.57 | 135.02 | 427350 | 10.52 | 15.70 |

The two-run means improved by 10.5% for first frame, 10.0% for the init
action and 68.7% for inventory time. The variants fetched 916–924 MiB
of image data per run. Peak sampled renderer RSS was
3084–3465 MiB in the serial runs and 3599–3714 MiB in the concurrent
runs. The fixed window sampled later guest activity for the faster
boots, so these peaks do not isolate inventory memory overhead.

An isolated Chrome test used the same OPFS directory and alternated the
two implementations six times each. With 930 hash-named files, median
inventory time fell from 62.4 ms to 19.4 ms. Real Chrome integrity tests
also covered reloads, range overlap and EOF, corruption recovery, quota
eviction and isolation from guest data.

### Floating-point NaN classification

`FPHandleNaNs` now classifies each operand once. It remembers the first
quiet NaN and still immediately propagates the first signaling NaN with
the invalid flag. Fused arithmetic keeps the existing addend priority and
invalid-product handling. The change uses the same SoftFloat arithmetic,
rounding modes and sticky FPSR bits.

A Chrome Worker benchmark timed the out-of-line helper and the production
SoftFloat implementation. Each timing ran two million operations. These
are medians of six alternating samples per variant.

| Workload | Baseline (ms) | One-pass classification (ms) |
| --- | ---: | ---: |
| FP32 fused multiply-add | 30.78 | 30.02 |
| FP64 fused multiply-add | 31.26 | 30.02 |
| Mixed FP32/FP64 arithmetic | 36.98 | 36.16 |
| Mixed widths, rounding modes and exceptional operands | 50.78 | 50.44 |

Result and FPSR checksums agreed in every workload. The architectural
tests also cover a quiet fused addend followed by two signaling inputs,
default NaN and sticky exceptions for both widths. The published Wasm
body for `FPArithmetic` shrank from 6396 to 6292 bytes. The timing covers
the helper itself. Use a repeatable guest workload to estimate the effect
on application throughput.

The final local build included both changes. With the warm Chrome profile,
it delivered a first frame at 110.9 s and ran the init boot-completed
action at 128.0 s with zero image network bytes. This run disabled CPU
sampling and serves as an integration check. Launcher3 was still
unverified when the observer stopped the run. The explicit stop reported
guest exit code 1 after the boot milestones had been recorded.

## Direct calls between grouped AArch64 bodies

An opt-in hot-profile build counted attempts and validated fast links in
the native direct and indirect helpers called from generated Wasm. Each
thread report repeats the same owner-wide counters. The measurements use
one snapshot per interval and exclude interpreter edges, slow resolution,
fallthrough sentinels and generated self-loops. These are edge counts.
Use the no-counter build for boot timing.

| Cumulative through 240.5 s | Direct | Indirect |
| --- | ---: | ---: |
| Generated helper calls | 1649170894 | 793274760 |
| Validated fast links into JIT bodies | 1546061473 | 540636443 |
| Links to another body in the same module | 925305476 (56.1%) | 53352645 (6.7%) |
| Links to another module on the same page | 31640217 (1.9%) | 8304681 (1.0%) |

The same-module direct share was 48.4–61.6% in the 20 s intervals.
The prototype targets fixed direct branches. It emits `return_call` to
the destination body, sets `State::last_block`, and charges the destination
block's instruction count using the original branch budget condition.
The budget exit uses the existing native resolver. Calls remain within the
batch of published members. Any member invalidation retires the module.
The prototype runs in single-guest-CPU Wasm builds.

The second emission pass applies only to bodies that already emitted an
edge to another accepted member. This keeps function indices stable when
the first pass drops unsupported bodies. The experiment keeps the same
table size, asynchronous queue, batch membership and full-table policy.
Direct edges are now part of the default grouped JIT. The batch test
clears the decoded link before running the branch and checks that the
block uses the direct path. It compares both outcomes of a conditional
branch at budgets of 1, 2, 3, 16 and 64 instructions, then invalidates a
destination in the live batch and checks that its replacement instruction
runs.

Four Chrome warm boots used the same no-counter build, the same profile
and zero image network bytes. The run order was off, on, on, off. Each
run observed the device for 166 s.

| Variant | First frame (s) | Init boot completed action (s) | Peak renderer RSS (MiB) |
| --- | ---: | ---: | ---: |
| Off A1 | 119.15 | 135.98 | 3195 |
| On B1 | 106.47 | 123.83 | 3380 |
| On B2 | 108.34 | 124.74 | 3782 |
| Off A2 | 111.92 | 130.40 | 3461 |

The two-run means improved by 7.0% for first frame and 6.7% for the init
action. Peak RSS rose by 253 MiB on average in this fixed time window.
The fast runs spent more of the window after the init milestone. Measure
RSS at matched guest stages to isolate the change. Launcher3 input
latency is outside these runs.

An isolated Chrome Worker compared two AArch64 blocks alternating through
12 million guest instructions. Each trial checked the guest registers
and breakpoint PC. Six alternating samples per variant gave a median of
22.71 ms off and 2.71 ms on when the blocks shared a module. Moving the
second block to another page gave 22.61 ms off and 22.64 ms on. The
same-module loop concentrates work in the optimized branch path.

After promoting the optimization, an AArch64 Release publish with no JIT
flags loaded the compiler Worker and delivered a frame at 115.9 s in
Chrome. The same build with information logging enabled ran the guest
`sys.boot_completed=1` init action at 132.3 s. Both historical CPU scheduler
variants passed the ABI and release export audits.

## Guest work while a JIT result awaits publication

In a 221-second Android Chrome release trace, 26,335 JIT tickets had
compiler wall time of 0.115/0.180/0.330 ms (p50/p95/p99). The interval
from the compiler's `postMessage` return to the owner callback was
2.615/11.020/17.300 ms. Terminal native poll to table installation took
0.010/0.020/0.025 ms. Of the 264 delivery intervals at or above 17.3 ms,
226 contained another owner receipt, so a single uninterrupted guest
slice or blocking wait cannot account for those entire intervals.

A separate diagnostic build marked each pending ticket in shared native
memory after the compiler posted its module. Generation checks rejected
stale marks after cancellation or slot reuse. The owner counted entries
to pending members still using the interpreter and weighted each entry
by the number of emitted guest operations. This estimates eligible work
and can overcount replayed or faulting paths. Across 25,156 terminal
tickets, 69.9% had eligible entries. The estimate was 620 million
operations versus 49.61 billion retired guest instructions (1.25%).
The ratio was 12.17% in the first 10 seconds, 1.05% through the first
frame, and 1.67% afterward. This run fetched 13 MiB of image ranges;
its wall times do not establish a speedup against the release trace.

These results favor measuring extra safe points during early boot before
changing slice length. Measure owner guest slices, native waits and JSPI
park/resume alongside publish and pending-member entries. A large delivery
tail does not itself indicate time spent interpreting these members. In the
longest 324 ms window, the first eligible entry occurred after 323 ms.

## Persistent cache across Android boots

Two starts in separate Chrome processes shared the same warm image
cache and used fresh guest data. Neither start fetched image bytes.
The first start supplied 14,644 generated Wasm payloads, and the next
start submitted 12,120. A replay with a separate 256 MiB disk budget
retained 12,763 distinct entries from the first start. In the next start
it matched 390 submissions (3.22%), including 245 first uses, by exact
wire hash. Exact first uses before the first frame represented 19 ms of
observed compiler wall time, before digest, lookup and restoration costs.
Masking only the two typed live-pointer relocations at same-group edges
raised the exploratory match rate to 7.51%. This replay never restored
an executable module during an Android boot.

Chrome could pass a compiled `WebAssembly.Module` between Workers, while
IndexedDB rejected storing it, as specified by the [WebAssembly Web API](https://www.w3.org/TR/wasm-web-api-2/#serialization).
Separate Chrome processes hit the browser's optimized-code cache for
stable HTTP responses at both tested sizes (about 24 and 375 KiB). The
representative locally generated Service Worker and direct CacheStorage
responses showed no hit on restart. Persisting the bytes alone still
requires compilation. These results do not justify enabling a persistent
wire-byte cache for Android startup.

A recipe cache would use its own byte cap and LRU eviction and would
materialize only a requested group. It would store typed emission and
relocation records, versioned by engine and ABI. Reuse requires checking
the live instruction words, group layout and executable mappings, then
resolving the records against the current decoded blocks. The disk tier
owns no native ticket, module instance or online table slot. Recipes can
skip measured emitter work but still need V8 compilation. Record the
hit rate and materialization cost before testing such a cache on boot.

## Heat threshold sweep

Six serialized warm Android runs used the same release engine and
temporary guest data. The only device policy change was the grouped JIT
heat threshold. The run order was 2048, 1536, 2560, 2560, 1536, 2048.
Each run captured the first Wayland frame and the init action for
`sys.boot_completed=1`.

| Heat threshold | First frame range (s) | Init action range (s) | Mean init action (s) |
| --- | ---: | ---: | ---: |
| 2048 | 116.24–124.65 | 134.35–140.89 | 137.62 |
| 1536 | 113.54–115.98 | 132.84–137.06 | 134.95 |
| 2560 | 107.90–128.11 | 126.52–145.27 | 135.89 |

At 1536, two runs moved the first near-full JIT table clear 15–25 s
earlier and increased installed slot clears by 44% through T+155 s.
The adjacent 2560 runs differed by 18.75 s at init. Neither candidate
improved init in both comparisons against the bracketing 2048 runs.
The final 2048 run fetched 13 MiB of image ranges on localhost while
the other five used the warm cache for all image bytes. Keep 2048 as
the release default. Raw logs are in `artifacts/jit-heat-tuning/`.

## Synchronous compilation for small groups

The candidate compiled admitted groups of up to four members and
8 KiB of emitted Wasm synchronously on the owner Worker. It settled the
same ticket inline and left instantiation and table publication at the
existing native safe point. Larger groups still used the compiler
Worker. The experiment kept heat at 2048, the same group selection and
the 4,096-slot limit. The Worker and native batch fixtures verified
pending-entry behavior, cancellation, invalidation and full-table clear.

| Variant | First frame (s) | Init action (s) | Eligible submit to table set p95 (ms) |
| --- | ---: | ---: | ---: |
| Async A1 | 133.83 | 151.95 | 8.20 |
| Small sync B1 | 116.28 | 134.93 | 4.47 |
| Small sync B2 | 114.13 | 135.05 | 4.66 |
| Async A2 | 116.25 | 135.81 | 8.49 |

About 5.7% of tickets compiled inline in the candidate. Owner
compilation cost about 54–55 ms summed per run and had a 0.20–0.21 ms
p99, with a maximum of 3.56 ms. The time from inline receipt to safe
publication still had a p95 of 4.39–4.58 ms. One run in each arm fetched
13 MiB of image ranges over localhost. The candidate consistently sped
up publication of eligible groups. The large boot gain against A1 did
not reproduce against A2, so the default remains asynchronous. Raw
logs and fixtures are in `artifacts/jit-small-sync/`.
