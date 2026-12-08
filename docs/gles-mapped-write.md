# GLES mapped-write optimization (Round 13)

Scope: phase 2 following qualified Round 12/main `b6c68015`.
There are two independent changes. Native early rejection of a
one-span borrow larger than a pool allocation is `96dec4d2` (test
width fix `586933f3`). ANGLE 0043 adds a very narrow mapped-write
route in `26add815` (patch formatting `6fb1dad3`, proc-table
integration `6c8ac5c2`). No new guest command, Guest ABI, GL map,
scheduler change, texture compression feature, shared heap scheme,
or host-pointer exposure.

## Native: avoid impossible contiguous scans

Cross-pool physical adjacency is not a valid single allocation; the
existing lease already refuses it. The pool's actual 4 MiB allocation
capacity is now used before translating/pinning a prefix, only for
a contiguous lease. The exact comparison is greater-than, not
greater-or-equal. Scatter leases (Browser), valid one-pool leases
and checked fallback semantics remain unchanged. The new focused
test covers a range one byte larger than the pool, its valid scatter
lease, and a valid single-page contiguous lease.

## WebGPU: why the shadow can be removed

Pinned Emdawn `WGPUBufferImpl::WriteMappedRange` checks that the
buffer is mapped with write mode before calling
`emwgpuBufferWriteMappedRange`. Its JS implementation requests
`GPUBuffer.getMappedRange(offset,size)` and executes one
`Uint8Array(mapped).set(HEAPU8.subarray(data,data+size))`.
In contrast, `emwgpuBufferGetMappedRange` allocates a separate
Wasm shadow with `memalign`, initializes it and registers a
copy-back plus free callback on unmap. The old ANGLE RGBA8 load first
copies the source into that shadow. The selected route avoids the
entire shadow and still performs the one specified CPU copy to the
actual mapped range; it is not GPU zero-copy.

The new call is routed through the generated Dawn proc table and
guarded by Emscripten, an available function pointer, ordinary
CPU 2D upload without unpack overrides/PBO, RGBA8 identical intended
and actual formats, UNSIGNED_BYTE, no loader conversion, nonempty
depth-one extents, exact row/depth/total byte equality and required
map-size alignment. 4096×4096 RGBA8 has 16384-byte rows already aligned
to WebGPU's 256-byte pitch. 2160 RGBA8 rows are 8640 bytes but the
staging pitch is 8704; this request **retains the original path**,
without extra row repacking or thousands of per-row map operations.
Small padded rows, compressed ASTC, PBO, format conversions and
other targets retain the checked previous route.

The existing mapped-at-creation buffer, ownership, unmap,
subresource queue and buffer-to-texture GPU copy remain. On a
failed mapped write, unmap and report allocation failure, do not
enqueue the buffer. No new host-visible or guest-visible pointer,
allocation address, or ABI enters the wire.

The first clean compile retained its failure: the ANGLE renderer
intentionally skips standalone WebGPU declarations. The correction
uses its normal generated proc table, whose new field and assignment
are the sole generated diff from the previous qualified table.
The second clean build succeeds. The generated GLES manifest hash
is unchanged; no new guest command is exported.

## Copy counts (selected exact layout)

| Path | CPU payload copies before reply-copy elision | Round 12 | 0043 |
| --- | ---: | ---: | ---: |
| 4096² tight resident RGBA8 | 6 | 4 | 3 |
| 2160×2400 tight resident RGBA8 (staging needs padding) | 6 | 4 | 4 |

The 4096² residual path is guest→SAB→ANGLE heap→actual WebGPU mapped
range, then GPU buffer-to-texture transfer. Per image or subimage
the avoided shadow is 64 MiB of nominal Wasm allocation and a
64 MiB software-copy operation. The capacity and traffic statements
are derived from source and do not describe DRAM/bus traffic or
physical unique memory. 2160×2400 remains a negative-control layout.

## Native measured comparison

Fresh Native managed candidate publish; the CPU library is byte-identical
to Round 12 (`5a6a041ed18f1a8eac8db84c1e8f3b36b78d412b81985d611128d623560078d4`).
The frozen Round 12 CLI is the baseline, both use the same ANGLE
and qualified Zink host libraries and exact Bionic texture fixture.
Three interleaved independent runs on each backend/variant, all exit 0,
8/8 expected pixels each size. Durations are synchronous guest GL
call microseconds, medians of three:

