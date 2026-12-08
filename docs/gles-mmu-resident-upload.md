# GLES resident MMU upload (phase 1)

This is a narrow host-side optimization following the GLES contract,
input-only reply-copy optimization and ANGLE 0041. No guest syscall or
GLES command numbers, argument layouts, pointer widths, transfer limits,
guest images or ANGLE binaries change.

## Native

A synchronous resident-input lease checks the existing MMU translation,
private readable anonymous VMA, page binding identity and pooled backing
ownership. Every page is pinned until the consumer returns. It does not
fault in cold pages or hand a host pointer back to guest code.
Coalescing requires consecutive host addresses **within the same backing
pool allocation**. The Native GLES generator selects the one-segment
lease only for >= one page of tight CPU RGBA/UNSIGNED_BYTE TEXTURE_2D
TexImage2D/TexSubImage2D, with no unpack row-length or skip override.
PBOs, other pixel layouts, noncontiguous, cold, shared/file-backed,
zero-page and unsupported mappings keep the old copy path. Parallel
guest builds conservatively keep the old copy path as well.

When selected, this removes the Guest MMU → managed byte array copy;
the GLES call consumes resident bytes synchronously. It does not promise
zero driver/GPU copies, nor does it make a 64 MiB guest image contiguous:
the current pooled backing allocation is 4 MiB, so 5 MiB and larger
requests cannot use a single leased span. A future bounded host-owned
contiguous allocation or GPU resource mapping requires a separate
lifetime/ownership design and measurement. Existing MMU-backed device
resources are the appropriate model, not unrestricted driver pointers.

## Browser / WebGPU

CPU TexImage2D/TexSubImage2D >= one page use the same validated resident
lease without the one-segment requirement. Managed code supplies a
small array of offsets and lengths to a trusted emulator-worker JS
import. The import checks the descriptor array, argument view, lengths,
linear memory bounds and sum before staging in guest order into the
existing SAB message. The ANGLE worker gets only the SAB; emulator
memory and its offsets are not exposed to the guest or the ANGLE worker.
Worker reply status and raw result are unchanged; input-only payloads
never copy back. The legacy byte-array route handles a refused lease.

The following counts correct the earlier simplified model in
[gles-passthrough-refactor.md](gles-passthrough-refactor.md): the pinned
Dawn Emdawn JS implementation of `emwgpuBufferGetMappedRange` allocates
a shadow in ANGLE's Wasm heap, and `bufferUnmap` transfers it to the
actual WebGPU mapped range. Those are two distinct staging copies.
Counting explicit CPU payload copies (not DRAM/bus traffic, padding or
allocator initialization), successful tight resident uploads now are:

| Stage | CPU copies |
| --- | ---: |
| Before the reply-copy optimization | 6 |
| After reply-copy optimization | 5 |
| With resident MMU → SAB | 4 |

Remaining path: guest → SAB → ANGLE heap → Emdawn mapped shadow →
WebGPU mapped range, then GPU buffer-to-texture transfer.

| Tight RGBA8 request | Saved byte copy + nominal managed allocation |
| --- | ---: |
| 2160 × 2400 | 20,736,000 B (~19.8 MiB) |
| 4096 × 4096 | 67,108,864 B (64 MiB) |

This is a source-level payload/allocated-capacity model conditional on
the resident path, not a measured RSS or elapsed-time improvement.
The 64 MiB CPU 2D and 16 MiB other Browser limits are unchanged, as
are GL pixel-store semantics, synchronization and output payloads.
Lease metadata and allocation overhead are additional.

The next independent optimization to investigate is writing directly
to Emdawn's actual mapped range rather than allocating the shadow.
The two existing Wasm memories remain distinct; sharing ANGLE private
heap pages is not a safe shortcut. A later explicit shared staging
allocation would require matching memory ownership, bounded MMU mapping,
lifetime and revocation; a full cross-memory CPU/MMU redesign is not
part of this patch.

## Validation

- Native managed build and resident-input tests: 5/5; i386 and AArch64
  partial-page and cross-page ordered bytes, pins released on successful
  and refused borrows, demand-zero fallback, and 5 MiB scatter vs.
  contiguous refusal across pool allocations.
- Targeted .NET memory and graphics regression: 25/25.
- Browser AArch64 managed Compile target: success (prebuilt CPU archive,
  no native Wasm relink).
- Browser Node tests: 10/10, including unchanged wire arguments/status,
  nonadjacent segments in order, rejected malformed descriptors without
  posting, no input writeback (also on error), 2160 × 2400 and 4096²
  SAB framing with boundary sentinels against a synchronous mock worker.
- Graphics generator reproducibility and bridge Python tests: 16/16.

