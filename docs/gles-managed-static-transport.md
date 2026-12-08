# Managed Browser GLES static transport (Round 19)

Baseline: `6fb9d41b`, the Round 18 host-only full-export qualification.
The goal for this round is an opt-in actual Guest transport, not a
production switch or a new Guest ABI. There is no new ANGLE patch,
GPU capability, Native driver change, or MMU resident-lease extension.

## 1. Make the existing checked ioctl resumable

Commit `ce8bdf7d` changes the managed GLES session dispatch and compound
operations to explicit `ValueTask` state machines. The old Worker calls
and resident upload path still complete synchronously. The wire arguments
are captured into an owned array; the old stack-allocated data is no
longer retained across potential asynchronous boundaries. Each command
retains its existing argument, source, output, pixel-store, PBO, mapping,
transfer cap, and context-specific validation. Image import retains its
gralloc file before dispatch; failed mapping allocation and image import
have corresponding cleanup.

A fresh ordinary Worker publish passed actual AArch64 ES3 wire,
2160×2400, 4096² including the exact 64 MiB tight and padded/bounds
fixtures, ES2/3 upload validation, and ASTC LDR 28-format/large/PBO
fixtures. The independent sessions/map/close fixture added for stage 2
also passes on this ordinary publish. This is the equivalence evidence
for the marshalling path, not a claim that all Android admission gates
passed.

## 2. Explicitly selected linked backend

Build the same full namespaced ANGLE exports as Round 18, with
`PodishAngleStaticExports=true` and the pinned static archive. Select
`angleStatic=1` on the hardware display page URL; the UI propagates the
opt-in to its own emulator Worker. Missing linked exports refuse the
explicit selection, rather than silently starting another backend.
Without this option the original nested Worker transport (0045) is
used. The Native transport is not changed.

- The trusted browser registration creates one transport and configures
  the existing cooperative scheduler entry. Both character devices
  implement the existing `ICooperativeHostIoctl` capability only in
  this selection. The ordinary device registration remains unchanged.
- The managed transaction gate spans **all** validation queries, state
  changes and payload marshalling of a compound ioctl. The host actor
  also serializes production EGL/GLES/WebGPU calls across its contexts;
  no replay of a pending native call. All potentially suspending native
  operations start on a later host Promise turn, outside an active
  managed/guest CPU stack. A qualified, already-current `glGetError`
  can return synchronously through the namespaced native export.
- The fixed wire packet is captured before the first await. Managed
  calls check task retirement, CPU ownership and the same live address
  space before further Guest memory access. Trusted staging arrays are
  pinned until actual host completion. JS validates each staging span
  and snapshots it into JS-owned storage; output copy-back uses the
  refreshed linear-memory view. Input-only commands omit copy-back.
  These are **not** Guest addresses passed to native ANGLE.
- The scheduler retains the open-file description throughout real
  host completion. VFS synchronous Release schedules counted cleanup
  under the scheduler-wide completion context, including implicit
  session/image/context/surface and gralloc cleanup. Shared buffers
  keep their file references; GPU buffer mapping remains Guest-owned
  staging, not a native pointer exposed to Guest. Fence FD allocation
  and checked Guest publication are done together without a suspension.
- Fence submission and retirement are separate. In the linked Worker,
  actual WebGPU retirement uses a Promise, not a timer poll or a control
  SAB. A scheduler-owned outstanding operation tracks retirement even
  if the owning Guest exits. `glFinish` releases the compound gate
  after submission, then awaits real retirement without dispatching a
  second copy of the call. A force-stop stops Guest instruction dispatch
  but drains all in-flight host results and cleanup.
- A host result rejection fails closed; output is not published. A
  failed linked module cannot be reused by a following Guest in that
  Worker. A catastrophic scheduler pump exception also stops Guest
  execution, drains scheduler-owned completion callbacks, and then
  runs teardown. If that drain cannot be established, return to
  container teardown is refused: the browser owner must discard the
  Worker. No timeout is treated as a proof of native/GPU retirement.

