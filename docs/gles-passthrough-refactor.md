# GLES passthrough contract, transfer costs and unpack regression

Baseline: `dc51bcae5bdbfbef21204c7f6a5d71e3740346f6`. Independent
branch `refactor/gles-passthrough-contract`. Evidence lives in
`/private/tmp/podish-gles-contract.Gw7JFZ/` (not part of git). The Round9
0040 module and Round10 APK/image/evidence are inputs only. No change to
Core scheduling, Android image contents, guest capabilities, guest address
ownership, or ASTC functionality.

## 1. Named contract (mechanical)

`90ef5274` generates the C# and JS constants together via the existing
`graphics/generate.py` and `graphics/bridge/abi.py`. Core GLES opcodes are
the original ordered declarations in pinned `GLES3/gl3.h`, not a second
handwritten map. The PG adapter enum is read from `graphics/guest/transport.h`.
Numeric GL/EGL tokens come from the pinned GLES/EGL headers; the small
extension-token supplement names values already in use (including the
ANGLE context attributes checked against the pinned ANGLE header). A
separate Browser protocol group names its reserved client-array tag,
index-range query, async display op and word count. None is an extension
advertisement or export-policy change.

Reviewed inventory:

| Category | Location / action |
|---|---|
| Core GLES opcodes 64–309 | Native generated and handwritten dispatch, TF guards, host lookups, Browser dispatch/queries/mapping, JS CPU-upload arms: named from ordered header |
| PG EGL operations 1–21, 24–25 | Native enum assignments and Browser dispatch/display use C enum-derived names; pointer-return operations 22/23 retain existing generated ABI definitions |
| Ioctls and frame sizes | Existing 32/64 request constants unchanged; legacy IA-32 0xc0285047 named separately; extended 11 argument words shared; legacy 10-word total frame remains unchanged |
| GL/EGL tokens and masks | Types, formats, pixel store, buffer/texture/framebuffer targets, query names, sync statuses, GL/EGL errors, map/clear/sync/debug flags named; existing aliases remain where they explain the role |
| Internal protocol | Display-present-async ID 5 is not PG_DESTROY_SURFACE; index-range 1000 is not a guest op; client-array marker remains private worker metadata |
| Ordinary numbers | Counts/components, byte sizes, LE word positions, limits, versions, return booleans, object IDs, errno values in JS, VFS identity/mode/device ID, FourCC and pixel channel values are not GL tokens. Retained as such. Existing JS probe status enum and clocks/deadlines retained. |
| Cold ABI negotiation | Existing PG_PRESENT and EGL surface capability bits, legacy ABI branch, and mode booleans retain their exact existing values. These are not hot GL dispatch tokens. |

`GlesArgs` and `GuestMemory` were audited, not rewritten: scalar widening,
native pointer/size reads, sync tokens, output validity, optional outputs
and staging ownership have the same implementation. Native retains
64 MiB `GuestMemory.MaxTransfer`; Browser retains 64 MiB **only** for
positive-span CPU 2D image/subimage, and 16 MiB elsewhere. Native/Browser
backends retain all special handling, including 0040 uniform block
logical size, and the unsupported-function policy.

### Frozen ABI proof

Both generated ELF images and the generated Browser manifest/exports
are byte-identical to baseline (`before/` versus `after/`).
All 246 core and two extension signatures, parameter types and opcode
order are covered by the new frozen inventory digest test.
The generated native dispatch case bodies are byte-identical after
expanding the newly named constants; the generated C guest source is
byte-identical without normalization. The only old generated C# ABI
file difference is the additional named legacy ioctl. No exported
guest library/function, argument slot, word width, float/64-bit split,
pointer-output adapter or sync return encoding changed.

| Frozen item | SHA-256 |
|---|---|
| i386 ELF thunk | `c48597e0c624c4d8800836bf1c392035730091abe660d424c1545ef5f1c4b628` |
| AArch64 ELF thunk | `615d1d1a919a00e551dc68e4bc3a512134c7eab9913fa3f99f98eab431f52dbe` |
| All thunk signatures (canonical compact JSON) | `c077e9ac552c276572b4f366ef6608d10782e03671b40b233fc6d0501fccc004` |
| Browser 206-entry manifest | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |
| Browser exported GL symbol list | `5368577eb26531594dad0f846c01636637aaa766a445a4d8b0dc3bca6a3df53d` |