No real GPU timing, full Browser publish, actual Android/ANGLE wire or
Native dual-backend gate was run for this change. Those remain required
before merging; the prior frozen evidence is not evidence for this
revision. The heavy whole-system slot was previously released to ASTC.

## Round 12 — integrated 0042 qualification

The later requested integrated validation uses merge `dbd17f3e`
with qualified ASTC baseline `30cd2024`, then `c17ffccb` for
resident ownership checks. The ASTC Browser compressed commands had
joined the 64 MiB CPU texture cap group; they **must not** enter the
ordinary resident JS import. The merged dispatch uses an explicit
TexImage2D/TexSubImage2D filter, preserves the compressed CPU failure
path and retains both sets of tests. The ANGLE 0042 module and qualified
Native Zink remain unchanged.

The ownership check was strengthened to require a single mapped and
single resident owner; fork/COW aliases use the checked-copy path.
The new i386/AArch64 normal-use regression exercises a cloned
address space, permission changes, executable mapping and unmapping.
No pages are made accessible by these changes. Seven resident tests
passed; the old five-case and new seven-case runs are both retained.
The lease remains disabled on SMP configurations.

### Runtime identity (unmodified release builds)

Fresh managed Native and Browser publishes use the existing fixed CPU
archives; Native candidate and qualified baseline CPU library hashes
are identical. The Browser fresh Wasm relink is byte-identical to
the qualified baseline at the native runtime level. The exact
candidate SHA-256 values are:

| Artifact | SHA-256 |
| --- | --- |
| Native libfibercpu.dylib | `5a6a041ed18f1a8eac8db84c1e8f3b36b78d412b81985d611128d623560078d4` |
| Native Podish.Core.dll | `90b3234c4946c8cebae625cd6e0fc39a62898a39f53d586e64b1191fc341732b` |
| Browser dotnet.native.wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Browser Fiberish.Core.wasm | `f393d8615464731401d1c596fbd48812b6f5d791c504edba659ed4dfd0fffc77` |
| Browser Podish.Browser.wasm | `a5d6631e3402a8820ce20fa71390cf0be6d4089b0e6b099042a55b2eef661b5d` |
| Browser Podish.Browser.r2r.wasm | `90757e7296d342f7465dd2c635c863a3dd55ecfa87e579f0f2d470e03fa06e13` |
| angle-webgpu.wasm (0042, unchanged) | `b90be26e93fd3bc8feb537f62b44f565ce29b5013b40f8ac4c6621b59ecdc711` |
| angle-webgpu.mjs | `e40ef76c4f254391fb9798477fac01e58b8967d758d7f468ecb9633c82e8ef8e` |
| gles-commands.mjs | `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c` |
| angle-webgpu-probe.mjs | `228507372a56315c538c6c737c4ef724ba7df10e2af87f140414a275081b2d1b` |
| podish-worker.mjs | `faf2539217c1c0f28d5881b77afa7943d21033f140c9f98d694362805958af39` |

### Actual path and correctness

- First preflight fixed-input SHA check PASS; no fixed Round 11 evidence
  or module changed. Fresh Native candidate ANGLE and Zink headless
  suites and both real AArch64 ASTC suites exit 0.
- AArch64 Bionic Native ordinary texture fixture
  `tests/gles/native-resident-upload.c` performs RGBA8 image and
  subimage uploads with four corners independently read back on both
  backends, using an anonymous resident mapping. The 512-square and
  2048-square case (multi-pool fallback) provided all eight expected
  pixels in three cold runs per baseline/candidate/backend.
- Browser fresh actual GLES3 AArch64 wire exit 0. Qualified ASTC 28/28
  reference, layered/mutable/large/PBO tests exit 0; 4K ASTC 4×4
  image/subimage 27.505/19.055 ms and 8×8 5.665/5.295 ms.
- A separate **diagnostic copy** of the fresh published site changes
  only the trusted JS import to log the number of bytes and segments
  (no pointers or contents). 2160×2400: two direct uploads of
  20,736,000 B, each from 5 segments. 4096²: two direct uploads of
  67,108,864 B, each from 17 segments. Both real probes exit 0. All
  four corners and raw results correct; the original padded control
  reports `matched=4 error=0`, limit checks return `-E2BIG` at
  67,125,248 B. Neither diagnostic copy's timing nor RSS enters the
  release timing comparison.
- Six .NET test projects: 6105 passed, 1 existing skipped, 0 failed.
  Independent Browser ES3 managed wire checks: 33 PASS. Seven Python
  suites: 229 tests; Node 10/10; Browser touch queue, Swift contract
  and reproducible GLES/ABI generation PASS. No gate was loosened.

