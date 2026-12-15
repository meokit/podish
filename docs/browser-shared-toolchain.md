# Browser Shared Sync: locked build and CI

This is the build contract for the sole production Browser transport from
`c3af2d78`. It does not select another GLES transport, change the guest ABI,
enable CoreCLR managed threading, change Native CPU/GLES builds, or combine
ANGLE and CoreCLR into one module.

## Why a new lock

The previous qualified private SDK was invaluable for the shared-memory
experiments, but was not a reproducible distribution: the directory advertised
.NET 12 packs while the internal Emscripten version markers contained
`*-11.0.0-dotnet`. The corresponding official .NET 12 NuGet packages actually
contain `*-12.0.0-dotnet`; the LLVM binaries also differ. Therefore the old
private SDK is not copied into CI, and its experimental runtime hashes are
historical, not the expected hashes of this builder.

The new [lock](../Podish.Browser/scripts/shared-toolchain.lock.json) identifies
11 public SDK/workload/tool/dependency archives by exact URL, byte length and
SHA-256. Its SHA-256 is
`1fbc2b5adf96f98c35db0b382d8b0b33cf5336f318be097e6b66970d97f9a502`.

| Component | Locked source/version |
| --- | --- |
| Host SDK | 12.0.100-alpha.1.26604.107, public ci.dot.net nightly |
| Browser runtime / Wasm SDK / pack tasks / stock host Crossgen2 dependencies | 12.0.0-alpha.1.26604.107, official public dotnet12 feed |
| CoreCLR, Crossgen2 and WebCIL source | dotnet/dotnet VMR `2c710a85cf2a12e36008753b80ec6f6029294193` |
| Source changes | existing `tests/gles/shared-clr/pinned-dotnet-shared-webcil.patch`, exact SHA in lock |
| Emscripten | .NET 12 6.0.2 SDK, cache, Node and Python packs at 12.0.0-alpha.1.26575.1 |
| ICU / timezone build inputs | locked public transport packages |
| ANGLE (independent) | existing ANGLE `3a08fe158c95b95504fc913b3f499951adf1f92a`, Dawn `0fcc604ef839dc3681bc7e6d49c97856b739d99b`, depot_tools `6b4124cfaa6b07ec7c2669ea7280ff554468aec8`, separate emsdk `948c31acd3f369a5da276e33ab2ed57108c165e5` / 5.0.6; existing patch stack through 0051 |

The builder uses the official SDK host and public workload packages, compiles
the patched native runtime, browser host and runtime libraries with
`-pthread` and managed threading disabled, builds the modified Crossgen2 and
WebCIL serializer from the same source, and installs the latter in both the
Wasm SDK and pack task. It never edits a linked Wasm module. The rest of
Crossgen2/pack-task dependencies originate in the pinned official packs or
the same VMR build graph. Ordinary restore/build dependencies use the
repository and VMR upstream package configurations and lock files; this is
not a fully offline or bit-for-bit reproducible build across different
host-tool/compiler environments. CMake, Ninja, Node and npm versions are
recorded in the generated manifest.

## Local build

