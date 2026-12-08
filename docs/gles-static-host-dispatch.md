# Full static ANGLE host dispatch qualification (Round 18, stage 1)

Baseline: `fd99459b`. Scope: complete existing host GL export surface
in the actual linked Podish runtime, safe single-instance host invocation
serialization, and real GPU host qualification. **The managed Guest
BrowserAngleGles transport is not switched in this stage.** There is no
Guest ABI, validation, MMU, scheduler, Native, image, or ANGLE patch
change. Default Browser Worker and 0045 remain in use.

## Static link

`gles-exports.py --static-props` emits optional MSBuild metadata from the
same pinned GLES declaration list as the standalone manifest. The command
manifest is byte-identical to Round 15's 0045 module; the normal generator
output is unchanged. It contains 210 namespaced `GL_*` functions plus
the existing host EGL/texture helpers. No raw `gl*` Emscripten WebGL
alias is used.

`PodishAngleStaticExports=true` is a link-only opt-in, deliberately
separate from the previous probe-only property. It includes the full
ANGEL/Emdawn archive compiled with the pinned CoreCLR compiler
(Emscripten 6.0.3, workload named 6.0.2), existing JS bindings and
0043/0044/0045 private libraries. Strict undefined-symbol checking
succeeds. All potentially suspending GL exports retain JSPI; the
independently qualified `GL_GetError` remains synchronous. Do not
classify other GLES calls merely by the WebGPU JS API return type.

The host dispatch wrapper in `static-angle-dispatch.mjs` uses the actual
existing `createGpuDisplay` and `invokeGles`, not a replacement GLES
validator or a direct Guest ABI. A single invocation queue per ANGLE
instance covers contexts, presentation, fences and destruction. It
starts asynchronous calls on a subsequent Promise turn, waits for
actual settlement, and refuses sync reentry while any operation is
pending. Only the known synchronous `getErrorSync` helper can use the
idle fast path, and only after a successfully completed known binding
operation (make-current or readback) on the exact same context and
surface IDs. It never performs an EGL rebind synchronously. A wrong sync classification that returns a Promise is
treated as fatal while still tracking its settlement. Fatal exceptions
and device loss poison the queue; close waits for actual active work and
does not treat a timeout as proof of cancellation. The managed caller
must still own and explicitly release its resources before closing.
This host gate is not a complete design for asynchronous C# teardown.

## Real browser verification

The actual full-export Podish publish runs CoreCLR/FiberCPU/SQLite/ANGLE
in one module. The dedicated Worker fixture checks the managed runtime
export is live, then checks every one of the 210 generated GL exports
is present. It uses the ordinary JS GLES dispatcher to create two real
contexts, clear a real client target, read back exact red ES2 and green
ES3 pixels, refuse a synchronous query during pending calls, perform the
synchronous error check after completion, present, unbind, destroy both
contexts and release the surface. All operations pass. The final
conservative no-rebind variant passes three serial runs; a query on
the other context is refused on the sync path.

The original standalone fixture HTML is reused without weakening
assertions, by a test-only adapter returning the actual linked runtime's
Module. The Godot ES3 suite passes all 29 named cases, including strict
2D/volume padded unpack, stencil/integer formats, shader/state/sync,
front-facing and mip/texture checks. Sampler-array passes. The original
26 per-case invocations also all pass:

| Standalone suite | Cases |
| --- | ---: |
| Godot WGSL | 11/11 |
| Legacy luminance (native / no swizzle) | 2/2 |
| Vertex attributes | 7/7 |
| NPOT | 2/2 |
| Triangle fan | 4/4 |

The initial generic invocation of WGSL, legacy luminance and vertex
attribute HTML without required `?case=` fails, as preserved in the raw
logs. The corrected invocations use the usual cases from the original
runners, not relaxed tests. The initial NPOT/triangle default invocation
is not counted as a full suite; the correct per-case runs are.

The independent host-only texture fixture allocates a private source in
the unified Wasm heap, calls the real native `GL_TexImage2D`/
`GL_TexSubImage2D` with this legitimate C pointer, and checks four
distinct corner pixels after each upload. It refreshes the heap view
after native calls and keeps its source alive through actual completion.

