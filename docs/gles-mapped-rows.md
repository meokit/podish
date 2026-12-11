# GLES pitch-aware mapped upload (Round 14)

Scope: qualified Round 13 baseline `61744556`; ANGLE patch 0044
and private Emscripten library `0e361c11`. No changes to the
Native runtime, Guest ABI, GL Map, readback, ASTC or software MMU
ownership scheme.

## Why this is different from 0043

0043 uses the pinned public Emdawn `wgpuBufferWriteMappedRange`
when the whole logical input is identical to the mapped staging
layout. An ordinary 2160×2400 RGBA8 texture is a tightly packed
20,736,000-byte source, but WebGPU's buffer-to-texture staging
requires a 256-byte row pitch: 8640 input bytes → 8704 output
bytes, 20,889,600 bytes of staging. The stock public write API
only accepts one contiguous destination interval; repeated
per-row getMappedRange requests are unnecessary and expensive.

0044 applies only to the same proven ordinary CPU RGBA8 2D,
unsigned-byte, no-conversion/no-PBO/no-unpack-override class as
0043, with **tight source and exactly padded destination**.
Input/depth pitch, destination pitch, allocation size, depth,
integer math, mapping alignment and maximum 64 MiB padded
allocation are separately checked. Small sources below 4096 B,
nonmatching layouts and other callers retain the original path.
The exact aligned 0043 path is unchanged. This is a bounded fast
path, not a new transfer limit or expansion of capabilities.

Instead of allocating an entire shadow in ANGLE Wasm for the
row-stride conversion, the private linked JS helper obtains one
actual WebGPU mapped range. It copies each source row from the
existing ANGLE linear memory directly into its correct destination
offset, zeroes only the padding and performs no intermediate
repacking or additional payload copy. ANGLE still unmaps and queues
the same buffer-to-texture operation in the same order.

## Mapping and isolation contract

Only the locally created, write-mapped-at-creation staging object
enters the helper. C++ verifies the buffer is nonnull, its fresh
map state is write/mapped and requested/actual capacity agrees
with the checked allocation. The helper is an internal Emscripten
import, not a public GLES export, guest syscall or guest pointer.

The JS side checks unsigned wasm32 descriptors, bounded arithmetic,
source span in ANGLE HEAPU8, exact 256-byte pitch and complete
allocation. It resolves the existing Emdawn object only after
those checks, verifies it is an actual GPUBuffer of the expected
staging-only CopySrc/CopyDst usage, mapped state, size and empty
unmap callback list, then obtains one range covering precisely
the current allocation. Typed ArrayBuffer and size are checked
before writing. Row writes cannot extend into any other source
or destination allocation. The padding fill touches only the
destination row gaps; no source padding is read.

Status 0 is reserved for unsupported interface detected before
touching the mapping and permits the original checked route.
Status 1 is success only after all writes. Any validation,
mapping or copy failure yields -1 and ANGLE unmaps/discards the
staging update and reports allocation failure; there is no
fallback after an attempted or partial write. Existing mapping
lifetime and Emdawn callbacks are not replaced or suppressed.
No unrestricted host or ANGLE memory is mapped to the guest.

Four new Node tests exercise the actual linked helper source with
a controlled mapped-buffer stand-in: entire rows and padding,
single range and unchanged source, untouched unsupported-interface
fallback, bounded normal validation failures, mapping/partial-copy
failure with no misleading fallback. All 14 frontend tests pass.
This tests helper semantics; separate real wire tests below
establish actual WebGPU path selection.

## Logical copy model

| Image | Round 13 | Round 14 |
| --- | ---: | ---: |
| 2160×2400 RGBA8 tight source, padded destination | 4 | 3 (when selected) |
| 4096² RGBA8 tight and aligned | 3 | 3 (0043 route) |