macOS arm64 is currently the only qualified builder platform.
Build prerequisites include Git/curl, Python 3.12+, Node 22.21.1, CMake and Ninja.
Default AArch64 and dual SMP publishes also use WABT's `wasm-objdump`
(`brew install wabt`, tested with 1.0.39). The Release publish generates
the [guarded interpreter loop](browser-dispatch-study.md#default-guarded-dispatch)
before fingerprinting and compression. Use `publish --no-guarded-dispatch`
to keep the original handler table. Single-vCPU builds and i386-only builds
skip the transform. For profiling a guarded publish use the symbol map in
`wasm/for-publish/guarded/dotnet.native.js.symbols` under the matching
Browser intermediate build directory.

Browser Netstack also requires rustup with the qualified stable Rust 1.99.1,
`rust-src`, and `wasm32-unknown-emscripten`. Install the pinned version and
select it for the Browser cross-build (this does not change the Native build):

```sh
rustup toolchain install 1.99.1 --profile minimal --component rust-src --target wasm32-unknown-emscripten
export NetstackRustToolchain=1.99.1
```

The default `stable` alias is accepted when it resolves to Rust 1.99.1 and
already has the two prerequisites. See [Netstack shared WASM qualification](browser-tailscale-derp-design.md#75-browser-静态链接与真实浏览器隧道自检2026-12-10)
for the required atomics and non-legacy exception handling flags and the
Playwright smoke test.

Run from the repository root, using a fresh external toolchain directory:

```sh
export TOOLCHAIN="$HOME/.cache/podish/browser-shared"
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" --jobs 4 bootstrap
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" verify
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" --jobs 4 publish --out artifacts/browser
```

Bootstrap uses a hash-checked download directory, an isolated SDK and NuGet
cache, and a checkout of the exact public VMR revision. A completed bootstrap
has a relative-path SHA-256 manifest covering the installed SDK/packs,
source-built tools and pristine Emscripten cache. On subsequent bootstrap or
publish, missing, extra or changed files fail verification; do not repair
a cache by updating its manifest. Incomplete bootstrap roots are rejected;
choose a new root (verified download files can be reused). Publish uses
an isolated writable copy of the Emscripten cache and lock-keyed CPU/SQLite
native build directories. It requires a new output directory and publishes
from a temporary sibling only after successful qualification; failed staging
directories are retained for diagnostics.

Publish is composite R2R + WebCIL, 1.5m tables and Wasm JIT.
The default `--guest-arch dual` includes both i386 Linux and AArch64 Android;
Podish Pages requires this profile. Andish and the AArch64 GLES qualification
CI use `--guest-arch aarch64` explicitly. `--guest-arch i386` builds a Linux-only
runtime. Every Browser profile runs the guest scheduler through synchronous
RunSlice calls. Both profiles that include AArch64 use grouped JIT for Android.
Native CPU build directories are separated by profile.
For existing Android boot profiling use `publish --boot-profile --out ...`;
this is instrumentation, not an alternate transport. MSBuild itself rejects
missing lock, non-composite/non-WebCIL builds and mismatched toolchain paths
(SDK, Crossgen2, WebCIL pack tasks, Emscripten SDK/Node/Python, runtime and
targeting packs). Stock SDKs remain the Native build contract.

For GPU use, independently build and stage ANGLE using
[the Browser README](../Podish.Browser/README.md). The generated module
manifest hashes checkout inputs and output files. No existing local ANGLE
binary is a CI dependency.

## ABI and real guest gates

The ABI audit is read-only and fail-closed. It checks the exact logical
inventory of fingerprinted Wasm modules recorded in `audit_shared_browser.py`.
Use `--smp` when auditing the default AArch64 and dual builds. These also include
`System.Collections.Immutable` for [SMP](browser-smp.md). For single-core builds
(`publish --no-smp`, i386-only or hot profiling), omit `--smp`.
All must import one wasm32 shared memory (flags 3,
maximum 65536 pages); the runtime owns env.memory with initial 8192 pages,
and all WebCIL/R2R modules import webcil.memory with compatible minima.
Duplicates, missing/extra/nested modules, mismatched memories and orphan or
inconsistent gzip/Brotli Wasm variants are rejected. The SilkFS metadata worker
(`podish-silk-db.wasm`) and optional ANGLE module each define private memory.
The audit checks these separately and hashes their companion scripts.
The JSON report records file SHA-256 and memory metadata. It is not a
signature or full runtime correctness proof.

CI builds or verifies the locked CoreCLR SDK and separately builds or
verifies the pinned ANGLE module from its existing source pipeline. Cache
keys include the lock, builder and patch (and for ANGLE the build scripts,
patches, GLES headers and ABI generator inputs). There is no stock-Wasm
fallback. It then performs the same guarded publish and ABI audit, builds
the ordinary native CLI for fixture image import and compiles the actual
AArch64 guest with hash-checked Zig 0.15.2. The existing
`run-browser-godot-es3-wire.sh` runs real Chrome/WebGPU and requires the
guest protocol/pixel/exit/canvas checks. The ANGLE files are bundled and
the final ABI audited again. Only a successful wire and final audit can
produce the Browser publish artifact. Wire diagnostics are captured even
on failure. Native solution projects keep their existing host SDK and
NativeAOT jobs.

## Local qualification

Evidence identifier `podish-formal-toolchain-retry.PfheWp` is an external
raw evidence directory, not a prerequisite or a shipped artifact. The
first public-source bootstrap attempt, `podish-formal-toolchain.EKgeTN`,
failed because EMSDK_PATH was unset; the log is retained. A fresh retry
used the locked public input bytes, clean VMR checkout and corrected
environment, and completed source build. The application was published
from a separate fresh source tree, with full native CPU and SQLite
compilation (no skip-native-build). Bootstrap and publish took roughly
four and three minutes respectively on the local machine, not CI timings.

| Qualification | Result |
| --- | --- |
| Public-input bootstrap and cache replay in another directory without the source/download trees | PASS |
| Toolchain manifest completeness / after-publish verification | 17,712 files, PASS |
| Wrong stock Crossgen2 path, wrong Emscripten path, absent root | rejected by MSBuild |
| Old private WebCIL-memory publish | rejected by ABI gate |
| Fresh actual framework ABI | 37/37, 74 compressed variants identical to raw |
| Actual independent ANGLE ABI and command manifest | PASS |
| Actual GLES3 AArch64 wire | PASS, exit 0, pixel and canvas, Apple Metal-3 adapter |
| Concurrent large texture wire | PASS, 4096² RGBA8 exact 64 MiB, 16 MiB other limit, unchanged-on-error, padded unpack and canvas |
| Resident buffer wire | PASS, data/subdata/map/flush/bounds |
| Readback wire | PASS, tight/clipped/padded readback, guest exit 0 |
| Readback stop fixture | PASS, submit/stop/fallback/settled; fixture expects terminated guest exit 1 |
| .NET existing tests (ordinary host runtime, existing Native libraries) | 6,123 passed, 1 skipped |
| Python native tooling / ABI / GLES | 69 + 16 + 20 tests passed |
| Node frontend tests / actual ANGLE command manifest | 25 + manifest check passed |

Exact initial fresh qualified build SHA-256:

| Artifact | SHA-256 |
| --- | --- |
| `dotnet.native.avnmgb3dwi.wasm` | `56aead489dbc63725a9a777f97aec0c7457fd799d61c8af1304035521baee337` |
| `Podish.Browser.r2r.rh09i3qget.wasm` | `bf48d1258dabca6132bdbc5bae1a4739bfac3c7760e8ad7c73c5402bd6f0b149` |
| Fresh libfibercpu.a | `0d548e7aeaf43fd6dd9e7e40676458b483ce0ab143ade6e35e4f4b0d706d2b62` |
| Fresh libsqlite3.a | `a4d478042f2471b295e073e2b12a3d7753a4773d181493538ab11e665230725c` |
| Separate previously qualified ANGLE 0051 Wasm | `4c707f8a1d7d892e416da015536eada2030788c5fdd2904d4595b39f8b6d55d3` |

A cache-only clone in a different external root was verified, then used to
publish both the existing diagnostic boot-profile build and the final normal
build. Both audited 37/37; the final normal build also passed the real GLES3
guest (pixel `64,128,191,255`, exit 0 and canvas). The cache verified unchanged
after publish. The final normal replay's exact hashes are:

| Artifact | SHA-256 |
| --- | --- |
| `dotnet.native.es9fyn32eo.wasm` | `b252913bd29ca3809c318826ddf3216b02cf09cc58192f2329090a9fedb130ed` |
| `Podish.Browser.r2r.h4ffqavlig.wasm` | `af1370a2d51fc1c48c25244d2e4c3984e94fe27c0753cdf3297347d9ccb6f50c` |

The different replay hashes are recorded rather than claiming byte identity
between builds. The local wire used the unchanged, previously source-built 0051 ANGLE module;
this phase did not recompile ANGLE from scratch locally. The subsequent hosted CI qualification of the cold ANGLE build and
real WebGPU is recorded below.
No Android P02/P03 or full game gate was rerun, and older non-PASS evidence
has not been relabeled.

## Hosted CI feasibility and remaining boundary

The SDK, source checkout, restore cache, locked compressed input downloads
and final publish measured approximately 1.8 GB, 1.3 GB, 888 MB, 585 MB and
49 MB respectively locally; source-built Crossgen2, pack task and pristine
cache are about 21 MB, 180 KB and 48 MB. The cache saves only the completed
SDK/tools/cache with the manifest (not the VMR or NuGet restore directory).
No private SDK, private binary service or external upload is needed.
The underlying .NET sources are MIT-licensed; ANGLE and its dependencies
retain their upstream notices/licenses. No redistribution of an unofficial
SDK is proposed.

Two separate macos-latest hosted ARM64 jobs avoid simultaneous heavyweight
ANGLE and CoreCLR builds in one runner. GitHub currently documents the
[standard macOS ARM64 runner](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)
as 3 CPU cores, 7 GB RAM and 14 GB SSD. CI uses two build jobs of parallelism
for the CoreCLR toolchain and allows 120 minutes per Browser job. The
initial PR attempt (#26, job 148138679434) was rejected at allocation
for the retired macos-14 runner configuration; the existing macos-latest
native job in that run reached compilation. Both Browser jobs now use
macos-latest, check arm64 before building and print the actual OS version.
This fixes provisioning, not cold-build qualification.

A read-only inventory of an earlier full ANGLE checkout at the same
pinned revision found about 12 GiB for ANGLE (nearly all third-party
dependencies, including LLVM, VK-GL-CTS, Dawn, SwiftShader and Rust),
1.2 GiB for emsdk, and 762 MiB for depot_tools, before accounting for
all transient downloads and caches. That checkout includes prior native
build outputs (289 MiB); it is not a measured clean hosted-runner peak.
A 14 GB advertised runner therefore has a substantial cold ANGLE disk
risk. The existing gclient pipeline is already shallow and uses pinned
source/DEPS; it still downloads many host/tool/test dependencies.
The separate CoreCLR job has a roughly 5 GiB local builder footprint
including download/restore/source/SDK trees, before Native CLI build,
cache archiving and other transient files. Its cold restore and the
independent Chromium/CIPD/emsdk downloads also need working public
network access. The 7 GB RAM limit makes compiler process parallelism
another hosted-runner risk (CoreCLR toolchain and publish are limited
to two jobs; the existing ANGLE Ninja graph uses its default parallelism).

No dependency or validation gate was removed as part of the runner-label
correction. The actual runner below had substantially more free disk than
the advertised minimum; the existing cold source graph succeeded without
changing dependencies or parallelism. Resource availability can vary. The same strict real
guest fixture is mandatory there: missing usable WebGPU, missing public
preview input, cache corruption or build failure must fail the job and
produce no Browser publish artifact. If a standard runner lacks usable
WebGPU, a suitable GPU-capable runner must be approved and tested; no silent
skip or simulated wire pass is permitted. The coordinator owns the eventual
PR and external CI verification.


## Hosted CI qualification (PR #26)

The first supported-runner cold attempt at public head `c44d200d`, CI
[48257124422](https://github.com/meokit/podish/actions/runs/48257124422),
qualified both Browser jobs from public sources with cache misses. Both
macOS runners reported 95 GiB available on the Data volume.

| Gate | Cold run | Warm replay |
| --- | --- | --- |
| Independent ANGLE build/verified artifact | [13m43s PASS](https://github.com/meokit/podish/actions/runs/48257124422/job/148141492397) | [23s PASS](https://github.com/meokit/podish/actions/runs/48262895841/job/148160970717) |
| Shared CoreCLR build, publish, ABI, real wire and artifact | [22m55s PASS](https://github.com/meokit/podish/actions/runs/48257124422/job/148148518528) | [10m37s PASS](https://github.com/meokit/podish/actions/runs/48262895841/job/148161242171) |

The cold CoreCLR bootstrap itself took 11m31s, publish 5m32s, and the
actual GLES3 smoke step 53s. The warm replay hit both exact cache keys;
CoreCLR rechecked all 17,712 files and reran full publish, ABI, native
importer and the real Chrome/WebGPU guest. Both used an Apple adapter
and produced the expected RGBA pixel `64,128,191,255`, guest exit 0
and a visible canvas rectangle. Cold artifact 16263582956 (28,510,168
bytes compressed) was independently downloaded and audited read-only;
the recomputed report matched the shipped ABI JSON byte for byte
(37/37 shared Wasm and 74 matching compressed variants). Cold CI
exact module hashes:

| Artifact | SHA-256 |
| --- | --- |
| `dotnet.native.3no6bb1kts.wasm` | `3fc93cced0bb48785072ae2ff7504ae55f21b77938a926761dd71e31e11eefd0` |
| `Podish.Browser.r2r.xqpefh6r6c.wasm` | `27134fc99d2f683af254d4e19ebd79408f5aa6a6e3b4a45f9a13c003b725e620` |
| `angle-webgpu.wasm` | `17d800789ade297e7477084453c43e5b56095acd3032c41212f1e53b2305302b` |

The independent ANGLE source/output manifest also passed local
verification after download. The warm Browser artifact is 16264508356
(28,511,136 bytes compressed). Both cold and warm runs preserved wire
diagnostics. These are actual hosted measurements, not estimates from
the local builder.

Non-Browser failures during qualification were retained. The initial
Windows NativeAOT restore had NU1102 because the exact
`Microsoft.WindowsDesktop.App.Runtime.win-x64` preview package was
excluded by source mapping. The official package matches the locked
version and VMR commit, and a fresh exact package download reproduced
the failure before, and succeeded after the narrow mapping change.
The next Windows, Linux and macOS NativeAOT failures were missing
RID-specific native archives at link. The pinned SDK defaults to
optimized AOT publish, which skips the full Build target; the existing
RID archive preparation only ran before Build. The same preparation now
also runs before PrepareForPublish, retaining optimized publish,
NativeAOT, and no-build semantics. A fresh local macOS ARM64 NativeAOT
publish and CLI help succeeded with normal default guest/preset settings.

The final public PR head `6b13afc10e06f702d6f6beebcf267c0c6eabc3d1`
has [all CI jobs passing](https://github.com/meokit/podish/actions/runs/48262895841),
including [Windows NativeAOT](https://github.com/meokit/podish/actions/runs/48262895841/job/148160970765),
[Linux NativeAOT](https://github.com/meokit/podish/actions/runs/48262895841/job/148160970792)
and [macOS NativeAOT](https://github.com/meokit/podish/actions/runs/48262895841/job/148160970836).
The [CPU](https://github.com/meokit/podish/actions/runs/48262895889),
[media](https://github.com/meokit/podish/actions/runs/48262895985)
and [training tooling](https://github.com/meokit/podish/actions/runs/48262895814)
workflows also completed successfully. The PR check rollup is 18 success,
one skipped (the pre-existing conditional training job), zero failures or
pending checks. No validation step was weakened. The hosted tests qualify
this build pipeline and the specific GLES3 smoke, not the historical full
Android P02/P03 gates.
