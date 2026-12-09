# Native GLES / Zink / Vulkan transfer consolidation

Baseline `9113c02a`. Native ANGLE and Native Zink call the same managed
GLES dispatcher. This round does not change the Guest GL/Vulkan ABI,
ANGLE 0051, Native driver binaries, Browser transport selection, or
CoreCLR. Three independent implementation/test work streams were
reviewed together.

## GLES native transfers

- `glBufferData` and `glBufferSubData` use the checked resident input
  run for eligible non-null inputs, including buffer targets used as PBOs.
  A single normal GL call consumes that span synchronously.
- Existing tight RGBA8 2D image/subimage input uses the same batched
  backing-run reference instead of individual page pins.
- Client-memory `glReadPixels` can write the original destination
  directly, using the existing checked writable lease. Original pack
  layout, untouched/clipped bytes, driver error behavior and PBO offset
  semantics are retained. The old initialized array is still used for
  ineligible spans.
- Only a single owned pooled backing span qualifies. Reject lengths
  exceeding a single 4 MiB pool before preparation or translation.
  During batched translation capture, reject a discontinuous host
  page or a different actual pool early. This is only a precheck;
  publication still runs the existing live-generation, owner, backing,
  and extent validation. The allocator reservation is released before
  returning to the Guest. Shared/file-backed, cold, unsupported, SMP
  or otherwise ineligible inputs keep the ordinary checked path.
  Output prepares writable/COW pages using the established checked
  write-fault route, revalidates the VMA and acquires the run before
  calling GL; writable access does not cross a scheduler turn.
- Native `MapBufferRange`, explicit flush and unmap still transfer
  between the Guest staging VMA and the actual driver map via checked
  spans. The existing write-invalidate path already avoids the initial
  copy. Mapping arbitrary driver heap pages into Guest or splitting an
  ordinary GL command into multiple operations is not an acceptable
  optimization.

The software bridge copy count for selected ordinary Buffer upload
changes from one full-range movement to zero; selected client
readback eliminates the initialized Guest-to-array copy and the
array-to-Guest copy. The native driver/GPU copy count is not measured.
Native texture uploads selected by the earlier optimization already
avoided the array; this change reduces their pinning cost. Large and
fragmented transfers are not claimed to be universally zero-copy.

## Direct Native Vulkan

Host-visible importable resource allocations already use the
independent host-owned shared GPU mapping and a Guest VMA hold; a
successful direct map/flush/invalidate does not stage pixel or buffer
data through the managed heap. Ordinary non-importable mappings still
use checked Guest-to-native/Native-to-Guest spans, without a second
managed data array. The known dual-transfer-use compatibility
restriction remains intact.

For `vkFlushMappedMemoryRanges` / `vkInvalidateMappedMemoryRanges`, the
three adjacent 64-bit descriptor fields now come from a single checked
24-byte Guest transfer instead of three checks/transfers per range.
Handle pinning, mapping bounds, data copy ordering and actual Vulkan
calls are unchanged. No claim of additional zero-copy capability,
driver bandwidth improvement, or reduced queue-retirement latency.

## Actual native comparison

Both isolated AArch64 CLI publishes use the same qualified CPU library,
AArch64-only flags, .NET SDK, fixed native ANGLE/Zink/KosmicKrisp
drivers and identical Bionic fixture compiled once per backend.
Runs alternate baseline/candidate order. Three fresh Guests per
variant and backend; 12 successful runs in the final set with 1,752
measured samples, 106 paired groups. The earlier candidate before the
early single-span rejection was also measured, independently retained.

The test exercises BufferData/SubData, read/write map and explicit
flush, small and 512-square tight/padded readback (all bytes including
untouched pack padding), PBO upload/readback, 1 MiB/4 MiB minus one
page/4 MiB/4 MiB plus one page/16 MiB texture uploads, four corners,
ordinary untouched and reverse-touched anonymous regions. The
untouched/reverse-touched large controls exceed the single pool
capacity; reverse-touch order on its own does not prove physical
fragmentation. The separate focused C# tests cover fragmented input,
cold/COW output, ownership and lease release.

Guest monotonic API p50 in microseconds, final warmed groups (each
buffer/texture group has 12 samples per variant; the 512-square
readback rows pool 21 samples across source textures):

| Operation, 1 MiB | ANGLE baseline → candidate | Zink baseline → candidate |
|---|---:|---:|
| BufferData | 94.0 → 40.9 | 94.6 → 40.2 |
| BufferSubData | 235.2 → 41.0 | 252.8 → 41.9 |
| TexImage2D | 195.8 → 159.7 | 176.2 → 135.9 |
| TexSubImage2D | 140.7 → 109.6 | 170.6 → 130.3 |
| ReadPixels tight | 788.0 → 774.6 | 1114.9 → 1044.4 |
| ReadPixels padded | 826.8 → 824.7 | 730.6 → 298.5 |

The separate `glFinish` samples are not GPU bandwidth measurements.
Effective API MiB/s uses total payload divided by summed intervals;
raw samples plus p50/p95/max and effective API throughput are retained
by the summarizer. The large fallback timings are mixed. In the
final set, Zink resident 4 MiB TexSubImage2D was 653.6 → 842.7 us
(+28.9%) and 4 MiB+one-page TexImage2D 718.0 → 850.4 us (+18.4%).
These small-sample fallback results are not claimed as improvements.
The 4 MiB-minus-page/4 MiB controls did not qualify for a single
span in the separate diagnostic runs on either backend. No memory
RSS or memory-bus bandwidth inference is made.