The confirmed Browser resident upload removes exactly one full-span
software payload movement and its nominal allocation per operation,
not the GPU copy. Two consecutive uploads remove 41,472,000 B of
explicit CPU-copy bytes for 2160×2400 and 134,217,728 B for 4096².
The evidence is path-selective; it is not a measurement of memory
bus traffic.

### Full Android Browser P03

The first candidate attempt and independent audit both exit 0 with
`PASS_EVIDENCE_GATES` under the original strict runner:
60+1+60 consecutive strictly monotonic producer frames;
Canvas input delivered=true, guest control delivered=false; 3/3
960×540 actual center/barcode checks pass. The whole-display queue
has 441 submit / 441 complete (not app FPS). Manual inspection shows
the original light phase1, blue-purple touch and dark-green phase3
scene and correct barcode; HOME shows the stock wallpaper, search
bar and navigation controls. Actual screenshot SHA-256:

| Capture | SHA-256 |
| --- | --- |
| phase1.png | `986ffea261825fc6e3335d762c90331f1a554a961e35a585c7e3d712a922f4c0` |
| touch.png | `bacbeb5e68e9293b1f014fdaf8410c47291d3a06287bb196ce920afc18a19e2f` |
| phase3.png | `12362cb055e9c8946a4a2278960d12b00ccda544370a3800b40043a350699ec0` |
| background.png | `4cafce2724ea908f2d0154c48489f6f76f930b57d627de7c878f6c483b185840` |

The wallpaper RGB region [96,108,864,459) has SHA-256
`ba9744dff27e872336212fdc232999933bda0d4d052095b7fd7fd8d6aca4c278`,
986 distinct colors, 0 black pixels: exact qualified Round 11
wallpaper region. Its timestamps and full screenshot SHA differ
as expected. The audit's whole-display counts do not substitute for
app frame presentation or sustained gameplay FPS.

### Native full-system P02 — not PASS

Both original historical qualified Round 7 image runner attempts
(ANGLE and qualified Zink, one each) exit 1 with
`NO_TOUCH_TARGET` and `SYSTEMUI_HEALTH` (unestablished subsequent
checkpoints). Each has 56 phase1 readback records rather than 60
and no phase2/3 app records. Both have 60 distinct probe-surface
GPU transfers and phase1 SurfaceFlinger desired/actual/ready
60/60/60. Neither has an observed SystemUI failure or restart:
boot and phase1 use one PID, then the runner does not establish
the remaining checkpoints. Phase1/end captures are retained;
touch/background/phase3 evidence is missing. Do not infer strict
producer completion, gameplay, FPS, or system health PASS from
60/60 transfer/present observations.

The qualified Round 11 baseline ANGLE and fixed Zink tests likewise
exit 1 for the same two blockers, with 55 phase1 records, 60 GPU
transfers and no observed SystemUI failure events. Thus this run
does not establish a new MMU-caused P02 regression, but equally
does not establish compatibility beyond the failing original
gate. No retries, log substitution or relaxed thresholds.

All 11 original standalone WebGPU probe suites exit 0 on the
candidate publish/module: NPOT, eight mips, Godot ES3, triangle fan,
facing, Godot WGSL, legacy luminance, sampler array, vertex attributes,
inspector and STK focused. Existing Round 11 short game evidence
is not claimed as freshly run for this revision.

### Native measured comparison (qualified baseline vs candidate)

The real Bionic fixture runs the same two host libraries and same
prebuilt CPU library. Three independent guests per variant and
backend; raw values are retained. An initial cold 512² image call
was notably slower (ANGLE median 1161→1950 µs, Zink 499→1339 µs).
To distinguish first-call setup and steady calls, the next fixed
fixture includes a visible 128² cold control, then tests 512²
and 2048² in the same context. All 12 warm-control runs exit 0,
with 8/8 independently sampled pixels per size. Median guest
synchronous API durations in microseconds (not completion/fps):

| Backend, size | Baseline image / subimage | Candidate image / subimage |
| --- | ---: | ---: |
| ANGLE 128² cold | 1000 / 59 | 1909 / 65 |
| ANGLE 512² warm | 203 / 177 | 195 / 149 |
| ANGLE 2048² warm | 2267 / 2704 | 2524 / 2852 |
| Zink 128² cold | 257 / 34 | 1131 / 35 |
| Zink 512² warm | 270 / 177 | 246 / 171 |
| Zink 2048² warm | 3666 / 3326 | 3737 / 3444 |

A separate diagnostic Native publish changes only the host lease
return to count bytes and whether it selects the lease. It selects
both image and subimage for 64 KiB and 1 MiB on both backends;
both 16 MiB operations decline the lease and retain the checked
copy. Both real diagnostic runs also exit 0. This confirms the
per-call software Guest→managed allocation/copy removal for the
selected sizes (not a promise of driver zero-copy). The diagnostic
timing is excluded from the table.

