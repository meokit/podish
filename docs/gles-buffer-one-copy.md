# Shared Worker Buffer: one payload CPU copy

> Historical qualification at `33af1d10`. Mode selectors and build
> commands below describe that archived stage. Current Browser builds
> use [the single Shared Sync transport](gles-browser-sync-only.md).

Baseline `180965b1`. The prior [two-copy route](gles-resident-buffer-upload.md)
remains an untouched-refusal fallback. No managed MMU, scheduler, Guest
ABI, mapping interface or transfer-cap changes. Existing 256 KiB selection
threshold, 16 MiB buffer cap and BackingRunLease positive-consumer-settlement
contract remain in force.

## Explicit native buffer source

0048 adds a private independent ANGLE Worker entry for BufferData,
BufferSubData, implicit mapped Unmap and explicit mapped Flush. The
source is a bounded call-scoped token, never a synthetic CPU pointer.
The existing native GLES validators are invoked, with their unused data
pointer argument null; data presence is explicitly represented to the
existing Buffer state/feedback/cache invalidation/observer path. Resource
initialization, storage/usage updates and implicit unmap semantics remain
with that path. Capture and skip-validation contexts, unsupported targets
or layouts, mapped reallocations and ineligible native mappings use the
original path. An executed call, including a GL error, cannot replay.

For mapped transactions the existing trusted managed mapping identity is
checked again against the actual native bound Buffer object's pointer,
length, access and relative interval. This is not a Guest pointer nor a
new mapping; the Guest still uses its existing driver-owned staging area.
The backend commits the exact retained source directly, then performs
the ordinary unmap bookkeeping or explicit flush. Map initial readback
and its costs are unchanged. The native map storage is not exposed to Guest.

The private synchronous mapped-range import validates the live actual
GPUBuffer, fresh mapping, exact offset/size, callback ownership and all
shared segment views. It consumes the source once directly into the
actual map. An attempted failure never falls back. For an unmapped
CopyDst buffer the direct queue route uses one single-span writeBuffer.
Multiple queue writes were slower in the prototype; the selected final
route for scattered CopyDst data consumes all segments once into a fresh
mapped GPU staging buffer, submits an ordered GPU buffer-to-buffer copy
and retains no source aliases afterward. This also handles unaligned
Guest span boundaries without CPU rearrangement.

| Selected operation | Prior CPU payload copies | Now | Explicit GPU copies of this upload |
| --- | ---: | ---: | ---: |
| BufferData aligned | 2 | 1 | 0 |
| PBO SubData / mapped write / explicit flush aligned | 2 | 1 | 0 |
| ordinary CopyDst write, single span | 2 | 1 | 0 |
| ordinary CopyDst write, multiple spans | 2 | 1 | 1 |

Counts cover explicit CPU transfer or WebGPU queue data handoff, not
unobservable browser/driver internals, initial Map readback, metadata
copies or GPU completion. For unaligned destination/length, nonresident
or otherwise refused input, old checked transport remains. The native
mapped-range shadow optimization from 0046 remains.

## Qualification and experiments

Actual 16 MiB Data, 8 MiB SubData, 8 MiB Unmap and 4 MiB Flush wire,
with full byte comparisons, ordinary mapping/reallocation/odd-size
fallback and exact cap. Eight valid large operations per two-target
run must claim the private source with zero ANGLE-heap copies. The
extended validation variant also exercises EBO and UBO, invalid native
usage and range errors with unchanged allocation, large odd-size
fallback, single-run queue writes, nonzero mapped base offset and
relative explicit flush. The original forced-stop marker protocol is
also exercised with an actual pending Buffer upload.

Initial clean graph compile stopped on a ContextWgpu/gl::Context type
mismatch; fixed and completed. The initial multi-span queue variant
passed real pixels/bytes but regressed VBO mapped latency (three-run
medians, 8 MiB Unmap 3.850 -> 4.650 ms and 4 MiB Flush 1.335 ->
2.015 ms versus prior two-copy). A private single-queue-only diagnostic
clone measured 3.995/1.325 ms in its first run, so the final source
selects one-span queue and otherwise mapped GPU staging.
One earlier candidate strict runner exited 2 after Guest PASS because
a runner file was edited while the shell was still reading it; the
original failure is retained and the missing pair rerun with the
stable runner. No failure was converted to a pass.