Residual path: Guest MMU → SAB → ANGLE Wasm heap → actual WebGPU
mapped range, then GPU buffer-to-texture transfer. The avoided
2160 texture shadow is 20,889,600 bytes per upload, while separately
20,736,000 logical source bytes are written once to the target
and 153,600 bytes of row padding are zeroed. Nominal intermediate
capacity changes from `2N+2P` to `2N+P`:
83,251,200→62,361,600 bytes, excluding guest, GPU image, metadata,
allocator slack and runtime overhead. This is a source-level byte
movement/allocation model, not actual DRAM/bus traffic or physical
unique memory. The previous 0043 tight aligned optimization remains
independent.

## Clean build and release runtime

Fresh clean ANGLE build completes 294 objects and links the private
JS library with pinned Emdawn. The generated Dawn proc table and
GLES command manifest are identical to 0043, and the helper import
does not appear in the guest command manifest. The fresh Browser
publish is used for **both** module variants in the comparison;
the existing frozen Native CLI is used only for guest image import.
No Native source or backend library is rebuilt/changed.

| Artifact | SHA-256 |
| --- | --- |
| Browser dotnet.native.wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Browser Fiberish.Core.wasm | `9d4f87095cba7184060aa06ee8994aedaf081b96d6a2635b9cc22ae13607f798` |
| Browser Podish.Browser.wasm | `593eb5c820af64568e8aac569d0dba894e8a80f07ab4f31279325bdbac8bbf96` |
| Browser Podish.Browser.r2r.wasm | `f1d7d3d8cb637e2075859f02c5e5ec589b8616c46f2757d1c3aaa3a3002b5715` |
| 0044 angle-webgpu.wasm | `c0aa326c73a8bf20f4c9dffe92ad9d39c582313ecd7f28f9b5e47a9477087380` |
| 0044 angle-webgpu.mjs | `478585e6d2d47fb79987773d50a32313aa7dc6578a17a174a74aa49c1503d14d` |
| gles-commands.mjs | `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c` |
| angle-webgpu-probe.mjs | `228507372a56315c538c6c737c4ef724ba7df10e2af87f140414a275081b2d1b` |
| podish-worker.mjs | `faf2539217c1c0f28d5881b77afa7943d21033f140c9f98d694362805958af39` |
| Frozen Round 13 Native Podish.Core.dll | `044c2d109a8a47c1d5b4b3da35b0900b1920afd3a8bffa804b74ce889774ebae` |
| Frozen Native libfibercpu.dylib | `5a6a041ed18f1a8eac8db84c1e8f3b36b78d412b81985d611128d623560078d4` |

All six .NET projects pass (6108 passed, one existing skipped);
33 independent managed ES3 wire checks, all seven Python suites
(229 tests), all 14 Node tests, touch queue, Swift contract and
generated GLES/ABI checks pass. The fresh real AArch64 Browser
ES3 wire exits 0. Original ASTC reference checks pass all
28 formats, CPU/PBO, layered/mutable and 4K; 4K ASTC 4×4
image/subimage 28.865/19.220 ms, 8×8 5.395/5.075 ms.

## Actual path and same-runtime comparison

All 12 uninstrumented AArch64 wire trials (three independent
alternating runs per module and size) exit 0 using the original
fixture. Only 0043 versus 0044 ANGLE differs; the fresh Browser
site, .NET runtime, CPU archive, fixture, host and Chrome are the
same. Each run uses a new scratch site. The 4K padded control
still reports 4/4 samples, and over-cap image/subimage reject the
67,125,248-byte span with -E2BIG.

A separate diagnostic copy of 0044 adds byte-count/row-count logs
to the linked JS functions only, no pointers or source contents.
Both real fixtures exit 0:
- 2160×2400: two `MAPPED_ROWS bytes=20736000 allocation=20889600 rows=2400`
  events and no large shadow; small control uses the existing 256 B
  shadow.
- 4096²: two `MAPPED_DIRECT bytes=67108864` events, continuing
  the 0043 route. The small padded fixture uses its 512 B shadow,
  not the pitched helper. No 64 MiB shadow or pitched large path.
- All texture corner checks and GL errors are correct.
  Instrumented timing is excluded from comparison.

