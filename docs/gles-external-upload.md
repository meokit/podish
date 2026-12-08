# GLES call-scoped external upload source (Round 15)

Baseline: qualified Round 14/main `bee5f408`. This change removes
the **SAB → ANGLE Wasm heap** whole-payload allocation/copy for
a tightly bounded ordinary CPU 2D RGBA8 upload. It does not
change the Guest GLES/ioctl ABI, software MMU ownership, Native
backend, GL Map/readback, PBO/ASTC, or mapping of arbitrary host
memory. Scope: ANGLE 0045/private import/host-only transport
`9a7d513d`, independent actual validation fixture and transport
hot-path cleanup.

## Design conclusion

An ANGLE CPU pointer cannot represent a SAB reference. In particular,
`pixels == nullptr` has real allocation-only or invalid-subimage
semantics; a synthetic nonnull pointer, temporarily changed PBO
state or direct backend call without frontend validation would be
incorrect. This implementation instead passes an explicit **opaque
external source descriptor** with token and byte count. No pointer
to a Guest page, SAB, JS object or foreign allocation enters ANGLE.

The trusted Browser GPU worker already owns the staged SAB view from
the synchronous command. It registers a single-use call-scoped source
on its own ANGLE module, takes the new internal host entry, and clears
it in `finally`. The original CPU allocation/copy route remains
unchanged for unsupported cases and older modules. Other GLES calls
do not enter or await the external invocation path. A nested active
source invocation is refused; the token is never returned to Guest.

The host preflight checks the actual current valid context, locked
share-group state, texture implementation and existing subimage
format, exact source size/format/type, valid tight source pitch,
no PBO/unpack overrides, ordinary CPU 2D RGBA8, 4 KiB minimum and
64 MiB maximum padded staging. It never changes GL binding/context/
unpack state to satisfy the fast path. Eligibility rejection happens
before GL effects; the ordinary path still runs its own validation.

The host-only entry invokes the same ANGLE ES2/ES3 texture
validators, with a distinct explicit data-presence argument and
the standard checked image end-byte calculation. The external
case requires exact match with the bounded input size. The only
validator changes account for actual external data presence in
places that otherwise interpret a null CPU pointer; default
arguments retain all ordinary calls. It does not skip any
format, dimensions, texture allocation, immutable level, subregion,
PBO, robust/hardened or other existing checks. Capture-enabled or
skip-validation contexts retain the original path.

The new Context method uses the existing state synchronization.
Texture image/subimage operations preserve orphaning, initialization,
state descriptors, mip generation and notifications; explicit
backend methods pass the descriptor rather than a fake image pointer.
The WebGPU renderer rechecks the actual format, tight input and exact
aligned/padded destination layout before allocation, creates the same
mapped-at-creation bounded staging buffer and verifies write/mapped
state and allocation size. The private JS import validates the active
token, exact SAB view, single-use claim, typed mapped object, usage,
state, size, unmap callback list and full checked extent, then copies
the aligned payload or padded rows directly. Padding alone is zeroed.
The same ANGLE unmap, staging queue and GPU buffer-to-texture operation
follow. Neither the source nor the token survives the call; the
staged operation owns only the completed GPU buffer.

A host entry result 0 means untouched and permits original fallback.
Result 1 means the GL command was handled (including standard GL
validation/error); the command is never repeated. The JS helper claims
the source once, and any mapping/copy failure is an error, unmaps and
discards the staging update; no partial-write fallback is allowed.
The state and lifetime contract is explicit, not an arbitrary memory
mapping or a second Guest GL ABI.

## Byte movement model

For eligible resident uploads from Round 12 through 0044:
`Guest MMU → SAB → ANGLE heap → actual mapped range`, followed by
the GPU buffer-to-texture copy.

0045 removes the middle full payload allocation/copy:
`Guest MMU → SAB → actual WebGPU mapped range`, followed by the
same GPU transfer. It does not share the emulator's Wasm backing
across workers. An ordinary source that fails the resident lease may
still need the prior Guest→managed copy before SAB; eligibility
never promises every upload has two copies.

| Request | Round 14 CPU copies | Selected 0045 CPU copies | Avoided payload capacity |
| --- | ---: | ---: | ---: |
| 2160×2400 RGBA8 | 3 | 2 | 20,736,000 B |
| 4096² RGBA8 | 3 | 2 | 67,108,864 B |

Nominal intermediate capacity changes from `2N+P` to `N+P`,
where N is logical source length and P is the aligned mapped
allocation. At 2160×2400: 62,361,600→41,625,600 B;
at 4096²: 201,326,592→134,217,728 B. The guest source, GPU texture,
allocator slack and metadata are excluded. These are software
allocation/byte counts, not measured physical unique memory or
DRAM/GPU bus traffic.

## Focused validation and clean build

The new Node tests exercise the actual host dispatcher and linked
helper source, proving no ANGLE payload malloc for handled image
and subimage, untouched fallback, per-call cleanup including
exception, no repeated command after handled validation error or
claimed source failure, single-use exact aligned and pitched
mapped input, and rejected normal invalid source/mapping contracts.
All 17 frontend tests pass.

