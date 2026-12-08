# Static ANGLE in the Podish browser runtime (Round 16 feasibility)

Baseline: `b4124cc6` (Round 15 qualification, ANGLE patch 0045).
This is a **host-only, opt-in link and rendering probe**, not a replacement
GLES transport. The existing WebGPU Worker, shared-buffer command transport,
external upload optimization, Native paths and Guest ABI are unchanged.
No ANGLE patch or MMU/scheduler change is included.

## Result

The actual Podish browser project (including its AArch64 FiberCPU archive,
SQLite and CoreCLR) can be relinked with pinned ANGLE and Emdawn in one
non-shared Wasm linear memory. A smaller independent CoreCLR project
exercises the same archive and link options. Both use a single Worker for
the runtime and native ANGLE exports, not the standalone GPU Worker.

The tests start managed code, allocate a private eight-byte readback buffer,
and invoke the linked ANGLE native ES2 and ES3 draw/readback probe as an
awaited host export. The small CoreCLR project allocates with
`NativeMemory.AllocZeroed` and checks the pixels in C#; the actual Podish
project allocates using its own native allocator and checks the pixels in
its current JS heap. Podish's managed `GetRuntimeInfo` export works before
and after the real GPU calls. Both invoke the original native probe's
cleanup path. No Guest is running during these tests.

Both variants pass after growing linear memory from 536,870,912 to
644,284,416 bytes. The growth test reserves and frees a bounded native test
allocation; it uses the refreshed heap view and touches only its own first
and last byte. It proves ordinary growth before GPU calls, **not** growth
during an asynchronous Guest operation.

## Toolchain and failed attempts

- .NET SDK: `12.0.100-alpha.1.26604.107`, CoreCLR runtime pack
  `12.0.0-alpha.1.26604.107`. The installed Emscripten workload pack is
  named 6.0.2, but the selected executable reports Emscripten **6.0.3**
  (`6ea9c28c38cdd40c1032fa04400c9d16230ee180`).
- Standalone ANGLE uses Emscripten 5.0.6. Do not mix its object files or
  system headers with the CoreCLR toolchain. Rebuild all 295 ANGLE graph
  objects and the Emdawn C++ wrapper, using the same compiler as the
  native runtime re-link. Source revisions and patches are unchanged
  (ANGLE `3a08fe158c95b95504fc913b3f499951adf1f92a`,
  Dawn `0fcc604ef839dc3681bc7e6d49c97856b739d99b`, patches through 0045).
- Attempt 1: ANGLE's normal `-sUSE_ZLIB=1` asks to fetch/build the
  Emscripten zlib port. The pinned workload's frozen cache rejects this.
- Attempt 2: compile using Chromium's zlib headers; archive succeeds but
  strict linking fails with unresolved `Cr_z_*` symbols. CoreCLR's
  `libz.a` exports the ordinary names (verified with llvm-nm).
- Attempt 3: adding the old entire Emscripten sysroot to the include
  search breaks libc++/C header ordering. This attempt is rejected.
- Attempt 4: isolate only the prior standalone port's **unprefixed**
  zlib 1.3.1 `zlib.h` and `zconf.h` pair, link CoreCLR's existing
  libz, and rebuild all objects. No duplicate zlib or old SDK C++ ABI.
  Strict undefined-symbol checking succeeds in both projects.
- The linked Emdawn generated JS table/signature/structure libraries,
  WebGPU JS library, and 0044/0045 JS helpers are kept at the pinned
  revision. The SDK linker also retains its native Wasm EH and SIMD
  options. This establishes compatibility for the exercised functions;
  it is not a proof of every C++ ABI or all GLES operations.

The original test's four exact pixel pairs:

| ES version | pattern | center | corner |
| --- | --- | --- | --- |
| 2 | 0 | 255,0,0,255 | 0,0,255,255 |
| 2 | 1 | 12,168,64,255 | 219,32,112,255 |
| 3 | 0 | 255,0,0,255 | 0,0,255,255 |
| 3 | 1 | 12,168,64,255 | 219,32,112,255 |

