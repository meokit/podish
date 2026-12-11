# P3 experiment: adaptive process page-binding index

This prototype is intentionally independent of owner resident slots, reverse
mapping, VMA lookup, and the native translation tables. The baseline is
`a0a24e07` (compact 40-byte binding and resident record). No reference counts,
owner identity, generation, or native translation semantics are changed by
promotion/demotion.

## Representation

Keep one ordinary dictionary for isolated and sparse pages. A run of at least
48 successful aligned inserts into a 64-page chunk allows conversion to one
64-element binding array plus a 64-bit occupancy bitmap; a previously promoted
chunk can demote below 17 pages. Full-range releases remove chunks directly,
without copying their remaining slots to the sparse dictionary; only partial
boundary chunks are considered for demotion. An immutable chunk-base and a
single cached chunk reference preserve the old index's concurrent read-only
contract; writers continue to require the existing VM synchronization.

SMP prepares the specific page's storage before acquiring/publishing the
binding reference. Promotion is permitted during preparation; the matching
insertion cannot promote or grow storage. Promotion allocates the destination
first and leaves the previous index intact if that allocation fails. Optional
demotion similarly reserves capacity before moving entries. Only full clones
without skipped DONTFORK/WIPEONFORK ranges reserve the source's dense/sparse
shape; no owner or page reference is copied by the index itself.

A sparse table's high-water backing arrays can persist even after its entries
are removed. The prototype trims such a table only following a successful
promotion, when its capacity is at least 1024 entries and occupancy is at most
one quarter. It leaves at least twice the current count (or 64 entries) of
capacity, doesn't shrink during an outstanding clone reservation, and treats
trim allocation failure as optional. The high-water regression constructs
16,384 isolated pages, releases them, then promotes a dense block, confirming
the old sparse capacity shrinks below 128 entries.

## Isolated representation measurements

A .NET 12 microbenchmark using a 40-byte test value, 16,384 sequential keys,
and a global sparse dictionary with 75%-occupied dense chunk promotion gave
these approximate results (one insert pass; allocated bytes measured using
`GC.GetAllocatedBytesForCurrentThread`; retained array bytes estimated from
actual dictionary capacities and chunk sizes):

| Representation | Allocated bytes | Retained array/object bytes, approx. |
|---|---:|---:|
| Dictionary | 2,017,784 | 1,051,140 |
| 64-page chunks | 711,840 | 695,296 |
| 128-page chunks | 700,328 | 684,984 |
| 256-page chunks | 689,128 | 676,840 |

The 64-page chunk uses a single inline occupancy word, and the small memory
advantage of larger chunks does not justify more complex bitmaps or larger
promotion granularity. Random isolated inserts retained the baseline
dictionary capacity, and allocated effectively the same number of bytes.
A dense-first double-dictionary lookup was significantly slower for mixed
loads; sparse-first fallback plus a last-chunk cache avoids that double lookup
on a sparse hit.

## Guest-level experiment

Native AArch64 static-musl workload binaries, .NET 12 Release, identical
`libfibercpu.dylib` (SHA256
`c8914b0a74ac8a8b26a04ddb31744d3f5b47ea0b382b8c9fd513626b6091de43`),
`--cpu-opt JitMode=off`. Five runs per variant, alternating AB/BA order, guest
elapsed time (excluding process startup). The sparse workload touches one
page per 256-KiB chunk, verifying each byte before unmapping; the alias test
touches four views of the same shared memory; the fork test checks parent
contents after each child's COW writes. The first working revision had
significant map and small-clone regressions; a second revision preallocated
dense clone shape and split sparse fast paths to improve inlining.

Final revision, medians of five independent A/B pairs:

| Guest workload | P0 baseline (ms) | P3 prototype (ms) | Time change | Sampled managed allocation (MB), P0 → P3 |
|---|---:|---:|---:|---:|
| mmap/munmap (100,000) | 551.943 | 537.008 | -2.71% | 262.889 → 262.906 |
| shared mmap (100,000) | 427.516 | 431.393 | +0.91% | — |
| small clone (300) | 140.058 | 143.961 | +2.79% | — |
| dense (16,384 pages) | 81.689 | 83.326 | +2.00% | 26.808 → 25.485 |
| shared aliases (4 × 4,096 pages) | 65.641 | 66.136 | +0.75% | 12.529 → 11.221 |
| fork/COW (4,096 pages × 20) | 191.261 | 182.536 | -4.56% | 40.160 → 37.024 |
| isolated sparse (1,024 pages) | 8.353 | 8.428 | +0.90% | 4.285 → 4.282 |

Allocations are separate EventPipe `gc-verbose` traces summed from
GCAllocationTick samples, not exact retained memory or RSS. Dense binding
entry arrays account for approximately 1.787 MB of baseline allocation ticks
versus 0.853 MB of binding-array ticks in the prototype. In the fork workload,
the corresponding sampled amounts were 6.251 MB versus 2.877 MB. The
prototype's managed allocation reduction was 4.9% (dense), 10.4% (aliases),
and 7.8% (fork); sparse and map allocation were essentially unchanged.

The final variant passed 144 targeted native tests and 150 targeted AArch64 SMP
tests, including COW/fork, mapped-file lifetime, rmap, truncation, TbCoh,
parallel resident fault, and the new randomized index oracle, clone-shape,
allocation-free SMP reservation, concurrent read, alias/range-reference
accounting, and sparse high-water regression tests.

## Decision criteria

The dense-index memory advantage is real, and larger forks ran faster, but
dense population itself did not improve and smaller clones were modestly
slower. Keep this as an independently reviewable prototype; use measured
Android page-index residency and memory pressure to decide whether the
reduction in allocation/retained metadata justifies the additional index
complexity. It is not a general acceleration of all VM operations. The
consecutive-insertion trigger intentionally leaves interleaved sparse
populations unpromoted, so the synthetic dense-memory result is not an
estimate for every Android process.