### Lifecycle qualification

The new AArch64 fixture opens independent ES2 and ES3 sessions on two
Guest threads, checks distinct pixels, GL buffer map/read/write/unmap
and pointer-query equivalence, queue retirement and dup/close. It
leaves live mappings and EGL objects on one final close, then verifies
the surviving session still renders. It tests the same wire on default
Worker and linked transport.

A second test uses an ordinary real fence submission, delivers the
existing browser stop control packet while its result is pending,
then observes true retirement, host drain, and forced exit 1 (no
successful Guest marker). A third rejects a **completed real** readback
result in a private copied test site; Guest output remains unchanged,
the expected GL error is reported, and the failed transport closes
without reuse. Another copied-site test injects a one-time host pump
rejection while real retirement is outstanding and verifies that the
exception is reported only after retirement and host drain. The
injection code is test-only; no diagnostic switch is added to the
production Worker. This is not a physical device-loss stress test.

The first linked candidate used timer polling for GPU fences. Source
review found that timer advancement stops during cooperative shutdown;
a pending glFinish could therefore strand the drain. It was replaced
with actual Promise completion before testing forced stop. The
subsequent host-pump failure audit also identified the need to drain on
an exceptional exit, not only on normal stop.

## 3. Android admission limitations

The fixed-image default Worker P03 runner and unchanged strict auditor
were run twice against the fresh stage-1 publish, with the same frozen
0045 module and original APK/image. Both runs achieved the strict
consecutive monotonic producer counts **60+1+60** and the expected
surface history/retirement, returned HOME with the launcher and
non-black original wallpaper (verified in both captures). Neither is a
full P03 PASS:

| Trial | Phase 1 | Touch | Phase 3 | Overall |
| --- | --- | --- | --- | --- |
| Initial | Center correct; barcode failed | Pixel gate passed but Canvas input not delivered; Guest control delivered | Exact pixel gate passed | FAIL |
| One bounded retry | Exact pixel gate passed | Real Canvas input delivered; Guest control not delivered; strict touch capture geometry/pixel gate unavailable | Exact pixel gate passed | FAIL |

The initial evidence auditor reported runner failure, actual Canvas
input gate and phase-1 pixel gate. The retry auditor reported runner
failure, touch exact geometry/hash and touch pixel gate. The results
are not combined into a synthetic PASS; no gate was changed and no
third attempt was made. Whole-display submit/complete counts are not
app FPS. This evidence does not establish a complete Android admission
PASS or rule out an impact from the marshalling refactor. The linked
transport remains opt-in; full static Android P03/P02 were not run.
Historical Native P02 non-PASS evidence is unchanged, not converted to
a PASS by this round.

## 4. Copy accounting and the remaining MMU gate

The verified linked path is a correctness/lifecycle fallback, not the
desired upload optimization. For an eligible 0045 Worker RGBA8 upload
using the existing resident path, the two full CPU copies remain
Guest backing → transport SAB → actual mapped WebGPU staging. In the
new linked fallback there is no texture SAB intermediary, but there
are **four** copies: Guest → managed owned payload → JS-owned snapshot
→ native ANGLE heap allocation → actual mapped staging. GPU upload is
separate. Static linking alone is not equivalent to zero-copy.

For tight 2160×2400 and 4096² payloads, the logical CPU copy traffic
(excluding destination row padding and GPU copy) is:

| Payload | 0045 Worker/resident | Linked checked fallback |
| --- | ---: | ---: |
| 2160×2400 RGBA8 (20,736,000 B) | 41,472,000 B | 82,944,000 B |
| 4096² RGBA8 (67,108,864 B) | 134,217,728 B | 268,435,456 B |

The linked fallback may simultaneously own managed, JS, ANGLE and
mapped staging allocations, versus SAB plus mapped range in the
eligible Worker path; neither is a measurement of physical RAM.