| Host allocation, tight RGBA8 | Image | Subimage |
| --- | --- | --- |
| 2160 × 2400 | PASS | PASS |
| 4096 × 4096 | PASS | PASS |

This confirms same-memory upload correctness for the aligned and pitched
dimensions; no internal path counter was added to the frozen ANGLE archive; it **does not** use a Guest MMU lease or prove
a measured CPU copy count. There is no comparison of physical memory,
API latency or Guest throughput between this synthetic host allocation
and the Round 15 actual Guest SAB route; those are different workloads.

## Default Worker regression (unchanged transport)

A fresh no-static-export Podish publish was produced from the candidate
source. Its native Wasm and standalone ANGLE module are byte-identical
to the qualified Round 15 hashes. All existing real AArch64 wire fixtures
run through this **default** site and the original 0045 worker:

- GLES3 UBO, sync and high pointers: exact RGBA 64,128,191,255.
- 2160 × 2400 and 4096 × 4096 texture image/subimage.
- Full padded ES3 unpack and exact 64 MiB tight bounds.
- External-source ES2/ES3 validation and unchanged/updated pixels.
- ASTC LDR all 28 formats, layered/mutable/large/reference cases and
  existing PBO coverage.

The fixed-image strict P03 runner and unchanged evidence auditor pass
on their first run: producer 60+1+60, consecutive/monotonic,
three captured checkpoints, true canvas touch delivered, and the
background HOME screenshot shows the normal wallpaper. Whole-display
queue counts 402 submitted / 402 completed are not physical app FPS.
This is a default-backend regression result, **not static Guest P03**.
Historical Native P02 is not rerun or relabelled PASS.

The eleven unchanged standalone regression runner invocations
(`npot`, mip-eight, Godot ES3, triangle fan, facing, Godot WGSL,
legacy luminance, sampler array, vertex attributes, inspector, and
STK-focused) pass 11/11 against the original 0045 module and default
runtime. All six .NET suites pass 6108 with one historical skip; the
Browser ES3 .NET harness passes. Python 230 tests, frontend Node 22,
touch queue and generated GLES/Swift/ABI checks pass. The first LTP
unit command omitted the established platform-cache setup and failed
six harness cases; the same original test suite passes 28/28 with the
historical `platform.platform()` initialization, and both logs are
preserved.

The final no-rebind tightening changes only the new opt-in helper,
which is never invoked by the default Worker. A fresh copy of the
default site with the exact final JS files passes the real GLES3 wire
again; the earlier P03 evidence uses the pre-tightening unused helper.

The five additional Node queue tests qualify serialization, sync/reentry,
fatal failure, unexpected Promise settlement and simulated device-loss
drain; they do not claim a real GPU device-loss stress result. The
generator unit test compares the old/static command manifests/GL names
and the existing host EGL export list.

## Concrete managed integration gate

The static host queue is only one part of the required change.
`BrowserAngleGles.Session.Dispatch` currently relies on synchronous
compound operations. There are 41 `Call` sites, several of which issue
multiple GL state queries, update the session, then marshal input/output.
A Promise cannot be inserted at the existing `Call` boundary while
leaving the caller's stackalloc spans and synchronous frame live.
Replaying a dispatched ioctl after an async result is incorrect (GL
effects, context operations, fence allocation and outputs may repeat).

The next independently verifiable stage must address:

1. **Full managed ioctl transaction lifetime.** Split static selection
   from the default inode via the existing `ICooperativeHostIoctl`
   capability. Use owned command/argument buffers and resumable
   continuations. Serialize the entire compound ioctl, not only each
   individual native call. A sequence such as PBO binding query,
   row-pitch query and texture submission must retain the original
   consistency and validation; a different task must not interleave a
   state change between them.
2. **Guest and output ownership.** Validate all user pointers with the
   existing checked MMU API. After a suspension, before accessing Guest
   CPU/address space, check task retirement and actual process/address
   space ownership. Copy output back through the original range checks;
   never publish the ANGLE host pointer. Retain imported image/buffer
   file references *before* suspension, release on failure, and preserve
   context/share-group lifetimes, GL Map staging cleanup and all
   original error behavior.