| Native backend and size | Round 12 image/subimage | Current image/subimage |
| --- | ---: | ---: |
| ANGLE 128² cold control | 1923 / 70 | 1901 / 60 |
| ANGLE 512² warm selected | 176 / 147 | 190 / 170 |
| ANGLE 2048² warm fallback | 2421 / 2891 | 2374 / 2754 |
| Zink 128² cold control | 1078 / 38 | 1086 / 32 |
| Zink 512² warm selected | 240 / 177 | 256 / 173 |
| Zink 2048² warm fallback | 3832 / 3507 | 3663 / 3289 |

The impossible 16 MiB one-pool scan is eliminated by construction.
The observed fallback latency reduction is modest (ANGLE ~2/5%,
Zink ~4/6%); selected-path times are noisy, not a speedup claim.
Median sampled process-tree peak RSS in MiB: ANGLE 175.9→176.0,
Zink 189.3→189.2 (10 ms interval, only 14–18 samples per short
guest). No extra Native payload copy or allocation was eliminated;
the change only avoids the unsuccessful proof/pin walk.

Both actual AArch64 Bionic headless suites and both real ASTC
Native suites pass. The first build of the new test had a C#
width-conversion compile error; the corrected targeted regression
suite reports 10/10 PASS, with the first error retained. No
threshold or validation was weakened.

## Clean build and exact runtime identity

The complete new ANGLE build uses 294 clean source objects and
the pinned Emdawn library; the previous 0042 source, module and
qualified evidence remain read-only. Fresh Native and Browser
managed publishes use the same prebuilt CPU archives. The
candidate's exact uninstrumented SHA-256 values are:

| Artifact | SHA-256 |
| --- | --- |
| Native libfibercpu.dylib | `5a6a041ed18f1a8eac8db84c1e8f3b36b78d412b81985d611128d623560078d4` |
| Native Podish.Core.dll | `044c2d109a8a47c1d5b4b3da35b0900b1920afd3a8bffa804b74ce889774ebae` |
| Browser dotnet.native.wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Browser Fiberish.Core.wasm | `7c4e9b304ffda4c49978ed646b1f8292daea6c59bc4cb9ec8368b1725deeca93` |
| Browser Podish.Browser.wasm | `a59c73dbee26c15317767d2c03012852ba80bfa74be0952ea59e6ac0a702f1b4` |
| Browser Podish.Browser.r2r.wasm | `82e52283d2105acaf40c01b89f56e913eb6ac93e14bb2580777f3ee4d380b5bf` |
| 0043 angle-webgpu.wasm | `01955740823d50eb2c25c3b6f2d66a704ddd89fcbdff2f0b643bb41e5fd55026` |
| 0043 angle-webgpu.mjs | `ce2df87bb2d866fbd514c31e5d32fac862cb843f66faabfdc5a426a69f641e09` |
| gles-commands.mjs (unchanged) | `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c` |
| angle-webgpu-probe.mjs (unchanged) | `228507372a56315c538c6c737c4ef724ba7df10e2af87f140414a275081b2d1b` |
| podish-worker.mjs (unchanged) | `faf2539217c1c0f28d5881b77afa7943d21033f140c9f98d694362805958af39` |

All six .NET projects pass (6108 passed, 1 existing skipped),
independent 33 managed ES3 wire tests pass, seven Python suites
229 tests, Node 10 tests, Browser touch queue, Swift contract
and generated ABI checks all pass. Fresh actual Browser ES3
wire and ASTC 28/28 independent reference, CPU/PBO, layered,
immutable and 4K checks exit 0; ASTC 4K image/subimage 4×4
29.325/19.100 ms, 8×8 5.375/5.480 ms. These are original fixtures,
not replacements that would hide fallback regressions.

## Browser real wire and measured comparison

All 12 uninstrumented real AArch64 guest large-texture wire runs
(3 interleaved independent trials per module/size) exit 0 with
original pixel, raw return, GL error, padded and over-cap checks.
The **same fresh Browser publish and .NET runtime** serve both
variants; only the frozen qualified 0042 versus clean 0043 ANGLE
module changes. The original wrapper copies the module into a fresh
scratch site; it never modifies either module or publish.

A separate diagnostic copy of 0043 modifies only generated Emdawn
JS to log mapped byte length, never pointers/data. Both actual
wire fixtures pass. The logs establish that:
- 2160×2400: two `MAPPED_SHADOW bytes=20889600` events, no large
  direct write. Its padded staging is preserved.
- 4096²: two `MAPPED_DIRECT bytes=67108864` events, no 64 MiB
  shadow. The existing small padded upload still uses a 512 B
  shadow and returns `matched=4 error=0`; both over-cap operations
  return `-E2BIG` for the 67,125,248 B span.
- Both full image and subimage retain all four expected corner
  pixels and correct GL errors. Diagnostic timing is excluded.

