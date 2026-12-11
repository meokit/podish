# Shared-linear-memory toolchain audit

2026-12-09. The earlier standalone synthetic shared-backing feasibility
study is retained in historical commit `5346e800`; no production or build
dependency on that superseded fixture remains.
This investigation is read-only with respect to production source
and installed SDK. No binary metadata or validation checks were modified.
The original default Podish/browser transport is unchanged.

## Summary

The native CPU and SQLite archives can be rebuilt with the official
pinned Emscripten shared-memory compilation setting without turning
on Guest SMP. The current CoreCLR runtime pack is still incompatible.
Changing only the final Wasm memory declaration or metadata is
insufficient: the runtime ABI, native link feature requirements,
and independently generated Wasm code modules must all agree.

## 1. Actual object and executable audit

SDK 12.0.100-alpha.1.26604.107, Emscripten 6.0.2.
The read-only [audit tool](../tests/gles/shared-backing/audit-toolchain.py)
parses the archives' actual member `target_features` records and
the memory signatures of executable modules. Count all objects and
record missing metadata/parse errors; a positive subset does not
qualify an entire archive.

| Archive | Objects | +bulk-memory | +atomics | explicit -shared-mem |
|---|---:|---:|---:|---:|
| original libfibercpu.a | 168 | 168 | 0 | 40 |
| original libsqlite3.a | 2 | 2 | 0 | 1 |
| libcoreclr_static.a | 397 | 396 | 0 | 246 |
| libcoreclrpal.a | 20 | 20 | 0 | 10 |
| libcoreclrminipal.a | 5 | 5 | 0 | 1 |
| libBrowserHost.a | 1 | 1 | 0 | 0 |
| freshly rebuilt libfibercpu.a | 168 | 168 | 168 | 0 |
| freshly rebuilt libsqlite3.a | 2 | 2 | 2 | 0 |

No archive-member parse failures; one original libcoreclr_static
member lacks target feature metadata. Other selected native library
results and member list are in abi-audit.json. The presence of
`-shared-mem` on actual code (e.g. arm_direct_jit.cpp.o and
ProcessEnvironment.cpp.o), not just a current JS constructor flag,
is why rewriting the final memory declaration isn't a defensible
production solution.

Actual previous diagnostic executable:
- dotnet.native.4ezktecktr.wasm: defined non-shared memory min=8192,
  max=65536 64KiB pages.
- Podish.Benchmarks.r2r.s3bkwmkkx4.wasm: imports
  webcil.memory, non-shared min=33, no declared maximum.

Fresh source-compatible CPU build used existing 1.5m AArch64 preset,
AArch64 Wasm JIT on, GPR pin off, i386 off, Guest SMP off,
official `-sSHARED_MEMORY=1` on C and C++ compilation in a new
external CMake/Ninja build. No source patches, no manual metadata
editing. Existing pinned SIMDE/unordered_dense sources reused
read-only. SQLite rebuilt from same pinned 3.50.4 amalgamation and
OPFS VFS with the project settings and same shared compiler flag.
This is a static object compile PASS, not a runtime or JIT execution
qualification. Result SHA256:

- CPU `8ca4424e8cad0b1c3caedf9f406510e16678f16a3e800a18a8f0024e3886274c`
- SQLite `987ac62060d9e1b00dfcd9ee24978c884e2473bfd54c8281e43e40feeb0a372a`

Then staged a fresh real AArch64 Browser scheduler benchmark using
these new archives and `-p:EmccFlags=-sSHARED_MEMORY=1` (both native
callhelper compilation and link), plus the previous private copy
of the Emscripten sysroot/cache. Link still exit 1. Explicit
`--shared-memory` rejection now names CoreCLR
`namespaceutil.cpp.o` rather than `arm_direct_jit.cpp.o`.
CoreCLR/PAL also needs pthread mutex and TLS symbols unavailable
in this ww configuration. Full error list preserved; runtime
did not launch. Do not consider the freshly built CPU and SQLite
archives production-ready independently of the other consumers.

## 2. Generated JIT modules: an independent blocker

Repository `libfibercpu/src/jit/wasm_builder.h`
`WasmCodeEmitter::SerializeModule` emits a min-only memory
import. `wasm_runtime.cpp` instantiates this generated module
against actual owner wasmMemory and uses a typed-array snapshot
only for the short module code when memory is shared.

The read-only import qualification exercises the **real current
AArch64 emitter** on a synthetic owned scalar word, not a Guest
or production runtime. Independently authored WAT declares an
appropriate shared memory import and the same simple operation.
Compile each normally; never patch the old bytes to pass validation.

| module | private memory | shared memory |
|---|---|---|
| current generated AArch64 module | value 0x12345678 PASS | expected WebAssembly.LinkError |
| independent shared-declared module | expected LinkError | value 0x12345678 PASS |