3. **Teardown as asynchronous host work.** `GlesInode.Release`,
   `Session.Dispose`, `Surface.Release` and the display inode can
   currently call ANGLE synchronously. Another context may have a
   suspended JSPI call at that time. The scheduler must own/track
   deferred cleanup and hold file/resource references until it drains;
   a host timeout or Guest signal must not release an active source.
   The current host queue prevents reentry but cannot make these
   synchronous C# disposal sites safe by itself.
4. **Fences and display.** `BrowserGpuCompletion.Submit` currently
   assumes synchronous submission acknowledgment from the independent
   Worker. Preserve real submission failure and queue retirement;
   defer static submission rather than fabricate completion or block
   its own Worker. Adapt display create/present/destroy at the same
   ownership boundary. No mixed old/static context IDs.
5. **Data source.** The existing JS marshaler accepts SAB/independent
   owned payload views. If both sides use the unified heap, retain
   bounded owned payload storage and refresh heap views after growth
   and after native allocation/await. First qualify the complete static
   fallback transport. Then reuse a validated, pinned
   `GuestMemory.TryBorrowResidentInput` lease for the entire eligible
   call. The 0045 external source currently requires SAB; a bounded
   scatter source is needed when a tight image spans multiple 4 MiB
   MMU backing pools. Direct contiguous C pointers are not a substitute
   for noncontiguous segments. The final mapped write must consume
   segments in order, with checked offsets/length, unchanged GLES
   validation and confirmed consumption before release. No arbitrary
   host memory or fabricated pointer is accepted.

Without these managed changes, enabling the new host queue for an
actual Guest is unsafe. This stage deliberately does not wire it to the
runtime selection or claim to eliminate the Guest MMU → SAB copy.

## Reproduction and evidence

Generate the optional static export binding file alongside the unchanged
manifest; use the Round 16 qualified static archive and Emdawn sources:

```sh
python3 android/angle-webgpu/gles-exports.py \
    graphics/guest/include/GLES3/gl3.h "$commands" \
    --static-props "$bindings"
dotnet publish Podish.Browser -c Release -o "$publish" \
    -p:PodishAngleStaticExports=true -p:AngleStaticBindings="$bindings" \
    -p:AngleArchive="$static_archive" \
    -p:EmdawnGeneratedDir="$emdawn_build/gen/src/emdawnwebgpu" \
    -p:EmdawnLibrary="$emdawn_js"
python3 tests/gles/static-angle-transport/run-probe.py \
    --wwwroot "$fresh_test_site" --commands "$commands" --chrome "$chrome"
# Host-only private C allocation qualification (not a Guest wire):
python3 tests/gles/static-angle-transport/run-probe.py \
    --wwwroot "$fresh_test_site" --commands "$commands" --chrome "$chrome" --direct-source
```

The actual build uses the AArch64 1.5m CPU archive, WasmBlockJit=ON and
the exact pinned .NET/CoreCLR workload used in previous rounds.
Use a fresh copy of the published site for the local test runner, which
adds qualification HTML/JS; the original publish remains unchanged.
The runner can reuse original standalone HTML with `--fixture` and the
original case query. Tests are serial with one browser.

Evidence directory: `podish-static-transport-round18.*`, containing
the full export publish and dispatch, direct-source and all original
case results, including initial failures. Prior evidence is read-only.

| Artifact | SHA-256 |
| --- | --- |
| Reused ANGLE archive | `eb2e873f0b6db1691a0b6591a6a43d5a01414b7f824f93c40c6918d43cf54244` |
| Reused FiberCPU archive | `61556427ca986f4ba091e203b9a7212106deac1bf59295d17753ce210cb6cbca` |
| Full static export native Wasm | `76ca50089f88f91d6be678c4bcc831109cbf8d7551e84d9b088c3dd004ccbb13` |
| Full static export native JS | `f7581a570168e56049b546c1a69e2bccd8ce31a51a237c97e51f21a5d24de6ea` |
| Default native Wasm (unchanged) | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Default managed Fiberish.Core Wasm | `fc096bb565637ccc9850dbbeacdf54a8fda405b4a4bbcf3a67e9e933b35d088c` |
| Default standalone ANGLE 0045 Wasm | `e2a18cc2bdd0478693dd003337fb64a64f42d3ed7b8728bad6f87fd1f19de7e6` |