An independent diagnostic publish (not included in measured timing)
logs only sizes and whether the run is selected, not addresses or
contents. On each backend a one-iteration fixture selected all four
1 MiB input operations (two Buffer and two texture) plus 7 tight and
7 padded outputs (padded checked span 1,067,020 bytes); the large
capacity and observed multi-segment cases fell back. Both runs passed.

Reproduction (paths are supplied by the caller):

```sh
PODISH_HOST_GL_BACKEND=angle PODISH_ANGLE_DIR="$ANGLE_DIR" \
python3 tests/gles/run-native-transfer-contract.py \
  "$BASELINE_CLI" "$CANDIDATE_CLI" "$ANDROID_ROOT" "$NDK_CC" \
  "$GUEST_GLUE" "$EVIDENCE/gles-angle"

PODISH_HOST_GL_BACKEND=zink PODISH_HOST_ZINK_LIBRARY="$ZINK_LIBRARY" \
PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY="$VULKAN_LIBRARY" \
python3 tests/gles/run-native-transfer-contract.py \
  "$BASELINE_CLI" "$CANDIDATE_CLI" "$ANDROID_ROOT" "$NDK_CC" \
  "$GUEST_GLUE" "$EVIDENCE/gles-zink"

python3 tests/gles/summarize-native-transfer-contract.py "$EVIDENCE"
```

A complete NDK was not present in the qualification environment.
The runner's narrowly scoped `--freestanding-clang` test option linked
the same C fixture to actual Bionic and the fixed guest glue, using
the AArch64 guest linker. No fake driver or generated guest ABI
change. The original NDK attempt and its missing-header failure
remain retained.

## Vulkan verification

The current independent ordinary Vulkan test creates four mapped
allocations, flushes four ranges, submits two actual GPU buffer
copies and waits, invalidates two ranges, and checks every one of
8,192 copied bytes. The staging-compatible dual-transfer case
passed baseline and candidate on the fixed KosmicKrisp device.
A separate direct-import test selects legal single-use resources and
public coherent memory-type compatibility; both baseline and
candidate passed the pixel/byte checks **and** had host evidence of
4 imported allocations / 4 direct Guest mappings. Neither path
changes the resource or API contract.

```sh
PODISH_VK_MULTI_RANGE=1 tests/vulkan/run-direct-bridge.sh \
  "$CLI" "$ANDROID_ROOT" "$VULKAN_LIBRARY" "$VULKAN_HEADERS"
PODISH_VK_MULTI_RANGE_DIRECT=1 tests/vulkan/run-direct-bridge.sh \
  "$CLI" "$ANDROID_ROOT" "$VULKAN_LIBRARY" "$VULKAN_HEADERS"
```

The old restricted data-plane fixture failed its historical
feature-zero expectation on the baseline; the stock full passthrough
workload could not compile without the complete NDK headers. Neither
gate was weakened or claimed as passed. The new independent fixture
is a focused real GPU test, not a replacement for the full stock
Android gate.

## Regression and artifacts

- Native .NET six suites: 6123 passed, one skipped, zero failed.
  The final explicit compile-time SMP early return (inactive in
  the measured non-SMP build) was subsequently checked by 24
  focused tests, a fresh Native publish, both real GLES backends
  and both Vulkan multi-range modes. All passed.
- Python bridge/GLES targeted suites: 36 passed; ABI generator
  consistency passed. No Guest thunk/contract generated changes.
- Native ANGLE and Zink real ASTC 28/28, layered/mutable/large and
  independent reference passed using cloned previously qualified
  Guest binaries.
- Browser no-mode publish repeated because GuestMemory is shared;
  37/37 shared memory declarations. The ordinary scatter API
  continues to call the shared run code without the native
  single-span restriction. Actual Browser 4096² concurrent/padded
  upload, resident Buffer validation, strict readback and pending
  readback stop/drain all passed. No Browser transport change.

| Artifact | SHA-256 |
|---|---|
| AArch64 CPU library (both native arms) | `5a6a041ed18f1a8eac8db84c1e8f3b36b78d412b81985d611128d623560078d4` |
| Baseline Podish.Core.dll | `c5d76805742c7da2f3daaf65accde0ce1d45497e945c787bf905b3c9fe2b1151` |
| Measured candidate Podish.Core.dll | `64b6baf88b4d062fa4df1a8bd13905922beebaa1355c83e167e1598cdcb3e396` |
| Final SMP-guard candidate Podish.Core.dll | `a49f3408c1062e0d2c9d15525942d1986a33bdd3ed355b015e0b5f91b0926502` |
| Native ANGLE libEGL | `f92a6b403e5c736b635afaf19ca97d6a205ee8bd59582c56338d85be05b955d8` |
| Native ANGLE libGLESv2 | `f057bd5ddbb8938ad5fa147b912224c210deb5047814b5205c2c77315709e08a` |
| Host Zink | `95e28a9502951c3c35e08041291ac1a18fa2180e5f27c2ad232b4a1ab575f475` |
| KosmicKrisp | `519503231ebd3690995742631306d919e6784a6dad37337834ccb7cc898442ed` |
| Browser native runtime | `edec489d261cfab4199f4b21dd9b3809b6f3093211618c3ea881bca105b3f022` |
| Browser composite R2R | `e20ce9a5f93265124a93076a254640985dcafef69361866a77bedeb775a4bd75` |
| Browser ANGLE 0051 Wasm | `4c707f8a1d7d892e416da015536eada2030788c5fdd2904d4595b39f8b6d55d3` |

The initial cloned Browser publish hit a stale SQLite CMake cache
and was repeated with the unchanged qualified SQLite archive; this
setup failure is retained. Full Android P02/P03/game and native
SMP real-system acceptance are not claimed in this round.