Real browser renderer: `ANGLE (WebGPU, WebGPU, )`.
All eight draws/readbacks per invocation (four into the external test
allocation plus the original four native checks) report GL error 0.

| Qualification | Result |
| --- | --- |
| Archive rebuild and strict link (minimal CoreCLR) | PASS |
| Actual Podish release publish with FiberCPU | PASS |
| ES2/ES3 real GPU draw and readback, both variants | 4/4 each, PASS |
| Repeat with linear memory growth, both variants | 4/4 each, PASS |
| Existing default MSBuild evaluation, no JSPI or ANGLE archive | PASS |
| Frontend Node tests | 17/17 |
| Generated GLES contract check, Python ABI tests | PASS, 16/16 |
| Native and Browser full Guest, P03/P02, texture/ASTC regressions | Not run |
| Guest MMU upload with one CPU copy | Not implemented or claimed |

Native and Browser past acceptance and P02 non-PASS remain historical
results. The default runtime does not include these experimental imports.
There is no change to the production Guest GLES behavior. Full Guest
testing is a separate prerequisite for any replacement backend.

## Reproduce

First produce the normal pinned patched source graph with the existing
`android/build-angle-webgpu-wasm.sh`. Keep the existing build root read-only.
Configure the .NET workload Emscripten executables and its matching cache
exactly as for the CoreCLR publish, rather than activating the standalone
5.0.6 SDK. Use the prior unprefixed standalone zlib header pair (not the
Chromium-prefixed headers). Then:

```sh
export EMDAWN_WEBGPU_SOURCE=/path/to/pinned/dawn/third_party/emdawnwebgpu/pkg/webgpu/src/webgpu.cpp
tests/gles/static-angle-coreclr/build-archive.sh \
    "$angle_graph" "$patched_angle/include" "$emdawn_build" \
    "$unprefixed_zlib_headers" "$fresh_archive_dir"

dotnet publish tests/gles/static-angle-coreclr/StaticAngleProbe.csproj \
    -c Release -o "$small_publish" \
    -p:AngleArchive="$fresh_archive_dir/libangle-webgpu.a" \
    -p:EmdawnGeneratedDir="$emdawn_build/gen/src/emdawnwebgpu" \
    -p:EmdawnLibrary="$(dirname "$EMDAWN_WEBGPU_SOURCE")/library_webgpu.js"

dotnet publish Podish.Browser -c Release -o "$podish_publish" \
    -p:PodishAngleStaticProbe=true \
    -p:AngleArchive="$fresh_archive_dir/libangle-webgpu.a" \
    -p:EmdawnGeneratedDir="$emdawn_build/gen/src/emdawnwebgpu" \
    -p:EmdawnLibrary="$(dirname "$EMDAWN_WEBGPU_SOURCE")/library_webgpu.js"

python3 tests/gles/static-angle-coreclr/run-probe.py \
    --wwwroot "$small_publish/wwwroot" --chrome "$chrome" --grow
python3 tests/gles/static-angle-coreclr/run-probe.py \
    --wwwroot "$podish_publish/wwwroot" --chrome "$chrome" --podish --grow
```

The actual test used the same Round 15 prebuilt AArch64 1.5m FiberCPU
archive (`FiberGuestI386=false`, `FibercpuBakingPreset=1.5m`,
`WasmBlockJit=ON`, `PodishBootProfile=true`, `FiberishSkipNativeBuild=true`).
The experiment's flags are only selected by `PodishAngleStaticProbe=true`;
the regular publish does not link ANGLE or add JSPI. The probe exports
only the native draw/cleanup entry points, not a complete GLES API.

## Exact artifact identity

SHA-256:

| Artifact | SHA-256 |
| --- | --- |
| ANGLE static archive | `eb2e873f0b6db1691a0b6591a6a43d5a01414b7f824f93c40c6918d43cf54244` |
| Reused FiberCPU archive | `61556427ca986f4ba091e203b9a7212106deac1bf59295d17753ce210cb6cbca` |
| Small linked native Wasm | `ce087097125f66d204d99c9f23a2f8ce9111be968d4ad680203617091670d755` |
| Small linked native JS | `d79fd5f555093eacf9a87ff360a731966947e5d6c2fc95cf4815b60398b6441c` |
| Podish linked native Wasm | `6b14565371fe9b8c00cd9c82c08565c8075914eeb0f45ad43209ea1aa3a7f692` |
| Podish linked native JS | `830771afd08a0942caee42d35b45821ec9df45a18ef2e6eddee90f15c12b6884` |
| Round 15 baseline native Wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Round 15 standalone ANGLE Wasm | `e2a18cc2bdd0478693dd003337fb64a64f42d3ed7b8728bad6f87fd1f19de7e6` |

Both linked binaries have one memory: initial 8192 pages, maximum 65536
pages, not shared. Actual Podish probe module size is 7,005,294 bytes
(old separate native and ANGLE modules total 8,740,432 bytes). These
numbers are not a shipping-size improvement claim: linker dead stripping
keeps only the probe GLES entry points, not the entire production surface.

Evidence is in a fresh `podish-angle-static-round16.*` qualification
directory. Preserve the failed archive/link logs alongside the successful
`archive-v4`, `publish-v4`, `podish-publish`, `coreclr-final` and
`podish-final` results. Prior qualification artifacts are read-only.

## Architecture decision and next gate

Static linking puts both native code paths in the same Wasm linear address
space and removes the need for a separate shared-memory MMU pool merely to
make the *bytes* visible. It does not automatically make arbitrary Guest
pages valid ANGLE input, give WebGPU access to Wasm memory, or eliminate
copies in GLES validation/backends. A successful host draw does not prove
that a suspended CoreCLR/guest CPU stack can safely resume.

The critical remaining issue is scheduling. The current
`BrowserAngleGles.GlesInode.IoctlAsync` has an async fence retirement path
for `GlFinish`, but most operations still enter a synchronous
`DispatchIoctl`. The browser scheduler also currently waits synchronously
via `BrowserSchedulerHostBridge.WaitForEvent`. Running ANGLE in the same
Worker cannot use the old `Atomics.wait` GPU RPC on that Worker: the
WebGPU Promise would need the very event loop that is blocked. The probe
instead calls a JSPI-enabled native export from JS **after managed startup
has yielded**. The runtime's Emscripten link reports JSPI experimental.

Proposed next gate: a contained async Guest ioctl qualification, not
global suspension of a live managed/JIT call or uncontrolled reentrancy.

1. Determine the safe scheduler yield/completion boundary and prove that a
   synthetic async host operation retires one paused Guest syscall while
   the Worker event loop remains responsive. Keep context serialization,
   stopping, timeout, interruption, and resource release semantics.
   Do not assume all native exports are synchronous or use a new busy wait.
2. Prove real WebGPU EGL/GL/readback/fence calls at that boundary in a
   separate opt-in transport, before adopting it for a running Guest.
   No overlapping operations on the same current context or EGL state.
3. Only then use the existing checked `TryBorrowResidentInput` lease for
   a tightly bounded input-only ordinary RGBA8 upload. The normal guest
   pointer permission/span/ownership checks and GLES verification stay in
   place. The same-memory host source can be consumed without the command
   payload SAB and without an ANGLE heap bounce, using the actual mapped
   range path from 0043/0044/0045 where eligible. Noncontiguous pages need
   ordered, checked source segments; unsupported sources retain the
   original safe fallback. Keep leases through confirmed consumption or
   cancellation, and never retain stale JS heap views across growth.
4. Measure the actual Guest path and run the full existing gates, including
   strict padded unpack, ASTC/PBO, readback, fences, P03 and historical
   P02 requirements. Preserve failures and retain independent Worker
   backend until equivalence is established.

The target remains two-to-one CPU copies (MMU backing directly to mapped
WebGPU staging, then GPU copy). Neither a one-copy texture measurement nor
Guest-visible performance has been demonstrated by this round.
