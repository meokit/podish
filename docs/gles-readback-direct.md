# Direct WebGPU mapped readback into the existing transport output (0050)

> Historical qualification at `58ce318e`. Mode selectors and build
> commands below describe that archived stage. Current Browser builds
> use [the single Shared Sync transport](gles-browser-sync-only.md).

Baseline: `f7a985b2`. This first readback step does not extend the
external-read BackingRunLease to writes. It uses the established
ReadPixels return payload; no guest ABI, scheduler, MMU, resource
ownership, GLES validation or transfer-limit change.

## Route and constraints

The transport still owns and initializes its native ANGLE output allocation.
The normal GL_ReadPixels call performs all existing GLES validation, framebuffer
synchronization, clipping/pack calculations, GPU copy and MapRead.
For a full byte-identical tight RGBA8 destination of 256 KiB–16 MiB,
a call-scoped host-only slot can replace the final C++ packing copy.
The existing native allocation pointer is an identity check, not an
invented pointer or Guest address. The helper takes only the actual
temporary native GPUBuffer handle, verifies the byte-identical format,
identity rotation, dimensions, pitch, complete output coverage, map
state/usage/size and empty Emdawn unmap callback list; the JS slot
checks the exact destination identity and response length. GPU pitch
padding and reversed rows are supported without an intermediate array.
The mapped range is consumed synchronously, then the native buffer is
unmapped. The JS slot is removed in finally. A failed map attempt never
replays; the transport returns failure, leaving Guest output unchanged
through its existing checked error path. Untouched refusal, older
modules, clipped or padded destinations, conversions and other callers
keep the former native packing and preservation behavior.

The 16 MiB nontexture cap and original initialized native payload
remain. This is not a new mapping interface or direct Guest write.

| Full tight ReadPixels | Previously | 0050 |
| --- | ---: | ---: |
| Texture to MAP_READ buffer GPU copy | 1 | 1 |
| Actual mapped range to response SAB | 3 CPU copies | 1 CPU copy |
| SAB to managed to Guest | 2 CPU copies | 2 CPU copies |
| Total CPU return copies | 5 | 3 |
| Original destination preservation (pre-call) | 3 | 3 |

The native allocation still exists for safe fallback. The direct case
avoids the Emdawn read shadow allocation and both intermediate writes
on the return path; no calibrated physical-memory claim is made.
Small readbacks, MapBufferRange and PBO pack output are unchanged
(the latter is not implemented by the pinned backend). No new
asynchronous readback scheduling is asserted.

## Actual AArch64 wire and controlled benchmark

The strict musl Guest fixture reads a nonuniform RGBA8 image at
1024x1024 (4 MiB, aligned GPU pitch) and 1000x1024 (4096000 bytes,
padded GPU pitch). It compares every pixel, checks surrounding guards,
checks a clipped-left read and preserves explicit GL_PACK_ROW_LENGTH,
GL_PACK_SKIP_ROWS and GL_PACK_SKIP_PIXELS gaps. The diagnostic staged
site (same Wasm, only JS trace gate enabled) recorded exactly six direct
mapped deliveries, three of each size, and none for the clipped/padded
destinations. The diagnostic run passed; its timing is excluded.

Same runtime/site and exact Guest fixture, three interleaved browser
runs per arm, each with three reads per width. All six runs exited
zero. Host/Guest elapsed ioctl time, including readback synchronization
and transport, not a separate GPU bandwidth measurement:

| Size | 0049 median (9 samples) | 0050 median (9 samples) | 0049 warm (6) | 0050 warm (6) |
| --- | ---: | ---: | ---: | ---: |
| 1024x1024 | 8.649 ms | 7.966 ms | 7.826 ms | 7.498 ms |
| 1000x1024 | 7.065 ms | 6.760 ms | 6.915 ms | 6.550 ms |

Warm excludes the first read of each width in each run; raw samples
are preserved in `bench-summary.json`. Both arms use the current JS
driver, with the old module simply not calling the new native helper.
First fixture compile failed on unused loader functions; corrected.
Two subsequent preliminary runs passed all pixel checks but failed at
an incorrect surface-destroy opcode. Both failures are retained, the
fixture now uses the existing DestroySurface opcode, and the six
controlled runs plus diagnostic and ordinary Worker control passed.

Only the changed ANGLE translation unit was compiled against a private
clone of the already-qualified 0049 graph, then the full module was
relinked. The staged published site copies the previous fresh shared
runtime and only replaces the raw GLES JS driver. No fresh .NET publish
or full system gate is claimed for this JS/native-only phase.

- Wasm 0050: `a70ba7b71589588b4d3f9e7403ad983a4fd9d7ec56bac1b987db23c8f7827978`
- JS 0050: `ac1ad661173d224adef1345eea042431ef6189b3dc2b044457b7bdd82357d863`
- GLES manifest (unchanged): `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c`
- Native runtime: `edec489d261cfab4199f4b21dd9b3809b6f3093211618c3ea881bca105b3f022`
- R2R runtime: `c9aa30492d4468d2cbe7682eceed5cc95fca9af41ec522265c24d86e6a5504a7`

Evidence: `podish-readback-direct.Hg36y6/`.

## Next: one-copy destination and async GPU wait

A pinned external-read run is insufficient for asynchronous external
writes. The existing physical reference preserves backing lifetime,
not logical write ownership across fork/COW, mapping changes or task
retirement. An output operation must establish the same checked write
semantics as CopyToUser; merely changing the permission bit on the
input pin would not do so.

A bounded two-phase transaction is a candidate: retain the real GPU
readback buffer and signal a ready event while other Guest tasks are
allowed to run. Revalidate the destination on the scheduler owner at
completion, including current writable translations, private ownership,
mapping identity and correct process lifetime. Only then consider a
short, scheduler-owned copy/commit with a dedicated output lease and
positive consumer acknowledgment. Cancellation, mapping changes,
unsupported state or inability to prove write ownership must use checked
copy/error behavior, without handing an async worker a writable stale
mapping. The longer GPU wait and the short CPU commit are separate.
This is a proposed direction, not implemented or qualified by 0050.

## Regression qualification

- Shared Worker exact readback: six controlled runs and one separate
  route diagnostic, all passed. Ordinary Worker strict readback passed.
- Prior real Guest gates: resident Buffer all four targets and mapping
  validation, allocated PBO image/subimage, 4096² tight/padded concurrent
  texture and range boundaries, ES3 UBO/sync/high-pointer wire, ASTC
  all 28 formats with PBO and 4K/reference comparisons all passed.
- Seven standalone WebGPU runners passed (Godot ES3/WGSL, legacy
  luminance, NPOT, sampler array, triangle fan, vertex attributes).
- Node 33, Python ABI 16 and graphics wire 20 passed, generated manifest
  check passed; .NET 6115 passed, one skipped, zero failed.
- Native backends and complete Android HOME/P02/game gates not rerun;
  previous gate status unchanged.