The actual 4096² CPU upload path therefore removes one shadow
allocation/payload copy beyond Round 12. The nominal intermediate
capacity for selected tight RGBA8 falls from 4N to 3N, i.e.
268,435,456→201,326,592 bytes per 4096² upload (the guest source,
GPU texture, allocator slack and metadata are excluded). 2160×2400
remains the earlier `2N + 2P` proxy, 83,251,200 bytes, with
P=20,889,600 padded staging bytes. These are logical capacities
and software byte movements, not measured physical memory.

| Size, variant | Three subimage / image pairs (ms) | Median |
| --- | --- | ---: |
| 2160×2400 0042 | 20/17, 20/20, 19/19 | 20 / 19 |
| 2160×2400 0043 | 19/20, 19/20, 21/20 | 19 / 20 |
| 4096² 0042 | 71/48, 73/47, 75/48 | 73 / 48 |
| 4096² 0043 | 70/47, 69/45, 68/45 | 69 / 45 |

| Size, variant | Sampled process-tree peak RSS (MiB) | Median |
| --- | --- | ---: |
| 2160×2400 0042 | 1476.2, 1475.9, 1473.2 | 1475.9 |
| 2160×2400 0043 | 1473.6, 1474.9, 1478.2 | 1474.9 |
| 4096² 0042 | 1809.3, 1805.2, 1807.5 | 1807.5 |
| 4096² 0043 | 1744.4, 1748.2, 1742.4 | 1744.4 |

The 4K proxy drops 63.1 MiB (close to one nominal 64 MiB shadow),
while the negative control changes 1.0 MiB. The 4K synchronous
API call median improves by 4/3 ms (~5.5/6.3%). The controls
are essentially unchanged; the sample is small. The monitor samples
every 500 ms (16 or 19 samples per run), includes all participating
process trees and can double-count shared pages or miss transient
residency. It is not physical unique memory, measured GPU completion,
or game FPS. No performance extrapolation to all layouts is made.

## Full-system P03

The original Browser runner and independent evidence audit both
exit 0 on the first attempt with the clean 0043 module:
`PASS_EVIDENCE_GATES`. Consecutive, strictly monotonic 60+1+60
producer frames; actual Canvas touch delivered=true, guest control
delivered=false; 3/3 center/barcode pixel checks on 960×540 captures.
Whole-display queue: 469 submits / 469 completions, not app FPS.

Manual inspection confirms the correct light, blue-purple and
dark-green phases and expected barcodes, and the stock wallpaper,
search bar and navigation controls on returning HOME.

| Capture | SHA-256 |
| --- | --- |
| phase1.png | `f31d4dadf6da4dd00d6ccf28b2a086cb4d235ee8756178956333b605f6f9a831` |
| touch.png | `e3df04bffcd584d30fd617c07c231d9ff4bae174a271957855c8dee25819a10c` |
| phase3.png | `63a0f0c01c9a5f2b7c8bc170495979beebba04e244eab77cfd83ab83b9fb8e51` |
| background.png | `362391f41da7d0da46b14eb286ae27352765a9fc982cc686ba615cbda9ed9348` |

The HOME RGB region [96,108,864,459) has
`ba9744dff27e872336212fdc232999933bda0d4d052095b7fd7fd8d6aca4c278`
SHA-256, 986 colors and zero black pixels; exact Round 11/12 region.
No fresh P02 strict PASS or real game FPS is claimed. Native's only
change is impossible contiguous preflight rejection with identical
fallback and both real headless backend gates; P02 is not retried
in this round under the coordinator's bounded-scope instruction.
Round 12 P02 remains non-PASS with historical
`NO_TOUCH_TARGET/SYSTEMUI_HEALTH` unestablished checkpoints.

## Closure

All 11 original WebGPU standalone suites pass against the exact
new publish/module (including inspector, NPOT, mips, Godot/WGSL,
sampler array, facing, triangle fan, vertex attributes and STK).
The final expanded focused MMU test also passes 10/10 and explicitly
borrows an observed full 4 MiB contiguous pool allocation exactly
at the capacity, while refusing one byte over and retaining scatter.
The test-only refinement does not change either published runtime.

Fixed-input SHAs, frozen Round 12 runtime SHA and original 0042
module SHA all remain unchanged. Fresh 0043 runtime hashes verify.
No binaries are committed, no guest ABI or compressed capabilities
changed, neither P02 thresholds nor any P03/standalone tests were
loosened. The independent test slot is released on closure;
coordinator review is required before integration.

The next possible reduction for nonaligned layouts needs a distinct,
validated pitch-aware design. This stage deliberately does **not**
introduce row repacking, a custom Emdawn mapped API, or a shared
ANGLE heap mapping. Only actual exact-layout images gain the
third-copy path.