Three interleaved actual-wire trials per combination used the **same
linked publish** (`static-sealed-publish`), selecting the original
nested Worker or linked transport. All 12 exited successfully and
matched the exact image/subimage pixels. Times are the Guest API
fixture's elapsed milliseconds, not GPU completion latency or FPS.
The 4096² trial is the tight/bound fixture. The final FD-publication
tightening does not change either texture upload path.

| Case | Worker subimage / image ms | Linked subimage / image ms |
| --- | --- | --- |
| 2160×2400 | 15,15,16 / 16,17,17 | 13,13,13 / 6,6,6 |
| 4096² | 43,44,43 / 42,40,40 | 59,60,58 / 46,50,49 |

Sampled peak sum of owned Chrome-process RSS (MiB, 50 ms requested
sampling interval):

| Case | Worker samples | Linked samples |
| --- | --- | --- |
| 2160×2400 | 1366,1366,1369 | 1474,1431,1456 |
| 4096² | 1704,1758,1598 | 1735,1670,1791 |

The process counts varied from 10 to 13; this proxy can double-count
shared pages and does not account for system GPU/driver memory.
Small samples need not show the same timing direction at both
sizes; the linked fallback is not a demonstrated memory or large
upload performance win. For reproduction, the evidence includes
`measure-chrome.py`, interleaved runner script and all raw logs/JSON.

The useful next step is to eliminate the two snapshot/ANGLE allocation
copies for a trusted pinned *managed* tight input; even that would only
reach two copies, not one. The actual resident lease is more constrained:
`GuestMemory.ResidentInput` is explicitly synchronous and must be
released before returning to the Guest scheduler. Pinning an MMU
backing page protects its allocation lifetime, not concurrent Guest
mapping/content semantics. It cannot legally be held across a
potentially suspended native invocation under the current contract.

The one-copy design requires a separate qualification of the native
WebGPU upload's final synchronous mapped-range writer as a callback
boundary: on the scheduler owner, with Guest execution quiescent,
revalidate the originating task, address space, span and permissions,
borrow only the required current resident segments, synchronously
consume them within that actual owned mapped range, and release before
leaving that window. If preconditions fail, use the existing checked
copy path before a call commits (never replay a partially executed GL
call). Also qualify the C++ JSPI → JS → managed callback boundary and
memory-growth behavior independently. No new ABI, raw guest-provided
host address, fabricated pointer or unverified asynchronous borrow
implements that strategy in this round.

## 5. Reproduction and evidence

Use the same pinned SDK, CPU and ANGLE archive as Round 18, generate the
static bindings with the unchanged generator, and publish both opt-in
linked and ordinary builds. For a true wire test, pass the linked
publish and unchanged module manifest to the original runner:

```sh
GLES_STATIC_ANGLE=1 tests/gles/run-browser-godot-es3-wire.sh \
    "$cli" "$linked_wwwroot" "$module_0045" "$new_scratch" godot-es3
# Each case uses a different new scratch directory.
# Other cases: static-lifecycle, static-stop, static-error,
# static-pump-error, large-texture, large-texture-4k,
# large-texture-4k-bound, external-upload-validation.
```

ASTC uses `tests/gles/astc-ldr/run-browser-guest.sh` with the same
opt-in environment. Default wire uses the same runner without the
flag. The lifecycle failure/stop tests instrument only their copied
published Worker. The local evidence directory is
`podish-managed-gles-round19.zYASPY`; earlier rounds' evidence is
unaltered.

