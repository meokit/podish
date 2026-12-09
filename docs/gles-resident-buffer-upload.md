# Shared Worker buffer upload: retained runs, direct mapped writes

> Historical qualification at `951f68e3`. Mode selectors and build
> commands below describe that archived stage. Current Browser builds
> use [the single Shared Sync transport](gles-browser-sync-only.md).

Baseline: `15d1b11e`. Image resident upload and its 64 MiB cap stay
unchanged. Buffer input remains restricted to the original 16 MiB cap.
This is an intermediate two-copy buffer path, not a one-copy claim.

## Implementation

In the opt-in shared Worker build, large (`>= 256 KiB`)
BufferData/SubData use the checked existing BackingRunLease instead of
a managed array and SAB payload. The trusted GPU Worker receives only a
small response SAB, the existing shared linear backing and checked
descriptors. It scatters directly into one ANGLE-owned allocation, then
calls the **ordinary GL entry** (full standard native validation).
The borrowed Guest backing remains retained until terminal consumption
settlement, including forced stop. All temporary ANGLE allocations free
after the native call; there is no replay after native invocation.
Refused leases use the existing checked copy path. Existing mapped
BufferData reallocations stay on the original mapping cleanup route.

Large implicit UnmapBuffer and explicit FlushMappedBufferRange use the
same lease only if the current binding is the recorded native mapping,
the Guest staging belongs to this live process/address space and the
original VMA, and the exact interval fits that allocation and mapping.
Internal words carry the recorded native mapping pointer and its
length, not Guest addresses. The Worker checks the span and writes into
that already-owned ANGLE mapping; then executes the ordinary GL call.
There is no new allocation for this payload and no redundant reply
copy. Map readback and access/flush semantics are unchanged.

ANGLE patch 0046 uses pinned `wgpuBufferWriteMappedRange` on actual
fresh write maps for exact aligned and bounded ranges. It removes the
Emdawn write shadow; it does not hand a WebGPU mapped pointer to Guest.
Other map layouts keep the original shadow path. A failed attempted
write does not retry, and the mapped buffer is unmapped/error reported.
Ordinary unmapped vertex/index/uniform SubData still calls the queue
write API. No ANGLE exports, Guest ABI, scheduler, or memory allocator
changes. The default Worker does benefit from the native mapped-shadow
elision, but only the experimental shared route uses external backing.

## Copy model

| Operation, aligned data | Old CPU copies | Shared resident path |
| --- | ---: | ---: |
| BufferData (VBO/EBO/UBO/PBO) | 5 | 2 |
| ordinary BufferSubData (queue write) | 4 | 2 |
| PBO BufferSubData (mapped write) | 5 | 2 |
| ordinary mapped write/flush (queue write) | 5 | 2 |
| PBO mapped write/flush (mapped write) | 6 | 2 |

Explicit software copies plus the queue API data handoff, excluding
browser/driver internals, allocation zeroing and initial map readback.
The two copies are Guest backing -> ANGLE allocation or owned map,
then ANGLE -> actual mapped range or queue write. There is still a
CPU-side ANGLE allocation for ordinary BufferData/SubData. Unaligned
map writes retain the extra shadow copy. Small or refused buffers use
the old checked transport, with the native direct map optimization
where eligible.

## Measurement

Real AArch64 generated wire, same shared CoreCLR native runtime, sync
pump, actual ANGLE WebGPU, original versus 0046 module and final
managed build. Three fresh runs per arm interleaved in the order
candidate, baseline, baseline, candidate, candidate, baseline.
Default short wait policy (large requests immediately defer).
Every run tests the entire 16 MiB Data and 8 MiB SubData contents,
8 MiB Unmap and 4 MiB explicit Flush, exact cap rejection, mapped
reallocation cleanup and a nonaligned small allocation. Two targets:
GL_ARRAY_BUFFER and GL_PIXEL_UNPACK_BUFFER. The strict summarizer
requires all eight resident claims in each candidate, none in baseline.

Median of three Guest ioctl samples, milliseconds:

| Operation | VBO before | VBO after | PBO before | PBO after |
| --- | ---: | ---: | ---: | ---: |
| Data 16 MiB | 14.631 | 9.866 | 20.316 | 11.945 |
| SubData 8 MiB | 7.576 | 3.400 | 9.814 | 7.060 |
| Unmap write 8 MiB | 9.370 | 3.915 | 9.175 | 2.875 |
| Explicit Flush 4 MiB | 3.725 | 1.156 | 4.175 | 1.240 |

Small 8/4 KiB map writes lost time in the first 4 KiB-eligible prototype,
even when the 500-us wait settled synchronously. The forced-deferred
and default-budget samples are preserved, and not counted as final
performance. The final 256 KiB cutoff conservatively avoids that
overhead; it is not a measured optimal crossover. One final small
wire run passes, using the original copy route. No physical GPU
completion, DRAM/RSS or calibrated GPU bandwidth claim is made.

Separate private diagnostic JS module records actual mapped writes
and queue writes on the combined later module; it confirms both
large Data map writes, PBO SubData and Unmap map writes, and VBO
SubData/Unmap/Flush queue writes. Diagnostic timings are excluded.
The original one-copy Image path remains unchanged.

Reproduction: existing qualified shared CoreCLR publish recipe,
with the updated source and 0046 module. Run
`tests/gles/run-browser-godot-es3-wire.sh CLI WWWROOT MODULE NEW_SCRATCH resident-buffer-large-map`
on each arm, with `GLES_SHARED_ANGLE=1 GLES_SHARED_PUMP=sync` and no
wait override. Use `tests/gles/summarize-resident-buffer.py EVIDENCE`.
The older `resident-buffer` mode is the small-map control. Module 0046
was qualified by a new compilation of the sole changed translation
unit and relink; the combined 0047 build also recompiles all 295 ANGLE
graph objects.

| Artifact | SHA256 |
| --- | --- |
| Native runtime (same both arms) | edec489d261cfab4199f4b21dd9b3809b6f3093211618c3ea881bca105b3f022 |
| Final managed composite R2R | a116ec4c9650830de3a87425a2daf820f0e1949c15060c20d73c77e4901aa6fa |
| 0046 ANGLE Wasm | 0c03d5e115445a6a5656acc71fd7649ad33ab6e1f5e99eae421a894da259fe12 |
| ANGLE JS (unchanged) | ca0c8791d6ef0b795bb67d0988a003a482560287cbcc46d5e6ee27fd0ac03694 |
| GLES command manifest (unchanged) | be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c |

Evidence: `podish-buffer-upload.m1o4b6/`. Original evidence
is read-only. All six final paired large wire runs pass. The first
fixture compile failure (unused loader functions) is retained, then
corrected. A further one-copy BufferData/SubData route needs an explicit
checked ANGLE buffer source entry, not a synthetic or Guest native
pointer; not claimed by this phase.