`python3 graphics/generate.py --check`, bridge Python 16/16,
Node 9/9 at this commit; fresh Browser Release publish exit 0. Initial
untrimmed `dotnet build` reached managed compile but failed at the
SQLite optional snapshot symbol link; preserved in `stage1-build.log`.
The original trimmed publish command succeeded without modifying SQLite.
Stage1 actual GLES3 wire, 2160×2400 and independent 4K-bound all pass;
unchanged strict padded fixture correctly remains RED. Follow-up
`83c3a575` teaches standalone runners to copy the new module and match
named diagnostic hooks without changing acceptance thresholds.

## 2. Avoid reply copies for proven input-only payloads

`56d36c51` is an independent transport-only change. The caller skips
`payload.set(staged)` for exactly six reviewed operations: the 2D and 3D
texture image/subimage pairs, BufferData, BufferSubData. In
`invokeGles`, these arms upload their staged bytes and return without
output payload. No allocation, dispatch, wait, timeout, result/status
handling or ANGLE upload behavior changes. All unknown, query,
input/output mixed, mappings (including flush/unmap), readback with
padding, delete/name handling, and private commands conservatively
retain old behavior. Null/offset-only operations send no payload anyway.
The mock exercises the real SAB command function and verifies exact
initial bytes, argument words, unchanged reply status/return, unchanged
input buffers and preserved response copies for output/mixed/default
operations; Node 10/10. The actual wire exercises real data rather than
the mock. The mock's initial harness-only unaligned Int32Array view
failure is retained (`stage2-node-first.log`); the test now uses the
same two-word bounded header view as production.

### Copy and memory model

For a tight RGBA8 CPU image of N bytes, the old path logically moves
N bytes guest→managed array, N managed→SAB, N SAB→ANGLE heap,
N ANGLE heap→mapped WebGPU staging, plus N SAB→managed reply.
Then ANGLE submits a GPU buffer-to-texture copy of the logical image.
The optimized path removes only the fifth CPU copy. These are software
payload byte counts (not measured DRAM traffic or GPU bus bytes).
Row pitch in GPU staging is aligned to 256; for 2160 RGBA8 it is 8704
rather than 8640 bytes, so the mapped allocation is 20,889,600 bytes
rather than 20,736,000. For 4096 it is already aligned.

| Image | N (bytes) | CPU payload copies baseline → new | CPU bytes baseline → new | Logical GPU image |
|---|---:|---:|---:|---:|
| 2160×2400 | 20,736,000 | 5 → 4 | 103,680,000 → 82,944,000 | 20,736,000 |
| 4096² | 67,108,864 | 5 → 4 | 335,544,320 → 268,435,456 | 67,108,864 |

No allocation is eliminated: managed, SAB, ANGLE heap and mapped
staging may overlap; guest source is separate. Their nominal payload
capacity proxy remains about 4N plus row-padding on the host (not
counting the guest, allocator growth, GPU backing, headers or possible
JS/runtime-specific copies). Consequently the improvement is less
memory traffic, not a promise of a smaller physical allocation peak.

### Measured real wire, same host/build/module

Stage1 and stage2 use the same fresh managed publish and fixed 0040
Wasm; only the copied probe JS differs. Three serial fresh Chrome/guest
runs per size and configuration, all exact 4/4 + 4/4 FBO corners
and successful raw returns, fence/present; 4K-bound includes
over-cap rejection and unchanged non-texture bound. Timing is guest
monotonic around raw PG call, not GPU completion or FPS. RSS sampled at
0.5 s from the invocation's process tree; shared pages can be counted
multiple times and transient peaks missed. Available host memory
varied (minimum sampled across these runs 38,535.6 MiB). No unique
physical-memory attribution or phone-pressure claim.

| Size | Stage | Subimage ms (3) | Image ms (3) | Sampled aggregate RSS peaks MiB (3) |
|---|---|---|---|---|
| 2160×2400 | stage1 | 24,24,25 | 25,27,27 | 1508.8,1509.1,1507.6 |
| 2160×2400 | stage2 | 19,20,19 | 20,21,20 | 1506.3,1505.0,1506.9 |
| 4096² | stage1 | 68,67,67 | 62,63,61 | 1983.7,1970.2,1925.8 |
| 4096² | stage2 | 51,52,52 | 47,45,43 | 1870.8,1886.0,1943.9 |

