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
