# PBO Image upload: GPU-only snapshot for matching layouts

> Historical qualification at `180965b1`. Mode selectors and build
> commands below describe that archived stage. Current Browser builds
> use [the single Shared Sync transport](gles-browser-sync-only.md).

After [resident Buffer upload](gles-resident-buffer-upload.md), ANGLE
0047 handles ordinary PBO texture input and eliminates CPU readback
for the selected tightly packed GPU-compatible RGBA8 and ASTC 2D layouts.

## Design

Native GLES validation still runs first. A PBO offset is resolved only
against the bound actual BufferWgpu, with the checked native logical
and actual size, byte span, layout and CopySrc usage. The matching
layout path requires an aligned buffer-copy offset, exact row size
already equal to the 256-byte WebGPU pitch, a nonempty 2D depth-one
image, no RGBA format conversion/skip, and bounded staging size.
The backend commits any existing GPU map before encoding a GPU
buffer-to-buffer snapshot and submits it before returning. The staged
texture update owns this independent GPU buffer. This deliberately
preserves source contents even if the application immediately modifies
or deletes the PBO before the texture's lazily allocated mip is consumed.

The texture staging queue performs its existing buffer-to-texture
copy. Thus the selected image transfer performs **zero CPU payload
copies and two explicit GPU copies**:

    GPU PBO -> immutable GPU staging snapshot -> GPU texture

A future direct PBO-to-texture command could remove the snapshot for
already-compatible allocated image storage if command ordering and
source mutation semantics are preserved; that is not implemented.

For nonmatching regular PBO layouts, use checked native
computePackUnpackEndByte, bounded (64 MiB) readback/staging and the
existing row/format conversion path, applying the checked unpack skip.
This provides a correct ordinary PBO data path rather than treating a
buffer offset as CPU memory. Existing ASTC nonmatching layout/offset
readback stays on its previous route. No Guest ABI, GL Map contract,
buffer caps, non-PBO upload optimization or native ANGLE backend change.

## Qualification

Fresh clean ANGLE graph build, 295/295 objects, exact prior pinned
Emscripten and Emdawn. The private relinked module is staged into the
fresh final shared CoreCLR publish; native runtime SHA and all 37
shared Wasm memory declarations match the prior build. No binary is
tracked.

- Real ES3 1024×1024 RGBA8 PBO image and subimage at offset 16,
  overwrite the same source buffer before the texture is read, exact
  four corner pixels. Additional offset-zero image and padded
  rowLength=5/alignment=8/skipRows=1/skipPixels=1 fallback pass.
- Real ASTC all 28 prior formats, layered/mutable/reference/large,
  existing PBO offsets, additional aligned 64×12 ASTC 4×4 image and
  subimage with source overwritten before sampling: PASS.
- Private diagnostic module (not the performance module) confirms
  three 4 MiB GPU PBO snapshot copies in ordinary image fixture,
  two 768-byte snapshots in aligned ASTC fixture, no 4 MiB map read
  shadow, and 60-byte padded PBO fallback read. FBO pixel verification
  itself performs small readbacks, intentionally separate from upload.
- Combined real 2160×2400 and 4096² CPU texture wire (tight, 64 MiB
  boundary, padded unpack, unchanged over-limit texture and concurrent
  Guest task), Buffer wire, independent EGL sessions/maps/fences,
  external validation, ordinary ES3 and forced-stop settlement pass.
  Nonshared default runtime also passes PBO image, Buffer and ES3 wire.

The first noninstrumented 4 MiB image/subimage ioctl reports 1.156/.186
ms; not GPU completion and not a paired baseline speedup (ordinary
PBO support was incomplete previously). For copy-count proof use the
separate diagnostic run, not its timing.

| Artifact | SHA256 |
| --- | --- |
| Final combined ANGLE Wasm | 92611406f5f2fa1f3d36325de097fdabc6fc8213fd3db232a0269366cf9f4ccc |
| ANGLE JS (unchanged) | ca0c8791d6ef0b795bb67d0988a003a482560287cbcc46d5e6ee27fd0ac03694 |
| Runtime | edec489d261cfab4199f4b21dd9b3809b6f3093211618c3ea881bca105b3f022 |
| Managed R2R | a116ec4c9650830de3a87425a2daf820f0e1949c15060c20d73c77e4901aa6fa |

Evidence and fresh module: `podish-buffer-upload.m1o4b6/`,
`module-pbo-0047`. Reproduce via existing publish procedure,
`run-browser-godot-es3-wire.sh ... pbo-image`, and the strict ASTC
guest runner with the existing independent reference data. Diagnostic
JS clone is separate from the final module.

Additional gates: all seven standalone runner groups (ES3, WGSL 11/11,
legacy luminance, NPOT, sampler array, triangle fan, vertex attributes)
pass with the combined module; corrected an omitted existing JS import
in the ES3 standalone site's staging, without changing assertions.
All six .NET suites: 6,115 passed, one existing skip, zero failures.
Node 29/29, Python bridge 16/16 and wire 20/20, generated command
manifest scalar/float/staged pointer test PASS. No full Android
P03/P02 or games were rerun and no such gate is claimed.