Medians: 24/27→19/20 ms (21%/26% lower); 67/62→52/45 ms
(22%/27% lower). Sampled median RSS 1508.8→1506.3 and
1970.2→1886.0 MiB. The latter is observed variability/crest reduction,
not an eliminated 84 MiB allocation or statistically established
physical-memory reduction. Raw evidence `stage{1,2}-*.log/.rss.csv/.exit`.

## 3. G15: padded unpack source addressing

`8bf68872` adds ANGLE patch 0041 after 0040. The old strict Round10
fixture is unmodified. Stage1 with exact 0040 module: raw upload
succeeds, error 0, padded 2×2 actual
`00000000,00000000,00000000,ff102030`, matched 0/4, exit 1.
The separate tight 4K checks remain positive. This reproduces the
historical first failure before applying 0041.

The source is five RGBA pixels per row, 24-byte stride with alignment
8, one row and pixel skipped. Logical source start is byte 28 and
end byte is 60. Managed `PixelBytes` already copies the checked full
60-byte span. JS uploads that same base and span to ANGLE heap.
ANGLE `TextureWgpu::setSubImageImpl` computes input row pitch,
depth pitch and skip via checked `computeRowDepthSkipBytes`, but
passed unadjusted pixels into `ImageHelper::stageTextureUpload`.
The latter's load function honors pitch, not skip. Relative to the
wrong base, the final fourth read is from offset 28; this explains
the exact observed zeros and first color.

0041 uses the already validated byte skip for non-null, nonempty CPU
sources, preserving row/depth pitch, output offsets, format conversion,
flush, and original checks. No pointer is added to a null source or a
PBO offset. No change to PBO handling (a separate incompletely supported
backend path), no stripping/repacking of game textures, no changed
range limit. Existing format/plumbing limitations remain out of scope.

The incremental rebuild clones the frozen clean 0040 object set and
source under the new evidence directory. Source diff is exactly
TextureWgpu.cpp; that object is freshly compiled with pinned
Emscripten 5.0.6, then module relinked using the original response
file, Dawn archives and exports. `git apply --check` and reverse
check pass; builder reverses 0041 first and applies it last.

| Actual test | 0040 | 0041 |
|---|---|---|
| Round10 strict 4K wire, same fixture | 0/4 padded, exit 1 | 4/4 padded `ff102030,ff405060,ff708090,ffa0b0c0`, exit 0 |
| Standalone padded CPU 2D image and subimage (4 distinct pixels each) | first pixel zero, exit 1 | 8 exact pixels, PASS |
| Standalone padded CPU 3D image and subimage (24-byte rows, 72-byte image, skip image/row/pixel, 204-byte span) | first pixel zero, exit 1 | 16 exact pixels, PASS |

Both tight 4K image/subimage remain exact and limit 67,108,864 inclusive.
Each padded/skip over-cap span 67,125,248 is returned -7 and
GL_OUT_OF_MEMORY; prior texture exact, ordinary BufferData over 16 MiB
rejected, real fence/present succeeds. Original 2160×2400 and ES3 wire
also pass with 0041. No claim of complete PBO/compressed formats
conformance.

## 4. Follow-up design (not implemented)

- **Bounded segmented texture upload:** could reduce transient staging
  capacity if a validated complete command is streamed in rows or slices.
  Requires keeping pixel-store state and destination lifetime stable,
  handling alignment/skip, compressed block and conversion semantics,
  and not partially redefining a texture on a failed later chunk.
  Multiple independent subimage calls are not an equivalent replacement
  for TexImage allocation/error atomicity. Do not simply exceed the
  existing logical span cap or weaken address validation. First profile
  real pressure and compare a bounded internal upload transaction, no ABI
  change.
- **Native direct mapping:** only consider an existing host-owned backing
  with validated matching guest mapping, ownership, range, pin/lease and
  guaranteed usage lifetime. A contiguous guest virtual address is not
  necessarily a contiguous host mapping; COW, unmap, fork, fd release
  and asynchronous GPU consumption must be respected. No arbitrary host
  pointer returned to guest, no arbitrary direct guest-memory import.
  Existing GPU-backed resources already use opaque lifetime-owned handles.
- **Browser reusable shared staging:** one bounded per-worker staging
  arena may amortize allocation costs if leased per outstanding request,
  not reused until completion, cleared for output where needed, and
  discarded with worker generation on timeout. JSPI and Wasm memory
  growth invalidate casual lifetime assumptions. Managed guest memory and
  ANGLE heaps remain distinct; a SAB pool is not zero-copy and may
  retain a costly 64 MiB high-water mark. Measure pressure before adding
  complexity. The six-command copy-elision is the simpler verified win.