Median sampled peak process-tree RSS proxy (MiB) in the warm set:
ANGLE 176.5→175.9, Zink 187.8→176.8. The sampling interval was
10 ms, but these very short guests have only 14–18 samples each,
and sampling can miss a transient allocation. The original cold
set's 500 ms sampling was too sparse to infer a peak. RSS is not
physical unique memory; shared libraries/pages can be counted
multiple times.

Results show a small warmed selected-path benefit, a cold first
call cost and a measurable large fallback overhead in this set.
The latter is consistent with trying to pin a prefix before
contiguity fails; a simple future refinement is to reject Native
one-span requests larger than the known pool segment capacity
before scanning. Do not claim a universal Native speedup.

### Browser measured comparison (qualified baseline vs candidate)

A fresh uninstrumented candidate is compared against the frozen
qualified Round 11 publish on the same host, Chrome, actual AArch64
fixture, 0042 module and CPU archive. The final `perf-*` set is
interleaved baseline/candidate, 3 independent runs per variant/size;
all 12 exit 0 with the original strict pixel and limit checks.
Guest wall-time is measured around the synchronous command only,
not GPU latency or FPS. The arrays below preserve the observations
(subimage / full image in ms).

| Size, variant | Three subimage / image pairs | Median subimage / image |
| --- | --- | ---: |
| 2160×2400 baseline | 19/20, 20/21, 20/21 | 20 / 21 |
| 2160×2400 candidate | 20/20, 20/20, 21/20 | 20 / 20 |
| 4096² baseline | 59/46, 65/45, 74/46 | 65 / 46 |
| 4096² candidate | 74/48, 74/46, 67/48 | 74 / 48 |

| Size, variant | Whole-process-tree sampled peak RSS (MiB) | Median |
| --- | --- | ---: |
| 2160×2400 baseline | 1505.0, 1506.3, 1507.8 | 1506.3 |
| 2160×2400 candidate | 1474.4, 1475.7, 1474.3 | 1474.4 |
| 4096² baseline | 1892.8, 2006.4, 1876.6 | 1892.8 |
| 4096² candidate | 1810.2, 1807.7, 1806.9 | 1807.7 |

The measured sampled RSS proxy decreases by 31.9 / 85.1 MiB
respectively. This includes browser/worker/CLI process trees and
shared pages may be double-counted; samples are only every 500 ms
(16 or 19 samples per run). It is not a physical-memory or
allocation-trace measurement. The independently derived nominal
intermediate capacity (excluding guest source, GPU image, metadata,
allocator slack and runtime overhead) is
`3N + 2P → 2N + 2P`, with N logical input and P row-padded
mapped allocation. At 2160×2400 this is 103,987,200→83,251,200 B;
at 4096² it is 335,544,320→268,435,456 B. They are logical
capacity bounds, not simultaneous measured physical residency.

2160×2400 command time is effectively unchanged. The 4096²
subimage median is slower by 9 ms in this small sample, and image
by 2 ms. The pin/ownership/translation walk has a cost; an
eliminated memcpy does not imply lower latency. No speedup is
claimed for large Browser uploads. The tangible result is reduced
allocation/copy volume and observed RSS proxy.

The first serial script stopped after successful ES3 because its
strict Chrome-exclusivity check saw a retiring Chrome helper.
It touched no other process. The first comparison wrapper also
had a shell loop-variable collision, which attempted duplicate
scratch names; the unchanged runner failed at mkdir and did not
run those duplicate guests. Original successful leaf console logs,
script timestamps and failures remain; the final uniquely named
`perf-*` set is separate and the only source of the above
numerical comparison. No original gate was retried with weakened
criteria.

### Final closure

Two additional normal-use read-only/shared-across-VMA cases (one
per guest architecture) pass in a repeat of the complete Fiberish
test project: 2678 passed, 1 same skipped, 0 failed. The aggregate
six-project result with these test-only additions is 6107 passed,
1 skipped, 0 failed. Nine new MMU resident-test cases are included.
The tested production runtime source remains `c17ffccb`; subsequent
commits change only fixture/tests and this report.

No arbitrary external host backing is exposed to the guest; no
GL Map path, new Guest ABI, ASTC patch, scheduler or other backend
behavior is introduced. Cold, file/shared, unreadable/executable,
invalid span, COW alias, unsupported layout and noncontiguous
Native spans retain the checked path. Existing 64/16 MiB
bounds and 0040/0041/0042 behavior remain.

Qualified for coordinator review of phase 1 with the above
explicit Native P02 non-PASS and latency trade-offs; not an
unqualified performance or full-system PASS. All new raw evidence
is in a separate Round 12 scratch directory. Frozen Round 11
inputs and release module are unchanged; the heavy serial slot is
released after final checks.