The clean ANGLE build succeeds (295 objects, the extra object is
the private host entry); the guest GLES command manifest is unchanged.
The independent real ES2/ES3 validation fixture was added without
changing the existing wire cases: valid aligned and padded uploads,
invalid border, negative and undefined mip level, out-of-bounds
subimage, original texture unchanged after errors, then successful
subimage with four correct corner pixels. Its first standalone
compile retained an unused test loader diagnostic warning-as-error;
the corrected build passes with exact missing-level GL error.
The same fixture passes against 0044 and 0045 during preflight,
and the diagnostic 0045 logs exactly four successful direct input
events for the four valid uploads (none for rejected calls).
The first real 2160 preflight reports two
`MAPPED_EXTERNAL bytes=20736000 allocation=20889600 rows=2400`
events and all strict pixel checks pass. Final fresh-publish gates
and uninstrumented measurement follow below.

## Exact release identity and completed gates

The fresh Browser publish is used for both modules (0044 fallback
and 0045 private entry). The frozen Native CLI is used only to
import guest scratch images; Native production code is unchanged.
The uninstrumented release identities are:

| Artifact | SHA-256 |
| --- | --- |
| Browser dotnet.native.wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Browser Fiberish.Core.wasm | `ff91d29b0cf71472bb78a473db60a7d5a78e55df0a0877e9860d90ece655c02b` |
| Browser Podish.Browser.wasm | `505d310722fa3d2bd70040db1858914a9aeb4c5adc65190a2c10f6e6a43873` |
| Browser Podish.Browser.r2r.wasm | `95a7e562c8762a31249cd0c039a01063bd25c51c63258b0c406740fd1220923b` |
| 0045 angle-webgpu.wasm | `e2a18cc2bdd0478693dd003337fb64a64f42d3ed7b8728bad6f87fd1f19de7e6` |
| 0045 angle-webgpu.mjs | `93c2440de4a9db14c4b879e7275e9875abeeb88b005045048e539cf643d9b0b4` |
| gles-commands.mjs (unchanged Guest manifest) | `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c` |
| angle-webgpu-probe.mjs | `228507372a56315c538c6c737c4ef724ba7df10e2af87f140414a275081b2d1b` |
| podish-worker.mjs | `faf2539217c1c0f28d5881b77afa7943d21033f140c9f98d694362805958af39` |
| angle-webgpu-gles.mjs | `cb883b42c2fe0638690288631b759394d589dc9f3aeaa2b7dda4f910821ea73e` |

Six .NET projects: 6108 passed, 1 existing skipped, 0 failed.
Independent 33 managed ES3 wire checks, seven Python suites
(229 tests), 17 Node tests and touch queue/Swift/ABI/generator
checks all pass. Fresh actual Browser ES3 wire and all 28 ASTC
reference/CPU/PBO/layered/mutable/4K checks pass. Actual ASTC
4K 4×4 image/subimage 34.240/19.580 ms, 8×8 5.645/5.200 ms.
The fresh baseline and candidate public ES2/ES3 validation fixture
each exit 0, proving exact GL errors and unchanged/updated pixels.

The first serial comparison script stopped after a successful
sample because a Chrome helper had not yet retired within the
strict process-exclusivity wait. No process was touched; after
the environment became idle, the remaining samples continued
under their original unique names, with a bounded longer
retirement wait. Original successful evidence and exit-99
interlock log remain; no product gate or recorded sample was
overwritten or relaxed.

## Actual large-texture path and measured comparison

All 12 original uninstrumented real wire trials (three alternating
independent runs for each module and size) exit 0, using the same
fresh Browser site and runtime, guest fixture, CPU archive, host
and Chrome. Only 0044 versus 0045 ANGLE differs. Both large image
and subimage retain four exact corner pixels, zero GL error and
raw success. The original padded ES3 sample remains 4/4; overcap
image and subimage remain -E2BIG for 67,125,248 B.

A separate diagnostic module with unchanged Wasm logs only byte
lengths and row counts, never pointers or data. It proves:
- 2160×2400: both operations use
  `MAPPED_EXTERNAL bytes=20736000 allocation=20889600 rows=2400`.
- 4096²: both use
  `MAPPED_EXTERNAL bytes=67108864 allocation=67108864 rows=4096`.
- Neither large operation enters the old Wasm shadow, 0043 aligned
  heap source, or 0044 pitched heap source. Small and padded
  controls retain 256/512 B shadow as before.
- The separate ES2/ES3 validation fixture logs exactly four
  valid external events; the rejected public GL calls do not
  obtain a mapped stage or alter the existing texture.
  All three diagnostic fixtures pass.
Diagnostic outputs do not enter timing samples.

| Size / variant | Three subimage/image pairs (ms) | Median |
| --- | --- | ---: |
| 2160×2400 0044 | 18/19, 19/20, 19/20 | 19 / 20 |
| 2160×2400 0045 | 18/19, 17/19, 17/19 | 17 / 19 |
| 4096² 0044 | 71/47, 70/46, 70/47 | 70 / 47 |
| 4096² 0045 | 66/46, 45/41, 64/46 | 64 / 46 |