## Runtime identity

| Artifact | SHA-256 |
|---|---|
| dotnet.native Wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Fiberish.Core Wasm | `8246fd870a23922f3640cb7a214e77346605b3395a9815390d63995db158b2b2` |
| Podish.Core Wasm | `15f9427f12ecafe00432515b3cf59f51f6cd5d1c1b5175aff9e015bdbaa100c9` |
| Podish.Browser Wasm | `bb89fab7c6ddf8fc8aeec7770a082783aa374e741570b9fc96ecc63b6f365e5c` |
| Podish.Browser R2R Wasm | `4f7bed102ca7093f3bbaf181ce90c0219fedde1acf446bcabc2f6c6d6a1949c5` |
| generated gles-contract.mjs | `0e871d369b70eece5fd326f4743a2a60e57d30f6f84184b9038c18c2447339aa` |
| optimized angle-webgpu-probe.mjs | `dfa36a639cd1f7f8521bdbf400d6652c0bb98b15b2ba24204780a97ee5e08e39` |
| angle-webgpu-gles.mjs | `dccc019b290b6a0dc4bb300dcc64b58a9de7e1458365934c68b9ccbcd97b2333` |
| angle-webgpu-display.mjs | `9d52a7d25fc95a77f8b181b077bf761a61f0712f5ab5c9052aa3ee467eedfd33` |
| ANGLE Wasm 0040 (frozen) | `d9fe9b3974a9049c255b2452dcd01ce1568ee7b4055155917cd3244181724eb4` |
| ANGLE Wasm 0041 (final) | `ea8a9620d4cd30827e5f4c3ac635dc7f3e7a6e4fc4f053ca9347433b6db5ce6c` |
| ANGLE module JS (unchanged) | `729c9b44580c8b104817c76d67d37fd5425a5a00d94e101c232e21261c74ca90` |
| Manifest (unchanged) | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |

Fresh trimmed browser publish uses the frozen Round9 SDK and AArch64
1.5m archive; stage2/3 replace only changed static JS and rebuilt module
on separate APFS clones of this fresh publish. The native Wasm digest
remains identical to Round10.

## 5. Browser acceptance

Final actual GLES3 guest wire exit 0, pixel `64,128,191,255`; original
UBO/reflection/query/sync/high-pointer controls unchanged. Strict
4K, 4K-bound, and 2160×2400 all exit 0 with exact corners and raw
bounds. These use newly compiled fixture executables and the actual
published Browser runtime.

All eleven standalone Chrome suites exit 0 serially on 0041:
NPOT (2), mip-eight (8), Godot ES3 (29 including both new padded
cases), triangle fan (4), facing (3), Godot WGSL (11), legacy
luminance (2), sampler array, vertex attributes, inspector smoke,
and STK focused (5). Logs and individual exit files:
`probes-final/`.