Reproduction: previous private shared CoreCLR runtime, exact native
and managed artifact hashes unchanged in the controlled staged site,
updated raw JS module and ANGLE module. Use
`run-browser-godot-es3-wire.sh ... resident-buffer-large-map` with
`GLES_SHARED_ANGLE=1 GLES_SHARED_PUMP=sync`. Use
`tests/gles/summarize-resident-buffer.py --comparison two-to-one EVIDENCE`.
Additional modes `resident-buffer-validation` and
`resident-buffer-stop` retain native validation and forced-stop gates.

### Controlled final paired result

Three interleaved baseline/candidate pairs, same real AArch64 musl
wire fixture and shared-pump runtime, 0047 versus combined 0048+0049.
All six runs exited zero, and all eight large candidate operations in
each run were claimed with zero ANGLE heap copies. Median Guest elapsed
time (ms), including the ioctl, not GPU execution completion:

| Target / operation | Payload | 0047 | 0048+0049 |
| --- | ---: | ---: | ---: |
| VBO Data | 16 MiB | 10.300 | 9.465 |
| VBO SubData | 8 MiB | 3.520 | 3.481 |
| VBO Unmap | 8 MiB | 3.925 | 3.801 |
| VBO Flush | 4 MiB | 1.319 | 1.465 |
| PBO Data | 16 MiB | 11.800 | 11.665 |
| PBO SubData | 8 MiB | 7.405 | 6.929 |
| PBO Unmap | 8 MiB | 2.900 | 2.734 |
| PBO Flush | 4 MiB | 0.964 | 1.110 |

Removing the explicit intermediate allocation saves one payload-sized
ANGLE heap copy (16 MiB for the largest case); it does not establish
an equivalent reduction in total physical memory. The paired timing
improvement is modest, and both flush medians increase by 0.146 ms.
There is no claimed frame-rate improvement. Raw samples are in
`combined-perf-summary.json` in the evidence directory.

The combined clean ANGLE build completed 295/295 compilation steps
and linked. The fresh shared Browser publish and all 37 shared memory
imports passed audit. Exact SHA-256 for the noninstrumented combined
module and runtime:

- ANGLE Wasm: `09f71f36e1d27e237753e85c9808560ca9f5df167655fac6764146271f83bb21`
- ANGLE JS: `2d192194860db4dcfcbd2c7945a0f8c02071f521cebb72e2d925afaf234aed36`
- GLES manifest: `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c`
- CoreCLR native, same controlled and fresh site: `edec489d261cfab4199f4b21dd9b3809b6f3093211618c3ea881bca105b3f022`
- Controlled-site R2R: `a116ec4c9650830de3a87425a2daf820f0e1949c15060c20d73c77e4901aa6fa`
- Fresh-site R2R: `c9aa30492d4468d2cbe7682eceed5cc95fca9af41ec522265c24d86e6a5504a7`

Evidence directory: `podish-buffer-direct.ZgcBSL/`.

## Regression results

- Shared real Guest: extended Buffer validation (four buffer targets),
  forced Buffer stop/drain, ES3 wire, independent session map/fence/close,
  external texture validation, PBO image and ASTC all 28 plus 4K and
  independent reference all passed.
- Shared real Guest: 4096² tight/padded full unpack span and 16 MiB
  nontexture limit passed, with concurrent task progress during upload.
  2160x2400 first run failed during Worker bootstrap before Guest code
  (90 s timeout); one unchanged, isolated rerun passed exact Image and
  SubImage pixels. Both logs retained.
- Ordinary Worker (without the shared gate): resident Buffer small
  control, allocated PBO image and ES3 real wire all passed.
- .NET six suites: 6115 passed, 1 skipped, 0 failed; Node 31 passed;
  Python ABI 16 and graphics wire 20 passed; generated manifest check
  passed, unchanged manifest hash. Initial Python wire run identified
  a static-export test assumption that all standalone host entries
  exist in the linked module; the assertion now explicitly excludes
  the independent Worker-only entry and continues checking all
  namespaced GL exports. The original failed assertion is retained.
- Forced stop exits through the established host drain marker, not a
  normal Guest process completion; its original scheduler diagnostic
  remains visible in the log.
- Native backends, Android HOME/P02 and full games were not rerun in
  this phase. No new claim about those historical gates.