All four expected outcomes established with Node 22.21.1.
When selecting a shared runtime, libfibercpu's code generator
needs a corresponding explicit memory import contract and validation
of actual shared memory limits, rather than assuming min-only.
Native C++ recompile alone wouldn't fix this. The correct generated
module must retain all address checking and ordinary guest semantics.
Do not use the tiny test fixture as full guest JIT correctness evidence.

## 3. Exact pinned upstream CoreCLR paths

Runtime pack nuspec identifies the dotnet/dotnet VMR source
commit `2c710a85cf2a12e36008753b80ec6f6029294193`.
Fetched that commit's tree using a filtered external git fetch;
read exact pinned source, not current main.

- [CoreCLR CMakeLists](https://github.com/dotnet/dotnet/blob/2c710a85cf2a12e36008753b80ec6f6029294193/src/runtime/src/coreclr/CMakeLists.txt):
  CoreCLR Wasm defaults to single-threaded unless multithreading
  explicitly selected.
- [eng/native.wasm.targets](https://github.com/dotnet/dotnet/blob/2c710a85cf2a12e36008753b80ec6f6029294193/src/runtime/eng/native.wasm.targets):
  WasmEnableThreads selects FeatureMultithreading and threads
  dependency variant, while the native pthread flags in this
  branch of the source remain a TODO comment. The installed
  CoreCLR-specific app relink targets do not select a threaded
  CoreCLR pack. Do not assume setting WasmEnableThreads at app
  publish alone is a supported solution.
- [WebCilObjectWriter](https://github.com/dotnet/dotnet/blob/2c710a85cf2a12e36008753b80ec6f6029294193/src/runtime/src/coreclr/tools/Common/Compiler/ObjectWriter/WebCilObjectWriter.cs):
  the R2R `WriteMemoryImport` emits webcil.memory with HasMin.
  [WasmNative](https://github.com/dotnet/dotnet/blob/2c710a85cf2a12e36008753b80ec6f6029294193/src/runtime/src/coreclr/tools/Common/Compiler/ObjectWriter/WasmNative.cs)
  enumerates min and min+max, encodes the latter's maximum;
  no shared memory type yet. The audit of the actual R2R verifies
  the resulting signature. This requires a coherent source-level
  R2R writer/loader design if the code module is instantiated
  against shared linear memory; actual shared CLR loader execution
  has not been proven.

## 4. Next engineering gate and postprocessing decision

Use the exact pinned source commit and a matching explicit shared-memory
runtime build. The native ABI choice (pthread-compatible Emscripten
libraries vs a separate shared-only runtime variant) must be consistent
throughout; native pthread support and enabling managed/Guest SMP are
distinct. The official source build guide is
[Building CoreCLR for WebAssembly](https://github.com/dotnet/dotnet/blob/2c710a85cf2a12e36008753b80ec6f6029294193/src/runtime/docs/workflow/building/coreclr/wasm.md).

A proper build requires matching C/C++ compile + link settings,
CoreCLR/PAL/system libraries, JS memory creation/growth, and
compatible managed R2R/dynamic code imports; explicitly preserve
single-owner scheduler choice and validate guest JIT. First
establish minimal managed startup, P/Invoke, GC, memory growth,
R2R execution, and async/synchronous host entry behavior, then
a real single-vCPU guest and scoped resident upload. Actual
full custom runtime build is not completed in this phase.
Do not simply modify native Wasm metadata to erase the incompatible
features or skip linker validation; a successful browser parse alone
would not establish the managed runtime's correctness. For a source-
qualified generated Wasm module an explicit matching import declaration
is necessary, but must be an authenticated part of the generator
contract, not an indiscriminate postprocessor over mismatched binaries.

## Evidence

`podish-shared-toolchain.hVPBx1/`: abi-audit.json,
fresh CPU/SQLite compile logs, audit and archives, fresh staged
manifest, publish.log + exit1, pinned source tree/file excerpts,
jit-import module binaries and Node results. Original two failed
attempts and independent three-case real WebGPU proof remain in
previous separate evidence directory. No new Chrome/system run in
this phase because real shared CoreCLR link failed.

Reproduce the isolated import check:
```sh
clang++ -std=c++20 -O2 -Ilibfibercpu -Ilibfibercpu/src \
  tests/gles/shared-backing/jit-import-probe.cpp -o "$E/jit-import-probe"
"$E/jit-import-probe" "$E/current-jit.wasm"
"$WASM_AS" --enable-threads tests/gles/shared-backing/shared-import-probe.wat \
  -o "$E/shared-match.wasm"
node tests/gles/shared-backing/check-jit-import.mjs \
  "$E/current-jit.wasm" "$E/shared-match.wasm"
```