Original unchanged P03 runner `p03/`, first run exit 0 /
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`; unchanged independent
Round8 audit exit 0 / `PASS_EVIDENCE_GATES`. Strict 60+1+60 consecutive
monotonic producer samples; actual canvas touch delivered, no guest
control fallback; real HOME pause/stop and hot reentry. Exact 3/3
center/barcode QA, actual screenshots also independently reviewed.
Display queue submitted/completed 438/438 (not unique app frame FPS).

| Actual 960×540 checkpoint | SHA-256 |
|---|---|
| phase1 | `f57ead0cc31ed4cca33e86024b463f2783f4a7edd3b2b213f50e929b3b652639` |
| touch | `8a9fac864ba5e8dc5de4f01be28a5960cc6850f850f544c7715897e95e55b6a4` |
| HOME/background | `6db5cdc58f0fba9f9d21104c1afa2dd89c8b8c95cd5a0fd8e17800f06702ced6` |
| phase3 | `0a6a9be35551577d38a3eb86d9ed5590eecc878697bae519c895c5fa731000ee` |

Real HOME wallpaper is visibly intact. Same fixed crop
`[96,108,864,459)` as Round10: 0/269,568 completely black pixels,
986 distinct RGB colors, crop SHA-256
`ba9744dff27e872336212fdc232999933bda0d4d052095b7fd7fd8d6aca4c278`
exactly equals the Round10 stock HOME crop independently of timestamp
changes. No host background or synthetic replacement.

## 6. Host and Native regression

Full six .NET projects, fresh native dependencies: 6,098 pass, one
existing skip, zero failures. `browser-es3-net`: 25/25, including
all prior byte-span boundaries. Python: 229/229 (one new frozen ABI
test in addition to the 228 baseline), including GLES/Android/game
runners/LTP/Vulkan/bridge/scripts. Node frontend 10/10, touch queue
contract and generated Swift contract check pass. Individual exit
files under `final-dotnet/` and `final-unit/` all zero.

Fresh Native AArch64 3m JIT CLI publish and freshly generated guest
glue both exit 0. Native CPU library digest is identical to the
Round7 qualified 3m AArch64 artifact.

| Native runtime item | SHA-256 |
|---|---|
| Podish.Cli.dll | `4997c47d8832cbb7bba787c4bf51b9d574824a261d53a4f9c7afb52ff9062fff` |
| Podish.Core.dll | `8f610a7036fe20d73f1df54f6a348492ad66d4bea5161b1e46a2bd6204a99afa` |
| Fiberish.Core.dll | `bc5658b050ab4c89eb831bda9645cfe7103239df5cedbfecdedb1c3d40caf15f` |
| libfibercpu.dylib | `5a6a041ed18f1a8eac8db84c1e8f3b36b78d412b81985d611128d623560078d4` |

Native ANGLE actual Bionic headless exits 0: high-address ABI, shared
objects, threads, ES3 UBO/sampler/instanced draw, TF, reversed blit,
map/sync, glyph-alpha/mipmap/range and opaque-profile controls.

The first Zink headless attempt (retained `headless-zink.log`, exit 1)
selected the older Q03 archived framework `7eb6ffb8...`, which does
not advertise GLES3. This is an input selection error, not evidence of
a candidate ES3 regression; the same unchanged test is rerun with the
Round7 previously qualified Zink `6d744b393e6970d9c987157f4c75d3903a92ab5850f4787bab3a99b0169f6714`.
The KosmicKrisp and compositor digests match the Round7 artifacts.

The stale-input full-system Zink invocation was stopped explicitly by
terminating only its own disposable guest before BOOT_READY; the
runner records exit 1, no qualified P02 result. Correction to the
previously qualified Round7 framework gives headless exit 0, including
ES3 renderable mask 0x44, absent-TF fail-closed tests, high pointers,
UBO/sampler/instancing, maps/sync, and all real glyph texture controls.

### P02 strict unchanged Native gate — distinguish missing proof from regression

Two fixed historical Native images were used read-only, never edited:
Q03 image SHA-256
`694d26a93aaccb8fa9713a92f180d9bdc5f9524797f7b18f55889106697af3be`
and the previously qualified Round7 image layer
`359acc83e6913313e98d332c467f230c59b20a35403ce0d2c74d5cc52797d0fe`.
Original runner and guest script unchanged.

On Q03, both candidate backends reached focused and rendered phase1
with 60 real unique-size shared GPU transfers and 60 SF history rows,
but the app log began at seq5 (ANGLE retry seq6); it lacked the
mandatory `TOUCH_TARGET`. No fallback interaction or synthetic
coordinates permitted. Original gate failed at `NO_TOUCH_TARGET`.
SystemUI boot/phase1 PID was continuous, but full health is unestablished
since later checkpoints were not reached.

For attribution, a fresh `git archive dc51bcae` Native baseline publish
was built under this evidence root, using the same byte-identical CPU
library, same SDK and same Q03 image/ANGLE/compositor. Baseline also
failed the unchanged original gate with the exact missing first four
frames and TOUCH_TARGET (56 logged/60 GPU transfers; phase1 visible and
SF rows 60). Thus this specific missing-log blocker is demonstrably
not newly introduced by the refactor. It is **not** a P02 PASS and
does not prove absence of unrelated later lifecycle regressions.

| Q03 image trial | Exit | Logged phase1 | Shared GPU transfers / SF phase1 actual rows | Gate |
|---|---:|---:|---|---|
| `p02-angle` candidate first | 1 | 56 | 60 / 60 | NO_TOUCH_TARGET |
| `p02-angle-retry` candidate | 1 | 55 | 60 / 60 | NO_TOUCH_TARGET |
| `p02-zink-qualified` candidate, correct Zink | 1 | 56 | 60 / 60 | NO_TOUCH_TARGET |
| `p02-angle-baseline` exact dc51 | 1 | 56 | 60 / 60 | NO_TOUCH_TARGET |

Baseline native control `Podish.Core.dll` SHA
`a18f6a23be8276ba971cd49020fa437bd3375dd5e08cf0d9544052a9d8915848`;
`Podish.Cli.dll` SHA
`4939ef7ad1a878981e18c231b88cd491feffb148ffc85efa7737d46123866000`.

The qualified historical Round7 image is an additional independent
control, not a substitution for the failed Q03 image gate.
ANGLE Round7 reached actual touch/HOME/hot reentry and guest COMPLETE,
SystemUI health PASS (one continuous PID), 3/3 original center/barcode
QA and 121 probe transfers. All four real screenshots reviewed.
However, logs begin at seq3, so producer counts are **58+1+60**
rather than 60+1+60; strict runner exit 1. No producer count was
reconstructed from GPU submissions.

Round7 Zink reached focused phase1 with visibly correct last-frame
color/barcode, 60 GPU transfers and 60 SF actual-history rows.
Its app log starts at seq6 (55 consecutive observed from there,
not all 60); TOUCH_TARGET missing, strict exit 1. No later checkpoints
authorized. No additional retry or altered test was run.

| Round7 image trial | Strict producer count | Lifecycle | Pixel QA | SystemUI health | Exit |
|---|---|---|---|---|---:|
| ANGLE | 58+1+60, incomplete phase1 | complete | 3/3 PASS | PASS | 1 |
| qualified Zink | 55+0+0, incomplete phase1 | not established | phase1 visual only; no full gate | not established | 1 |

Native P02 strict gate therefore remains **not established in this
round**, on both backends. The exact Q03 baseline reproduces the
same ANGLE failure, and headless/texture and partial full-system
evidence is positive, but neither 60 GPU transfers nor successful
lifecycle on an incomplete-log trial is substituted for the strict
producer proof. Original first failures and all repeats retained;
no Android framework/logging/scheduler/runner workaround made.

Native host library identity: ANGLE libEGL
`f92a6b403e5c736b635afaf19ca97d6a205ee8bd59582c56338d85be05b955d8`,
libGLESv2 `f057bd5ddbb8938ad5fa147b912224c210deb5047814b5205c2c77315709e08a`;
qualified Zink `6d744b393e6970d9c987157f4c75d3903a92ab5850f4787bab3a99b0169f6714`;
KosmicKrisp `519503231ebd3690995742631306d919e6784a6dad37337834ccb7cc898442ed`;
compositor `9ba43bbc0ccee0ec68f8ea9fb934a352ae4f8af2aa7c46d5554c8b75d82e3cf4`.
Browser unchanged worker JS
`404ce49d9bb6b3b9a132c50a5717c641e1e7d1297a70d6186fb75e7bb6c79c9d`,
index.html `179e81eb2b0a75ff15841742bb5fb871daf6035537eda1be8900162a23922f99`.

## Disposition and coordination

Stage1 mechanical contract, stage2 narrow reply-copy optimization and
stage3 CPU padded unpack behavior fix delivered independently. 0040
logical uniform size preserved. Real Browser wire, 64 MiB inclusive
2D cap, other 16 MiB limit, padded RED→GREEN, original P03 real HOME and
all focused/unit suites pass on the tested configuration. Native
headless both qualified backends pass, P02 is explicitly incomplete
as above, and no full game-performance/compatibility claim is made.

Per coordinator's explicit scheduling instruction, the Godot, Luanti,
STK and SPD short Browser game regressions are deferred to the ASTC
combined final gate. None was launched in this branch; the waiting
queue was canceled before starting. No further whole-system test or
heavy compile after the Round7 serial Native trials. Own test
Chrome/guest/compilation processes all exited, verified and exclusive
slot immediately returned to ASTC coordination. 0042 and later remain
available to ASTC; this branch does not merge itself into main.

Final input rehash `final-input-sha.log` exit 0: both rootfs tars,
all three Browser image layers, image.json, both Native image layers,
all five fixed APKs, all three 0040 artifacts, pinned CPU archive,
qualified Zink/KosmicKrisp/compositor match their reference hashes.
Initial hash-verifier path error (base layer is named rootfs.tar,
not digest.tar) preserved in `final-input-sha-first.log`; not a
digest mismatch. No original evidence modified, no runtime binary,
APK, image, screenshot or private host path in git.