| Size / variant | Three subimage/image pairs (ms) | Median |
| --- | --- | ---: |
| 2160×2400 0043 | 19/20, 20/17, 20/20 | 20 / 20 |
| 2160×2400 0044 | 19/19, 19/20, 18/20 | 19 / 20 |
| 4096² 0043 | 65/47, 71/48, 70/47 | 70 / 47 |
| 4096² 0044 | 70/41, 69/47, 69/46 | 69 / 46 |

| Size / variant | Sampled process-tree peak RSS (MiB) | Median |
| --- | --- | ---: |
| 2160×2400 0043 | 1477.3, 1480.2, 1479.0 | 1479.0 |
| 2160×2400 0044 | 1459.0, 1461.0, 1464.1 | 1461.0 |
| 4096² 0043 | 1744.8, 1745.7, 1787.0 | 1745.7 |
| 4096² 0044 | 1743.3, 1746.0, 1747.0 | 1746.0 |

2160×2400 sampled median RSS proxy falls 18.0 MiB, consistent
with removal of the nominal ~19.9 MiB padded shadow. Subimage
median improves by 1 ms, full-image median unchanged. The
already optimized 4096² control is essentially unchanged.
The monitor samples process trees every 500 ms, 16/19 samples
per run; shared pages can be counted multiple times and peaks
can be missed. These measurements are neither physical unique
memory nor GPU completion or app FPS. No universal speedup is
claimed from this small sample.

## Full Android P03

The unchanged original P03 runner and independent audit both
exit 0 on the first candidate attempt using the exact new 0044
manifest/module: `PASS_EVIDENCE_GATES`. Producer sequences
60+1+60 are consecutive and strictly monotonic. Actual Canvas
input delivered=true, guest control delivered=false, 3/3 actual
960×540 center and barcode checks pass. Whole-display queue
454 submit / 454 complete is not app FPS.

Manual inspection of all four actual captures confirms the
expected light, blue-purple and dark-green phases and barcodes,
stock HOME wallpaper, search bar and navigation controls.

| Capture | SHA-256 |
| --- | --- |
| phase1.png | `3b929cc7eca30a3344bccaeaa285c095ddd11d048356e2a93976bcb53a3fc49d` |
| touch.png | `3df558886eb65c25a3d344104d460f0f9ffd929747e6b63d1abaf0e038049625` |
| phase3.png | `90818e2e1d2c8201766ec772dfdeaaaf34852ca0bb718a2b941df56197dea685` |
| background.png | `91233915341454ab54f880775f67a5593febd3bccbdbc880a5f29d910b74ce21` |

HOME RGB region [96,108,864,459) SHA-256
`ba9744dff27e872336212fdc232999933bda0d4d052095b7fd7fd8d6aca4c278`,
986 distinct colors, zero black pixels: exact Round 11/12/13
wallpaper region. Native is unchanged; no P02 retest or new PASS
is claimed, and the Round 12 historical strict non-PASS remains.

## Disposition and future design

All 11 original standalone WebGPU suites pass on the new
published 0044 module. Fixed-input SHA, frozen Round 13 runtime
and module SHAs, and new candidate runtime SHAs all verify.
No original gate is relaxed, no binary is committed and the
exclusive serial test slot is released after final checks.

Further reducing the remaining CPU copies is a separate scope:
the current Browser transport copies the MMU-borrowed pages to
the SAB, then the GLES worker allocates and copies the payload
into ANGLE linear memory. A future trusted bounded upload-source
abstraction could avoid the second copy while preserving ordinary
ANGLE validation and mapped-buffer lifetimes; a dummy pointer or
skipping GL validation is not appropriate.

Ordinary resident anonymous pages are owned by AnonVma and pooled
backing is released through BackingPagePool, not an inode.
File/shared pages use AddressSpace, and existing device-owned
mappings can use a backing handle released by Inode (e.g.
SharedGpuMappedInode). HostPageRef generation, mapping, resident,
and pin references govern physical release. A future controlled
shared upload allocation should reuse these ownership/lifetime
mechanisms. However, independent nonshared Wasm linear memories
cannot alias an arbitrary JS SAB as native CPU backing. Any direct
cross-worker MMU read requires a separate runtime/memory design
with bounded shared ownership and revocation. That design and
the remaining two source-side CPU copies are not changed by 0044.