Local benchmark artifacts (including the C guest benchmark source, paired
raw timings, allocation traces and test logs):
`/private/tmp/podish-adaptive-binding.x99u3Z`. The final timing table is
`ab3.log`, the final tests are `tests3.log` and `smp3.log`, and final
allocation trace JSONs are named `*-base3.json` and `*-current3.json`.

## Follow-up: bound dense-slot array churn

A later integrated rmap benchmark observed repeated dense-slot allocations in
a 64-alias / 200-round transient mapping workload. The follow-up pools **only**
the 64-binding array, not the dense block object or its immutable address key.
A private lazy `ArrayPool.Create(64, 64)` bounds retained payload to 160 KiB
across the runtime; isolated sparse workloads do not initialize the pool.
Before reuse, the writer removes the block from the directory and clears its
single-reference cache, detaches its array and clears **every slot**. Neither
removed blocks nor the pool retain any owner object or page handle. Existing
writer exclusivity is required, just as for the original dictionary and
unpooled dense index. An allocation failure during optional recycling does not
prevent the mapping reference from being released.

Five rotating three-variant guest runs against the original compact-binding
baseline (P0), unpooled P3, and pooled P3, using the same native library:

| Workload | P0 ms | P3 ms | P3 + pool ms |
|---|---:|---:|---:|
| 64 transient aliases × 200 | 859.706 | 785.870 | 840.915 |
| 16 transient aliases × 200 | 325.883 | 329.366 | 334.764 |
| Dense 16,384 | 81.728 | 83.289 | 83.168 |
| Shared 4 × 4,096 | 65.534 | 66.974 | 68.511 |
| Fork 4,096 × 20 | 192.466 | 186.170 | 184.768 |
| Sparse 1,024 | 8.474 | 8.458 | 8.708 |
| mmap/munmap 100,000 | 528.272 | 530.661 | 527.881 |

The transient-alias times were noisy: the pooled variant did not establish a
CPU improvement over unpooled P3. Sampled GC allocation (MB) in separate
EventPipe captures:

| Workload | P0 | P3 | P3 + pool |
|---|---:|---:|---:|
| 64 aliases × 200 | 295.895 | 295.789 | 295.608 |
| 16 aliases × 200 | 69.354 | 69.330 | 69.355 |
| Dense 16,384 | 26.809 | 25.493 | 25.493 |
| Shared 4 × 4,096 | 12.634 | 11.292 | 11.221 |
| Fork 4,096 × 20 | 40.196 | 37.059 | 33.916 |
| Sparse 1,024 | 4.236 | 4.242 | 4.286 |
| mmap/munmap 100,000 | 262.984 | 262.889 | 262.913 |

The older pre-rmap baseline used here has approximately 280 MB of sampled
rmap-related allocations in the 64-alias test; its allocation ticks did not
attribute a material portion directly to P3's binding arrays. Therefore
these alias captures cannot quantify the improvement against the later
post-rmap integrated trace. The fork test does show a clear additional
allocation improvement: unpooled to pooled P3 total 37.059 → 33.916 MB, of
which binding-array sample attribution is 2.662 → 0.107 MB. The bounded pool
and correctness changes are independent of rmap and can be evaluated against
the integration's cleaner allocation baseline.

Local artifacts: `/private/tmp/podish-p3-slot-pool.a3jV5Z` (`ab.log`,
`tests.log`, `smp.log`, per-workload GC traces and JSON).

## Integration acceptance (Android 13 branch)

The post-rmap integration isolates the array churn that the older branch's
trace could not resolve. Guest alias benchmark, 64 resident pages per alias,
100 rounds, EventPipe sampled allocation (decimal MB):

| Aliases | Original branch | Compact binding + rmap + unpooled P3 | Final pooled P3 |
|---|---:|---:|---:|
| 16, total | 36.18 | 38.73 | 34.54 |
| 16, binding array | 0 | 4.262 | 0.106 |
| 64, total | 151.17 | 158.01 | 141.50 |
| 64, binding array | 0 | 15.771 | 0.107 |

Five rotating runs at 200 rounds, with identical native library binaries
and normal .NET tiering, isolate the incremental impact of P3 on the
post-rmap branch:

| Aliases | Without P3, ms | Unpooled P3, ms | Pooled P3, ms |
|---|---:|---:|---:|
| 16 | 322.155 | 326.906 | 327.204 |
| 64 | 756.518 | 772.154 | 769.109 |

Accept pooled P3 for its allocation benefit, not as a CPU optimization;
the measured median CPU cost over the non-P3 variant is around 1.6–1.7%.
Final integrated Native Core: 2452 pass, one pre-existing skip; SMP targeted:
260 pass; CPU suite (unchanged by pooling): 3277 pass. Native AArch64 and
Wasm R2R publish succeeded. Chromium alias and ioctl guest smoke tests and
Native Vulkan-device version ioctl smoke test succeeded. The Android image
booted and launched RetroWars with the combined pre-pool code; the trace
window was not comparable to the earlier Android profiling window for
whole-game allocation or FPS claims.

The separate range-pruned attachment experiment (54595d2b) remains on
`experiment/android13-interval-rmap`: correctness tests and synthetic
disjoint-attachment benchmarks passed, but Android's actual pruning and
index-rebuild frequencies remain unmeasured. It does not replace the
resident/latent per-page reverse map.

Local integration logs and guest benchmark artifacts:
`/private/tmp/podish-vm-syscall-integration.2OJpnu`
(`final-ab.log`, `final-core.log`, `final-smp.log`, `final-alias-*.json`,
`final-chrome-*.log`, `final-graphics-ioctl.log`).
