# Browser GLES: one synchronous scheduler transport

Consolidation of the qualified Shared Sync implementation at baseline
`07fa47a2` (ANGLE patch 0051). This is a code removal, not another
CoreCLR experiment or a new GLES ABI.

## Current architecture

- The emulator Worker runs the ordinary synchronous scheduler loop. The
  separate ANGLE Worker owns ANGLE, WebGPU and its asynchronous callbacks.
- A pending Guest ioctl may still suspend its Guest task, allowing other
  runnable Guest tasks to execute. Terminal receipts, IRQs and bounded
  watchdog polling drive completion at scheduler-owned safe points.
  The managed transaction, file, backing lease, output validation and
  stop/drain ownership remain intact.
- Direct resident texture/Buffer inputs, PBO paths, readback and mapped
  buffers retain the 0051 implementation and its constraints. Small
  commands and ineligible resident transfers use the existing checked
  payload transport **within** Sync, not a second scheduler/backend.
- Native ANGLE and Zink remain unchanged. Native builds do not include
  the Browser-specific host reply pump.

Removed the Default GLES dispatcher, Cooperative scheduler loop and
owner-Worker Promise waits, old static-linked production overlay,
build-time transport properties and URL transport selectors. There is
no production mode selector. The normal Browser build defines its
platform-specific shared-memory ABI automatically. Browser compiled
outputs use the `browser-sync/` suffix to avoid stale alternate builds.
The Vite build also retires generated old transport assets without
clearing the site root or rootfs files.

The old scheduler comparison runner and cooperative static-ioctl probe
are retired. The abandoned JS-driven scheduler-batch and early synthetic
shared-backing experiments are archived, not part of the integration.
The exact historical source and evidence remain reproducible from
`07fa47a2` and the preserved pre-consolidation history
(`archive/gles-passthrough-contract-pre-clean-3502254c`, retained
as a local archival ref). Evidence directory identifiers in these
historical reports refer to external raw evidence, not files
in the repository. The offline comparison analysis and independent
standalone ANGLE/JSPI tests remain, with no production selector.

## Build contract

The Browser target now **requires** the same shared native CoreCLR,
Crossgen2 and WebCIL pack tasks qualified before this cleanup. Native
managed multithreading and Guest SMP have not been enabled. No new
runtime patch is introduced. Browser native CPU and SQLite compile with
`-pthread`, and the canonical Guest Wasm emitter declares the matching
shared memory import; the native emitter is unchanged.

Example with the already qualified shared SDK and toolchain, using
environment variables for local paths (not transport switches):

```sh
dotnet publish Podish.Browser -c Release \
  -p:FiberGuestI386=false -p:FibercpuBakingPreset=1.5m -p:WasmBlockJit=ON \
  -p:PublishReadyToRun=true -p:PublishReadyToRunComposite=true \
  -p:WasmEnableWebcil=true \
  -p:SharedCrossgen2Pack="$SHARED_CROSSGEN2_PACK" \
  -p:Crossgen2Path="$SHARED_CROSSGEN2" \
  -p:_WebAssemblySdkTasksAssembly="$SHARED_PACK_TASKS" \
  -p:WasmCachePath="$SHARED_EM_CACHE"
```

Use the qualified private SDK for `dotnet` itself. The earlier
[shared-memory toolchain report](gles-shared-memory-toolchain.md)
and [synchronous pump report](gles-shared-worker-synchronous-pump.md)
describe the source-built toolchain and runtime contract. A stock
private-memory pack is not a fallback mode. The Browser runtime checks
that its heap is a SharedArrayBuffer. Audit the memory imports of all
published Wasm files with `tests/gles/shared-backing/audit-toolchain.py`.

The upload timing/trace instrumentation and test-only stop controls do
not select an alternative transport. The prior three-mode benchmark is
[historical evidence](gles-current-transfer-modes-benchmark.md),
not a current mode selection guide.

## Qualification

The normal publish was performed with the previously qualified shared
SDK, with no GLES mode properties or URL options. The exact previously
qualified shared CPU archive was reused; SQLite was rebuilt with the
canonical pthread flags and produced the same archive hash. Both the
initial qualified publish and the repeat starting from an empty
generated frontend output had 37/37 shared memory declarations.
The latter contains no old selection strings or stale alternate bundles.
The native runtime is byte-identical to the 0051 reference.

| Artifact | SHA-256 |
|---|---|
| ANGLE Wasm (0051) | `4c707f8a1d7d892e416da015536eada2030788c5fdd2904d4595b39f8b6d55d3` |
| ANGLE JS | `5f79dcef845d9ff9e97b81560d72abba50eca9de0b2dc2fee9968b191b5f454a` |
| ANGLE command manifest | `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c` |
| CoreCLR native Wasm (both publishes) | `edec489d261cfab4199f4b21dd9b3809b6f3093211618c3ea881bca105b3f022` |
| Shared CPU archive (reused) | `30ad9e797349c1b214511eb7a6be8f0f4eb883122bbfd71d841ecce19946218b` |
| SQLite archive (rebuilt) | `987ac62060d9e1b00dfcd9ee24978c884e2473bfd54c8281e43e40feeb0a372a` |
| Qualified Browser R2R | `bfb183390f53605ec2bd5165d591055fd8260e0499a1219832b2d1c8d710d818` |
| Clean-output repeat Browser R2R | `aca458075ba8f4e55aa17fb10c606ddc84c4e22d8251a0942a5634fdf36177c8` |

The clean-output repeat has a different composite R2R hash and matching
startup manifest; all other uncompressed site files have identical
hashes. Its actual GLES3, pending upload stop/drain and pending readback
stop/drain fixtures also passed separately.

- Actual AArch64 Browser GLES3 wire and independent session map/fence/
  close fixture: PASS.
- 2160×2400 RGBA8 and 4096² exact 64 MiB/concurrent/padded ES3:
  PASS; bounds and direct external source validation PASS.
- Resident Buffer validation, PBO direct image, and pending upload
  stop/drain: PASS.
- Tight, clipped, padded, concurrent, output-validation readback and
  pending readback stop/drain: PASS.
- ASTC all 28 formats and independent reference, layered/mutable/large
  checks: PASS.
- Actual transfer benchmark: 420 correctly validated samples, no
  transport selector. This is one qualification run, not a new
  multi-run performance comparison.
- Native .NET suites: 6119 passed, one skipped, zero failed.
  Node: 33 passed. Python targeted tests: 36 passed. Generated ANGLE
  manifest test: PASS.

The first incremental publish exposed stale generated static assets,
followed by the project-reference restore assets path issue. Both
were corrected in the build contract. A later publish without the
private Crossgen2 selection produced mixed shared/nonshared memory
imports and correctly failed at startup; the first log is retained.
The required shared pack selection fixed the actual import audit and
wire tests. No gate was relaxed. Android full-system P03/P02 and
standalone Native device/backend qualification were not repeated in
this cleanup; their earlier results are unchanged.