| Artifact | SHA-256 |
| --- | --- |
| Pinned ANGLE static archive (0045) | `eb2e873f0b6db1691a0b6591a6a43d5a01414b7f824f93c40c6918d43cf54244` |
| Pinned AArch64 CPU archive | `61556427ca986f4ba091e203b9a7212106deac1bf59295d17753ce210cb6cbca` |
| Original Worker ANGLE Wasm (0045) | `e2a18cc2bdd0478693dd003337fb64a64f42d3ed7b8728bad6f87fd1f19de7e6` |
| Linked native Wasm (identical to Round 18) | `76ca50089f88f91d6be678c4bcc831109cbf8d7551e84d9b088c3dd004ccbb13` |
| Linked native JS | `f7581a570168e56049b546c1a69e2bccd8ce31a51a237c97e51f21a5d24de6ea` |
| Linked final managed Browser Wasm | `f3195356e35c04ffd52ad39197644075f2022fd4c0aa69a2ee9d81eb60c7830a` |
| Linked final Browser R2R Wasm | `1ca4191b01ed04ae9aa34efb0794a7121ba54b435b27bf38c3d1dab6f48598c8` |
| Linked final managed Fiberish.Core Wasm | `ab98f9e617aa6bf6127abdea88d2cdd4fd619acda5e3c77996fc237e408d150c` |
| Linked final managed Podish.Core Wasm | `575b6b1c0982fcae23634fea43bb2fde74d3e198b2b5e3e270257ecd48f93672` |
| Linked performance managed Browser Wasm (before FD-publication tightening) | `006cf85c09fbd2fdfcabf9f4d785f413665ca002ff32257101fb567de0513803` |
| Fresh default native Wasm (identical to earlier default) | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Fresh default native JS | `8140117127eea7574c4a627b9d99e8daf641ddfca2ce202070b8f2d654430462` |
| Fresh default managed Browser Wasm | `03340553b09409dccfa1869cf157b8234d8d9f885ba5349f72800aaae83581b3` |
| Fresh default managed Fiberish.Core Wasm | `cfafc9058d6b42c83f1eed6bb03f731da7c5f619afc973b9998887a978c1eaaf` |
| Fresh default managed Podish.Core Wasm | `27cf5438e8440070f3f83b29c3e2b8403e554314444dd722ff295a4fb470aad0` |
| Stage-1 P03 managed Browser Wasm | `448c7c70d3eb2ce340a60ef34a504ae527ce00fbd064f4d1585415b95f86ff3a` |

The final linked and default native Wasm hashes match their earlier
qualified counterparts. The actual changes are managed marshalling
and host JS/scheduler selection, not a rebuilt ANGLE or Guest library.

### Final validation ledger

| Gate | Result |
| --- | --- |
| Fresh linked publish, actual AArch64 ES3 and ES2/3 validation | PASS, exact ES3 pixel 64,128,191,255 |
| Linked 2160×2400, 4096² tight/bound, padded unpack and unchanged caps | PASS |
| Linked ASTC LDR 28 formats, NPOT/layered/mutable, 4K, PBO and reference pixels | PASS |
| Actual independent sessions, GL map/unmap, dup/close | PASS (linked and default) |
| Actual fence forced-stop and exceptional pump-drain | PASS (expected forced exit 1 and no Guest success marker) |
| Real readback result rejection, unchanged Guest destination, GL error | PASS |
| Fresh ordinary publish, actual ES3/lifecycle/4K padded and negative upload wire | PASS |
| Three interleaved repetitions of each size and transport | 12/12 PASS |
| Original standalone WebGPU suites (NPOT, mip-eight, ES3, triangle fan, facing, WGSL, legacy luminance, sampler array, vertex attributes, inspector, STK-focused) | 11/11 PASS |
| Six .NET test projects | 6108 passed, 1 existing skip |
| Round 8 positive/zero futex wake regression | 4/4 PASS |
| Browser ES3 .NET harness | PASS |
| Frontend Node tests / touch queue | 22/22 / PASS |
| Python suites including GLES ABI | 230/230 PASS |
| Generated GLES contract and ANGLE manifest dispatch | PASS |
| Default strict P03, first attempt and bounded retry | **Both non-PASS**, see section 3 |
| Full static Android P03, Native P02 and games | Not run in this stage |

The initial managed compilation failed on the probe's inherited Create
method colliding with the display operation constant; the qualified
build uses the explicitly named operation. The first manifest harness
invocation omitted its required manifest path; the unchanged harness
passes with the correct generated manifest. Both failures are
preserved in the local evidence. No input, pixel, size, error or
lifecycle gate was relaxed. The final static publication re-ran all
wire and lifecycle cases after tightening FD allocation/publication.