| Size / variant | Sampled process-tree peak RSS (MiB) | Median |
| --- | --- | ---: |
| 2160×2400 0044 | 1460.4, 1462.1, 1459.0 | 1460.4 |
| 2160×2400 0045 | 1438.5, 1441.6, 1445.0 | 1441.6 |
| 4096² 0044 | 1743.3, 1745.3, 1745.2 | 1745.2 |
| 4096² 0045 | 1685.4, 1682.5, 1756.1 | 1685.4 |

The sampled RSS proxy median falls 18.8 / 59.8 MiB, with a
candidate 4K higher-peak observation retained. Synchronous API
median changes 19/20→17/19 ms and 70/47→64/46 ms. This is a small
sample, not a universal speedup. The 500 ms process-tree monitor
has 16/19 samples per run and can double-count shared pages or miss
transients. Neither RSS nor wall command time measures physical
unique memory, GPU completion or app FPS.

An additional combined diagnostic scratch site (separately instrumented
worker and unchanged 0045 Wasm) confirms the complete two-copy path,
not only renderer selection. Both real large fixtures exit 0:
- 2160×2400, each image/subimage: `MMU_RESIDENT_COPY bytes=20736000
  segments=5`, `MAPPED_EXTERNAL bytes=20736000 allocation=20889600
  rows=2400`, `ANGLE_EXTERNAL_NO_HEAP bytes=20736000`.
- 4096², each image/subimage: `MMU_RESIDENT_COPY bytes=67108864
  segments=17`, `MAPPED_EXTERNAL bytes=67108864 allocation=67108864
  rows=4096`, `ANGLE_EXTERNAL_NO_HEAP bytes=67108864`.
These diagnostics log no addresses or contents. They establish actual
resident MMU→SAB followed by direct external-source→mapped copy and
no intermediate ANGLE payload allocation.

All 11 original standalone WebGPU suites pass with the exact
0045 publish/module. Native is unchanged; the earlier strict P02
non-PASS is retained without rerunning or loosening it.

## Full Android P03

First candidate original runner and independent audit each exit 1.
The 960×540 phase1 capture has correct center/barcode and
60 consecutive, strictly monotonic phase1 producer records;
whole-display queue 186/186 and phase1 actual/desired/ready 60/60/60.
The guest logs `TOUCH_CANVAS_UNDELIVERED`; phase2/3 actual touch,
life cycle and images are missing. The phase1 and end screenshots
were manually inspected and show the same correct phase1 frame,
not a graphical corruption or black desktop. No claim that this
first attempt passes; no actual touch delivery means full-system
compatibility is not established. No ANGLE runtime or WebGPU
validation failure was observed in this trial. One independent
same-release retry uses the same original runner and audit;
the first failure is retained.

The single bounded retry and its independent audit each exit 0,
`PASS_EVIDENCE_GATES`, using identical uninstrumented release
runtime and 0045 module. It establishes consecutive strictly
monotonic 60+1+60 producer frames, actual Canvas input delivered=true
and guest control delivered=false, 3/3 exact 960×540 center/barcode
captures, whole-display queue 464/464 (not app FPS). No threshold
was changed. The four real captures were manually checked and
show expected scenes and stock HOME.

| Retry capture | SHA-256 |
| --- | --- |
| phase1.png | `69120c4ea2a3169e65b2cc110091aa4d8536f7b68cecbb51dd2bbeff1bbcf879` |
| touch.png | `3ddb614cf9ea5d22ab4050e3c3edd12e46b0b94f5b0dd978ccc6bec4275d78be` |
| phase3.png | `29a44745716d749767fd681f2978cbc7df5b5737d8371860709c53a68eace65c` |
| background.png | `6f35c119d8762e2bb4d972d0d425fffb3530759df4d82228ec0a5989543a28aa` |

The HOME RGB region [96,108,864,459) SHA-256 is
`ba9744dff27e872336212fdc232999933bda0d4d052095b7fd7fd8d6aca4c278`,
986 distinct colors and zero black pixels, exact earlier qualified
region. The first touch-undelivered failure remains part of the
evidence; a subsequently passing retry does not retroactively
make it a pass or establish the cause of its input failure.

## Disposition

The fixed assets, prior 0044 module and Round 14 runtime, plus new
release runtime hash checks all pass. All other original gates
are retained, no binary committed, and all test/build processes
are finished before releasing the exclusive slot. Coordinator
review is required before integration.

The remaining resident path is two CPU copies, Guest MMU→SAB and
SAB→WebGPU mapped range. A further one-copy architecture needs a
separate approved design for a safely shared MMU-owned backing
between the CPU and GPU worker. The current change neither shares
the emulator's entire heap nor maps a foreign JS ArrayBuffer as
a CPU pointer. Existing AnonVma/AddressSpace/BackingPageHandle and
HostPageRef lifetimes remain unchanged.
