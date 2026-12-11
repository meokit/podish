# Android 13 image pipeline consolidation plan

## Release bundle handoff (2026-12-11)

The Native and Browser packaging jobs can now share a verified, versioned
two-store artifact created by
[`android/prepare-release-images.py`](../android/prepare-release-images.py).
The exact producer invocation and artifact contract are documented in
[Android release image bundle](../android/README.md#andish-native-and-browser-release-image-bundle).
This is an additive release producer, not a migration of the historical
fixture, overlay and `lite` commands listed below.

The new Browser `webview` trim deliberately retains the matched source
provider/client, preopt and feature; both physical tar blobs have the
software Wayland HAL. The trimmer makes the same other removals as the
existing `lite` profile. Both stores are indexed and content-addressed.
Producer verification checks the original Round 2/NFC Stage 2 checksums,
receipt and pinned build provenance, then the complete release bundle.
Consumers must reject fixtures and must not modify the image paths or blobs.

A real-size local fixture run used the historical secure2 Native 0005 tar
(`5e58e5a42c1fa471eb8d71a71387ecaf97186285d61faab8350d9f61a90b0765`)
and the existing AArch64 HWC
(`c66e2955ce7261f81877acb55e02f7534f0d8438c3f3baf70e618c26556033c9`).
The complete Stage 2 partition/checksum/source receipt was not available
locally, so this was explicitly a fixture, not a newly source-built release.
The preparation and separate full verification passed:

| Store | Physical blob size | Blob SHA-256 |
| --- | ---: | --- |
| Native | 1,219,553,280 B | `396d4d8f37608b274b4a8ef33d0eaee151fed0cba429a49206d14484bcfe73f5` |
| Browser webview | 1,169,766,400 B | `724672ff9aa8dd50827cb6a3ca7b773391b5f2e0041af4e8bf83abf3ca831ee3` |

The default release verification refused the same fixture. The static
gate validates byte-identical WebView/Browser2 payloads and metadata,
feature permissions, Round 2/NFC, native HWC ABI and source selection,
and index offsets (without booting Android). The real-size fixture is
available for runtime testing. A fresh source build on the pinned Linux
builder and both Native and Browser runtime smoke tests remain separate
release gates.

Keep the Linux build and export commands as the producers of the two partition images and two rootfs tars. Give the test host one interface for choosing a verified tar, preparing a store or Native fixture, and appending a diagnostic layer. The first migration target is an existing artifact: the same full Native tar must still boot the Native runner, supply the WebView provider, and serve as a Browser-indexed base for the tailnet harness.

## Inventory

Inventory snapshot on `feature/android13-emulator` at `4f067581d8cb`, 2026-12-11. The inventory counts **33 scripts**: all 21 tracked Python and shell files under `android/`, ten under `scripts/apple/`, one under `scripts/android/`, and the independent Browser ANGLE packaging entry point. Tests, C# consumers, patches, Emscripten JS libraries and native build inputs are outside the script count. Consumer references include the software-display check and tests committed in `3a0a7ceb` and the tailnet file-serving changes in `48af2ac9`.

Each row pairs the latest commit from `git log --follow -- <file>` with a consumer found by searching paths, basenames and imports, including the filename stems passed to `load_script`. Dates are month-day in 2026. **Called** means a code, build or test dependency exists. **Documented** means a runbook gives an invocation or records its artifact. **Historical** identifies a limited-purpose workflow with surviving consumers. These labels describe evidence of use, not the last time someone ran a command.

**Host**: L = Linux x86_64 AOSP builder/exporter. M = local macOS arm64 host. M/L = host-independent Python or a tool with compatible host toolchains. **Entry**: CLI = operator command, helper = ordinarily invoked by another script, hook = Xcode build phase, import = Python interface only.

### Guest images and adapters

Paths in this table are relative to `android/`.

| Script | Input → action and output | Host | Entry | Consumer and use evidence | Last change |
| --- | --- | --- | --- | --- | --- |
| `apply-patches.py` | Clean synced source + pinned external ReDroid patches + in-tree series → check in temporary Git indexes, then optionally apply to project working trees | L in full build | CLI/helper | Called twice by `build-stage2-images.sh`. Standalone command in Android README | 12-04 `a05f67d8` |
| `build-stage2-images.sh` | Clean source, ReDroid checkout, fresh output, Podish commit and job count → matching system/vendor images, preopt files, patch hashes, logs and APK verification | L | CLI | Documented full build in Android README. Latest change added the secure-build checks | 12-09 `d004d8fb` |
| `export-stage2-rootfs.sh` | Built product directory + fresh artifact directory + optional verification profile → mount partitions serially, archive, trim, verify and checksum both images, both tars and JSON | L, root + loop | CLI | Documented Stage 2 and Round 2 export. Calls trim and verify | 12-07 `4831b93b` |
| `trim-browser-rootfs.py` | Uncompressed Native tar → physically smaller PAX tar with path removals, low-RAM properties, init rc and feature XML | M/L | CLI/helper | Called by exporter, imported by verifier, standalone Browser README command | 12-05 `07c4d856` |
| `verify-stage2-rootfs.py` | Matched Native and Browser tars → check retained metadata, critical payloads and guest policy, emit JSON. Optional Round 2/NFC checks | M/L | CLI/helper | Called by exporter, imported by comparison and `test_stage2_rootfs.py` | 12-07 `4831b93b` |
| `compare-stage2-rootfs.py` | Baseline and candidate tar → JSON of added, removed and resized paths, payload totals and tar overhead. Equal-sized edits are invisible | M/L | CLI | Historical Round 2 A/B accounting, still documented in Android README and loaded by `test_stage2_rootfs.py` | 12-07 `b190684b` |
| `prepare-stage2-browser-image.py` | One physical tar + new directory → index a private copy, set Android metadata, verify offsets/links/digests, write `image.json` and `index-verification.json` | M/L | CLI | Called by Stage 2 tests. Tailnet design §17.10 also uses it on the full Native tar | 12-07 `c8144948` |
| `prepare-stage2-native-fixture.py` | Full tar + graphics services directory + dotnet/CLI → imported `android-state`, `android-trial` bind mounts and `fixture-provenance.json` | M in qualified runner, needs matching CLI | CLI | Stage 2 test imports it. Native lifecycle, physical-present and S03 runbooks consume the layout | 12-07 `5edfa725` |
| `append-framework-overlay.py` | Indexed base manifest + layer tar → new store with linked base files, copied digest-named overlay blob/index and ordered manifest | M/L | CLI/import | Called by Native and Browser game runners, Android storage fixtures and both Chrome exit-node harnesses. Native imports its keyword-only exception | 12-07 `6c6a9c7e` |
| `prepare-browser-zygote-image.py` | Stock-derived index with the exact lazy primary-Zygote rc → one eager-rc tar, appended store and before/after manifest | M/L | CLI | Historical, likely one-time per legacy image. Browser README and `test_browser_zygote_image.py` still use it. Stage 2 verifier imports its rc constants | 12-07 `f0dd3891` |
| `extract-webview-provider.py` | Full Native tar → seven allowed regular files and `provenance.json` with source and member hashes. Stages in a sibling before rename | M/L | CLI | Documented tailnet prerequisite, exercised by `test_webview_probe.py`. Harness takes the directory | 12-11 `eac68083` |
| `webview_provider.py` | Checked-in tuple of guest paths → shared seven-member list | M/L | import | Both extractor and tailnet injector import `MEMBERS`. Tailnet tests cover the contract | 12-11 `eac68083` |
| `build-framework-lmkd-overlay.sh` | Already patched source + pinned ReDroid checkout → dex-containing services.jar, tar with five stale preopt/profile whiteouts, provenance and hashes | L | CLI | Historical Stage 1 diagnostic. Android README and GLES frame-lifecycle runner's overlay option name this producer | 12-07 `a8b96e7a` |
| `build-wayland-hwc.sh` | API 33 NDK + Android 13 HAL headers + HWC/Wayland sources → `hwcomposer.podish.so` | M/L, NDK | CLI | Called by direct-Vulkan boot script. Software-display product error names the command. Tailnet takes its output via `--hwc-so` | 12-05 `d517e4b4` |
| `build-gralloc-hal.sh` | NDK + Mesa 26.2.7 stub headers + gralloc sources extracted from vendor patch 0003 → `gralloc.podish.so` | M/L, NDK | CLI | Direct-Vulkan boot calls it. Stage 2 Native fixture separately requires the source-built gralloc in the tar | 12-06 `49d8c480` |
| `build-webgpu-guest.sh` | NDK + Mesa stubs + guest GLES/transport sources → WebGPU EGL and gralloc HALs, optional four smoke programs | M/L, NDK | CLI | Documented in ANGLE README and generated GLES guide for guest graphics qualification | 12-06 `af207719` |
| `build-webgpu-generated-glue.sh` | NDK + Mesa stubs → split EGL adapter, GLES thunks and WebGPU gralloc. Calls `graphics/build-android-generated-glue.sh` | M/L, NDK | CLI | Documented experimental split build in generated GLES and Native Luanti notes. Distinct library dependencies from the preceding row | 12-05 `053ff435` |
| `build-angle-webgpu.sh` | Build root + pinned depot_tools/ANGLE/Dawn → synced source, patch 0001 and GN graph. Full mode also builds host EGL/GLES and runs the probe | M used by Browser workflow | CLI/helper | Wasm builder calls `--prepare-only`. Independent ANGLE manifest hashes this script | 12-05 `30d45d18` |
| `build-angle-webgpu-wasm.sh` | Prepared ANGLE + ordered patches + emsdk 5.0.6/Emdawn → standalone `angle-webgpu.mjs/.wasm`, command table and probe page | M in CI | CLI/helper | Browser `angle_module.py` invokes it. Static export tests refer to it | 12-09 `8fec7774` |
| `angle-webgpu/build-wasm-graph.py` | Native Ninja compile graph, generated headers and Emdawn tree → filtered Wasm Ninja graph, procedure table and object response file | M in Wasm build | helper | Called by Wasm builder. ASTC report records use | 12-08 `9a7d513d` |
| `angle-webgpu/gles-exports.py` | GLES declarations → JS command table and stdout export list, optional static MSBuild props | M/L | helper/CLI | Wasm builder, bridge generator tests and `tests/gles/test_static_angle_exports.py` | 12-08 `fb3371f7` |

### Packaging, shared tools and host-side callers

| Script | Input → action and output | Host | Entry | Consumer and use evidence | Last change |
| --- | --- | --- | --- | --- | --- |
| `scripts/apple/index-tarfs.py` | Uncompressed tar + store + optional reference → moves tar to `blobs/rootfs.tar`, writes offset index and Debian-default manifest | M/L | CLI/helper | Called by Android prepare, overlay append and Debian packaging. Framework and Zygote tests use the path directly | 11-24 `674f41e0` |
| `scripts/apple/build-debian-rootfs.sh` | Debian container, launcher sources and backend → i386 LXQt tarfs store with graphics marker | M packaging, Docker/Podman linux/386 | helper | Called by `package-apple.sh --full`. Independent client of tarfs defaults | 12-05 `33b2141c` |
| `scripts/apple/package-apple.sh` | Backend, SDKs and prepared resources, or `--full` → verified macOS/iOS app packages | M, Xcode | CLI | PodishApp README and host Vulkan guide. Selects ANGLE or compositor and optional Host Zink | 12-05 `8f5da7cc` |
| `scripts/apple/embed-desktop-resources.sh` | Xcode paths, rootfs and backend markers → resources and selected frameworks inside app | M, Xcode | hook | `PodishApp.xcodeproj/project.pbxproj` invokes it. Copies the indexer's fixed blob/index names | 12-05 `8f5da7cc` |
| `scripts/apple/embed-compositor.sh` | Platform frameworks and signing environment → embedded KosmicKrisp, compositor and optional Zink | M, Xcode | hook/helper | Called by Vulkan branch of `embed-desktop-resources.sh` | 12-05 `1da866f1` |
| `scripts/apple/prepare-angle.sh` | Cached/downloaded release tarballs → EGL/GLES XCFrameworks for macOS, iOS and simulator | M | helper | Called by GLES branch of full Apple packaging | 11-24 `674f41e0` |
| `scripts/apple/prepare-host-angle-linear.sh` | Dedicated pinned ANGLE checkout + `host-angle/` patch and ObjC++ source → direct Metal EGL/GLES libraries under `out/podish-metal` | M | CLI | Documented manual producer in direct-host-gl guide. No package-script invocation found | 12-05 `a773b4f3` |
| `scripts/apple/prepare-host-zink.sh` | Mesa 25.0.7 archive + `host-zink/` bridge/patches + SDK → platform `PodishHostZink.framework` | M | CLI/helper | Optional full Apple package dependency. Native Zink and ASTC guides refer to it | 12-08 `c97dc5b4` |
| `scripts/apple/prepare-compositor.sh` | Diligent, Vulkan headers, shaders and KosmicKrisp → platform `PodishCompositor.framework` | M | CLI/helper | Vulkan package branch and Android README. Uses sources/build definitions in `compositor/` | 12-05 `8be2f310` |
| `scripts/apple/prepare-kosmickrisp.sh` | Pinned Mesa 26.2.7 + SPIR-V dependencies and Apple patches → Metal 4 Vulkan ICD framework. Has a patch-check mode | M | CLI/helper | Called by compositor preparation. Documented in host Vulkan guide | 12-05 `1da866f1` |
| `scripts/android/generate-device-contract-swift.py` | `spec/android/device-v1.json` → generated Swift policy string, or freshness check | M/L | CLI | Generated Swift source names its producer. Device UI verification guide uses it | 12-05 `edb943e9` |
| `Podish.Browser/scripts/angle_module.py` | Tracked source hashes + external build root → four ANGLE resources, verified cache manifest and JS manifest check | M in CI | CLI | Browser README and `.github/workflows/ci.yml` run build/verify. The CI cache key also names the source directories | 12-09 `e5fcac01` |

**Patch and manifest inventory.** At this revision `git ls-files -- 'android/patches/*.patch'` returns **28** files across 12 AOSP project paths, including the tracked `build/make/0001-omit-nfc-app-on-arm64-only.patch` under a normally ignored directory name. The stated count of 94 does not describe this directory on this branch. There are another 51 patches under `android/angle-webgpu/`, one under `android/mesa/`, and 13 under `scripts/apple/`. These have different consumers. The AOSP patch tool also reads an **external** pinned ReDroid series. The historical Round 2 report counted 44 applications across 18 projects for that checkout. `redroid.xml` pins five ReDroid projects and removes three Darwin prebuilts. Keep this manifest and the per-project patch order as build inputs. [Local manifest](../android/redroid.xml) · [Patch application](../android/apply-patches.py) · [Round 2 source audit](android13-aosp-round2-trim.md)

## Artifact flow and prerequisites

```mermaid
flowchart TD
    A["r83 source + redroid.xml + upstream and local patches"] --> B["Linux: check, apply, lunch, build systemimage + vendorimage"]
    B --> E["Linux root: mount ext4 read-only, archive system then vendor"]
    E --> N["native-rootfs.tar (full)"]
    N --> T["Physical browser-lite trim"]
    T --> R["browser-rootfs.tar"]
    N --> V["Verify matched pair, retain images, checksum and transfer"]
    R --> V
    V --> I["Index selected physical tar as one ARM64 layer"]
    V --> F["Full tar + graphics services + CLI import → Native runner fixture"]
    V --> P["Extract provider and Browser2 from matching full tar"]
    I --> O["Append diagnostic tar to indexed store"]
    P --> H["Tailnet harness builds diagnostic.tar"]
    G["NDK-built Wayland HWC"] --> H
    G --> F
    H --> O
    O --> C["Serve new image.json and referenced layers to Browser"]
    S["Patched source: Stage 1 services-only build"] --> J["JAR + five whiteouts"]
    J --> K["Append to compatible stock-derived base, boot fresh data"]
```

1. **Build and export on Linux.** Sync AOSP `android-13.0.0_r83` with `repo` and Git LFS. Check the manifest revision, XML project revisions and external ReDroid commit. Apply the sorted upstream series before the local series in each clean project. The full wrapper performs this itself. Passing a checkout already patched by the manual README procedure will fail the cleanliness check. The full build requires dexpreopt, matching `services.art/.odex/.vdex`, and checks the installed WebView APK with apksigner and zipalign. The exporter needs root, a loop device, ext4 and GNU tar with PAX/xattr/ACL/SELinux support. A privileged Docker container is one documented way to supply the export environment. A native Linux host with these capabilities also works. [Build instructions](../android/README.md) · [Build wrapper](../android/build-stage2-images.sh) · [Exporter](../android/export-stage2-rootfs.sh)
2. **Trim before indexing.** Archive `system.img` excluding its vendor mount point, then append the mounted `vendor.img` at `vendor/`. Keep the raw images and full tar. The trimmer removes whole subtrees, rejects retained hard links into a removed subtree, sets five vendor heap/low-RAM properties, and writes two Browser profile files. The paired verifier checks exact retained paths and selected critical file contents. The Browser base has one physical layer and zero whiteouts. Copy the full checksum set across hosts and verify it before indexing. Tarfs represents regular files, directories and links with offsets into the original blob. Use the tar or raw partitions for xattr, capability and SELinux comparisons. [Trimmer](../android/trim-browser-rootfs.py) · [Verifier](../android/verify-stage2-rootfs.py) · [Index verifier](../android/prepare-stage2-browser-image.py)
3. **Choose the consumer before preparing the image.** The Native lifecycle adapter imports the full tar under `localhost/podish-redroid13:stock`, extracts source init and rc files, appends harness stanzas to its copy, and preserves the source EGL drivers. Its two mounts supply HWC and the EGL directory with matching host adapter and thunks. Source gralloc is required. Separately, the Browser indexer accepts a full Native tar as well as browser-lite. Tailnet §17 explicitly indexes `native-rootfs-0005.tar` for Chrome. The helper always assigns the tag `stage2-browser`. The local `native-image-0005/image.json` actually declares `native-0005`. The published example therefore reproduces the blob but does not by itself explain the final tag. Preserve the recorded reference and verify the blob independently. [Native adapter](../android/prepare-stage2-native-fixture.py) · [Tailnet image identities and commands, §17](browser-tailscale-derp-design.md)
4. **Compose the diagnostic at the consumer.** Build `hwcomposer.podish.so` with API 33 AArch64 Clang and Android HAL headers. The software display requires `Architecture=arm64` and a regular `/vendor/lib64/hw/hwcomposer.podish.so` in the merged index before init. The tailnet harness can add HWC, its probe service/script, a watchdog property, and optionally the seven provider/Browser2 files from the matching Native build. If browser-lite declares WebView unavailable, the injector also edits that XML declaration. The generic append tool links the ordered base blobs/indexes and indexes a private copy of this tar. Base files must remain reachable when serving or relocating the result. For a strict WebView trial the build must include framework patches 0004 and **0005** in the compiled artifacts, with matching runtime identity policy. A provider or HWC overlay cannot supply that compiled framework change. [Software-display check](../Podish.Core/AndroidSoftwareDisplay.cs) · [Harness](../tests/tailnet/chrome-webview-exit-node.py) · [Provider members](../android/webview_provider.py) · [Secure build and runtime evidence](android13-webview-sandbox-seccomp.md)
5. **Keep the stock diagnostics reproducible.** Stage 1 builds only `services` with dexpreopt disabled against the patched tree. Its overlay replaces the stock JAR and hides three old arm64 preopt files and two profiles. The Native runner checks the trusted digest, exact member set and executable dex. Only that runner can opt into the stock import with missing architecture. The separate legacy Zygote migration replaces exactly one lazy command in an effective stock rc and rejects already-eager or obscured inputs. Both operate on disposable derived stores. Stage 2 builds an eager Zygote and a matching JAR/preopt set. [Framework overlay tests](../tests/android/test_framework_overlay.py) · [Legacy Zygote tests](../tests/android/test_browser_zygote_image.py)

## Problems in priority order

| Priority | Finding | Consequence for a migration |
| --- | --- | --- |
| High | A directory or tag conflates build revision, source package selection, physical tar profile and runner. Two local provider directories each contain seven files, but their recorded source hashes start with `359acc83` and `5e58e5a4`. Browser stores carrying the same `stage2-browser` reference also have different layer hashes. | Accepting a well-formed provider or a plausible name can pair old framework code with a newer trial. Bind inputs to the build, Native tar digest and ordered layers before composing. |
| High | The overlay writer symlinks base blobs and indexes to the original store. The current Chrome WebView harness serves `/fixture/` from the derived store and its static router rejects links resolving outside that root. | A manifest can load while requests for its base layer fail. Give served fixtures a self-contained publication mode that copies the referenced files into the staged store. Keep linked stores for local consumers. Check each manifest URL through the actual harness server. |
| High | Verification is strong at individual steps but stops between them. The build reverse-checks 0005, while paired tar verification checks eager rc and LMKD markers without checking the compiled 0005 marker. The harness takes independent paths for the image, HWC and provider. | Require the expected compiled marker and matching extraction provenance for strict profiles. Verify the merged software-display path as well as the metadata on the base. Keep the runtime health probe as a separate gate. |
| High | Build, export, index, append and Native fixture creation expose final directories before all work succeeds. Native creates its fixture before checking gralloc and importing. Append can fail on a later base link. Retry commonly refuses the existing directory. | Publish verified artifact sets as one unit. Keep resumable Soong state and failure logs outside the consumable output. Retain the trimmer's no-clobber hard link and the provider extractor's sibling-stage/rename semantics. |
| Medium | Path normalization, hashing, tar member lookup, tarfs metadata and overlay construction recur in trim, verify, both prepare commands, append, extractor and harness. The indexer moves its input and supplies Debian configuration, so two Android clients make scratch copies. Tests import executable files by path. | Share primitives while preserving mode-specific rules. Physical tars reject whiteouts. Stock diagnostic layers intentionally contain them. Preserve safe provider opens, hard-link handling, metadata and the exported Python functions. |
| Medium | The exporter flags `--round2` and `--round2-nfc` select verification. The build wrapper always applies the checked-out patch series. Stage 1, Stage 2, round2, browser-lite, secure and sec2 consequently look like interchangeable choices. | Record the actual source pin separately from the export profile and layer list. Refuse to generate a historical build label from a mismatched checkout. |
| Medium | Host paths and prerequisites leak into recipes. Examples refer to `/private/tmp/podish-aosp-stage2.LgzOBo`. The tailnet harness defaults to `artifacts/build/hwc` and `artifacts/fixtures/webview-provider`. Apple ANGLE has a `/tmp/angle-probe` fallback. NDK tools choose `darwin-x86_64` or `linux-x86_64` prebuilt directories. | Resolve explicit inputs first and report the selected paths, platform tools and digests in preflight. Reuse `PODISH_ARTIFACTS` for local defaults. Check executable availability on Apple Silicon. Preserve previously recorded evidence paths. |
| Medium | The manual README export example and the Stage 2 exporter use different mount/tar options. Browser README retains the stock lazy-rc migration. The Browser indexer docstring says physically trimmed although the tailnet runbook passes the Native tar. | Give each supported recipe one current command and keep historical reproduction instructions labeled with the source revision and artifact hash. |
| Lower | `append-framework-overlay` handles arbitrary diagnostic layers. Prepare commands use two or five positional paths, the Zygote helper uses named flags, and the build/export scripts use positional arguments and environment defaults. Bash embeds Python for JAR/tar packaging. | Set one argument vocabulary and structured output for new commands. Keep Bash for Soong environment setup, privileged mounts and external toolchains. Keep archive policy in testable Python. |

## Target layout and interfaces

```text
android/
  image.py                     public CLI and legacy argument translation entry
  pipeline/
    build.py                   check source pins and delegate to the Linux build wrapper
    export.py                  delegate privileged partition export and verify the handoff
    prepare.py                 index a selected tar or assemble the Native runner fixture
    trim.py                    apply physical path, property and feature edits
    overlay.py                 prepare allowed payloads and append an ordered indexed layer
    verify.py                  preflight, pair/index/merged checks and tar-size comparison
    artifacts.py               safe path/member handling, hashes, receipts and publication
    profiles.py                load recipes, resolve inheritance, validate stage compatibility
  variants/
    sources.json               build identities, revisions, patch hashes and historical aliases
    profiles.json              validated recipes and allowed output kinds
    layers/                    reusable physical edits and diagnostic payload definitions
  redroid.xml
  patches/<aosp-project>/      ordered per-project series
scripts/
  apple/                       Apple graphics, app packaging and compatible tarfs CLI
  android/                     device contract generation
```

Use `python3 android/image.py <command>` with `--profile`, named artifact inputs, `--out`, and a machine-readable receipt. Example invocations are `prepare --profile native-0005 --kind indexed --rootfs FULL.tar --out STORE` and `prepare --profile browser-lite --kind indexed --rootfs TRIMMED.tar --out STORE`. The same Native input can select `--kind native-fixture --graphics SERVICES --cli CLI --dotnet DOTNET`. An explicit `overlay --base STORE/image.json --layer-tar LAYER.tar --out NEW_STORE` preserves the harness boundary. Preflight reports which command runs on which host. Build and export stay separate so a receiving Mac can start from a checksum-verified export. Where current code uses `hashlib.file_digest`, check for Python 3.11 or provide the shared streaming digest implementation.

**One definition per change to the image.** Use a source record for each qualified build revision and an ordered list of operations for each output. For example, these three entries would go in `profiles.json`.

```json
{
  "native-0005": {
    "source": "secure2",
    "input": "native-rootfs.tar",
    "physicalEdits": [],
    "checks": ["full-native", "compiled-0005"],
    "outputs": ["indexed", "native-fixture"]
  },
  "browser-lite-0005": {
    "source": "secure2",
    "deriveFrom": "native-0005",
    "physicalEdits": ["browser-lite"],
    "checks": ["native-browser-pair", "compiled-0005"],
    "outputs": ["indexed"]
  },
  "tailnet-webview-0005": {
    "base": "browser-lite-0005",
    "layers": ["tailnet-diagnostic"],
    "payloads": ["wayland-hwc", "provider-from-matching-native", "tailnet-probe"],
    "checks": ["provider-source-digest", "webview-feature", "software-display"]
  }
}
```

The `browser-lite` edit owns the current `REMOVED_PATHS`, vendor properties, feature removals and rc/XML additions. Expand these into reviewable path/value lists, with retained files and rejection cases in independent test fixtures. A verified received Browser tar can enter at the index step without reapplying the edits. For tailnet, choose the Browser **or** full Native indexed base explicitly. Assemble the selected payloads into the existing single diagnostic tar and preserve its layer position. Keep the provider path list in one place shared by extractor and injector. A layer may change only its declared destinations. Check any collisions, permitted replacements and whiteouts before publication.

| Existing name | Representation and allowed use |
| --- | --- |
| Stage 1 / stock eager migration | Two diagnostic recipes with distinct prerequisites. One requires a compatible stock framework base, dex JAR and whiteouts. The other requires the exact lazy Zygote command. Exclude both from source-built Stage 2 recipes. |
| Stage 2 / round2 / round2-nfc | Separate source identities for the baseline, arm64-only WebView plus physical Vulkan pruning, and the additional NFC removal. Store patch list, build commit and verification level with each. The NFC checks retain SecureElement, KeyChain, Telecom, TeleService, Bluetooth APEX and the VNDK NFC ABI. Export flags never select source patches. |
| browser-lite | A physical export profile reusable with a compatible source record. Its independent axes are source identity, physical edits and optional runtime layers. A full or trimmed tar can serve Browser. Only a full tar can supply the Native fixture or provider. |
| secure / sec2 / native-0005 | Treat secure labels as historical build names. Resolve each from a recorded manifest. Accept the shorthand `sec2` only when mapped to the evidenced `artifacts-secure2` build. Pin its Native tar to `5e58e5a42c1fa471eb8d71a71387ecaf97186285d61faab8350d9f61a90b0765` and its Browser tar to `fc9f63396f9f865fa5d03e7d9d3a400e26e09fb7c00efc5f1f6cecb7aabc8b96`. Keep earlier secure trials under their own receipts. |

**Verification and publication.** Record the resolved source manifest, Podish revision, ordered patch hashes, builder identity, product and dexpreopt settings on Linux. Add partition/tar hashes, profile version, tool inputs, HWC/provider hashes, parent layer digests, output reference and relative blob/index paths as applicable. Check member type, duplicate paths, traversal, hard links, metadata, offsets and policy-specific whiteouts before publishing. Preserve the stricter directory-relative provider file checks in the harness. Write into a private sibling on the target filesystem, verify the entire set, then publish to a fresh destination with concurrent writers excluded. A failed retry must leave the old result readable and no partial store at the requested name. For a transferred, symlink-backed store, verify every referenced blob and index at the destination or explicitly materialize them. [Tarfs format and defaults](../scripts/apple/index-tarfs.py) · [Overlay behavior](../android/append-framework-overlay.py) · [Provider failure and publication tests](../tests/tailnet/test_webview_probe.py)

## Migration and acceptance

Each phase is a separately mergeable change. Keep the old command line, callable Python functions, exit status, output filenames and JSON fields until their consumers move. Compare existing qualified artifacts in separate output directories. Use exact hashes for the same input blob or unchanged payload, and compare normalized metadata, ordered layers and guest-visible contents where packaging metadata can vary. The following are **future acceptance gates**.

| Phase | Files and change | Acceptance before merge | Rollback |
| --- | --- | --- | --- |
| 0. Record the baseline | Add source identities and receipts under `android/variants/`, document the four current flows in `android/README.md`. Capture the actual qualified tar hashes, HWC, provider provenance, reference and runner command. Production commands keep their current implementations. | Resolve both secure2 hashes above and distinguish the older Stage 2 pair. Record browser-lite's zero whiteouts, full Native import reference, Native ANGLE health callback and tailnet controlled-peer result. Preserve known negative observations. | Revert the catalog/documentation commit. Existing stores and commands remain usable. |
| 1. Share read-only checks | Add `pipeline/{artifacts,verify,profiles}.py` and `image.py` with preflight, verify and compare. Delegate existing verify/compare functions after matching their reports. Leave `load_script` and the names imported by Stage 2 tests available. | Existing `test_stage2_rootfs.py` passes through its original paths. Compare old/new JSON on matched pairs and baseline/candidate sizes. Reject wrong profile/digest, missing 0005 marker on a strict profile and malformed physical layers. Run read-only preflight on the qualified Native, Browser and tailnet inputs. | Restore old function bodies. Added CLI is optional and has no artifact-writing callers yet. |
| 2. Consolidate local trim and prepare | Add `pipeline/{trim,prepare}.py`, browser-lite edit definition and staged publication. Delegate the trim and both Stage 2 prepare scripts, preserving their Python interfaces. Use a private input copy for the existing tarfs indexer. | On the same full tar, compare trim output paths, PAX metadata, payloads, properties and index offsets. Index both native-0005 and browser-lite and match each original blob. Native fixture retains source EGL, exactly two mount records and the stock import reference. Run the Stage 2 tests and a fresh Native lifecycle/secure health trial. Exercise failed import, retry and concurrent output claims. | Restore the delegates' previous implementations and select the old stores/fixtures. Leave the qualified inputs immutable. |
| 3. Consolidate overlays and WebView extraction | Add `pipeline/overlay.py`. Delegate `append-framework-overlay.py`, `extract-webview-provider.py` and their shared payload contract. Adapt only the image-composition calls in `tests/tailnet/chrome-webview-exit-node.py`. Keep its CLI, boot/probe logic and the Native runner's narrow legacy exception. | Run `test_framework_overlay.py`, `test_browser_zygote_image.py` and `tests/tailnet/test_webview_probe.py`. Compare base hashes, layer order, whiteouts, extracted seven members, effective feature XML and watchdog property. Exercise wrong-source provider and missing HWC. Use the self-contained store for Chrome. Fetch the manifest and every blob/index through its declared fixture route and check the returned digests. Boot the software-display fixture and repeat the enabled/disabled tailnet run with the controlled peer on the qualified base. | Revert harness delegation and switch back to the old append/extract implementations and layer store. No base rewrite is required. |
| 4. Connect Linux build and export | Add `pipeline/{build,export}.py` and keep `apply-patches.py`, `build-stage2-images.sh` and `export-stage2-rootfs.sh` as callable boundaries. Add receipt handoff and atomic publication of the export set. Update the formal recipe in `android/README.md`. | On a clean pinned Linux tree check the combined series and 0005, build matched partitions with dexpreopt and signed/aligned WebView. Export with root/loop, confirm GNU tar metadata and verify `sha256.txt` again on the Mac. Run Phase 2 and 3 checks on the received pair. New builds get new receipts. Compare critical contents, retained sets and boot gates to the baseline. | Use the original shell entry points from the preceding revision and the last qualified export. Failed build state stays outside the published set. |
| 5. Switch recipes and retire one alias | Update Android/Browser READMEs, current tailnet runbook, and the dynamic compare import in `tests/android/test_stage2_rootfs.py`. Retire the compare wrapper after the cutover below. Mark stock diagnostic entry points as legacy in place. | Search full paths, basenames, `load_script` stems and CI keys. Re-run Stage 2, stock Zygote, framework overlay and WebView probe tests, plus Native-0005 health, browser-lite boot and the layered tailnet controlled-peer case through the documented CLI. Verify Apple tarfs paths and independent ANGLE cache inputs still match their consumers. | Restore the small comparison wrapper at its original path and revert the caller/documentation cutover. Keep old receipts and both runner-compatible outputs. |

For tailnet qualification use the documented `--qualification` Browser publish and a self-contained served fixture. The older §17 runs predate the declared-root static server. Treat serving the same artifacts through the current harness as a migration gate. [Harness routes](../tests/tailnet/chrome-webview-exit-node.py) · [Static route checks](../tests/tailnet/static_files.py)

The runtime gates use observed outcomes. For native-0005, the secure run records a real isolated renderer and `WEBVIEW_CALLBACK_PASS` on the Native ANGLE trial. For tailnet, assert probe service startup, HWC frame, renderer, controlled peer response and the enabled/disabled external-route observations separately. The controlled peer page also loaded with no exit selected. Public HTTPS results varied across runs and destinations. A public screenshot alone cannot establish the image or routing contract. [Native secure health trial](android13-webview-sandbox-seccomp.md) · [Tailnet positive and negative controls, §17](browser-tailscale-derp-design.md) · [Tailnet runbook](browser-tailnet-runbook.md)

## Cleanup decisions and limits

| Disposition | Scripts | Evidence and condition |
| --- | --- | --- |
| Delete **one** legacy path after Phase 5 cutover | `android/compare-stage2-rootfs.py` | A single-purpose report with one implementation commit. Keep the feature and report fields under `image.py compare`. Migrate the test's dynamic import and both documented examples, leave a release note mapping old to new, then remove the wrapper once supported callers have migrated. If an external caller still uses it, defer deletion. |
| Archive as historical recipes, keep both paths callable | `prepare-browser-zygote-image.py`, `build-framework-lmkd-overlay.sh` | Stock-only inputs and dated experiments explain their narrow role. Tests, Browser README and Native framework deployment still depend on their behavior. Preserve patch pins, rejection cases and the reproduction commands alongside the evidence. |
| Keep compatibility entry points | Apply/build/export, trim/verify, both Stage 2 prepare scripts, generic append and provider extractor/module | Export calls trim/verify. Tests load filenames and call functions. Native games use the append keyword argument. Tailnet imports the payload list, invokes append and documents extraction. A stable wrapper is cheaper than breaking these paths. |
| Keep graphics producers and host tools with their owners | HWC, gralloc, both WebGPU guest builders, both ANGLE builders and their Python helpers, Browser ANGLE packager, all Apple scripts and Swift generator | Product diagnostics name HWC. CI hashes ANGLE script paths and source directories. Apple packaging needs tarfs defaults and Xcode hooks. Experimental split GLES and linear ANGLE still have distinct outputs and documented users. None is a duplicate image recipe. |

The scope ends at our script interfaces and artifacts. Keep Soong, lunch targets, APK signing, upstream sync, Android security policy, graphics backends and the per-project patch stacks intact. Linux root/loop export and Apple SDK packaging remain on their respective hosts. Space for a full tar, its private indexing copy and a staged store is a real host prerequisite. A partial copy, a stale absolute symlink or a reused ART data directory can invalidate an otherwise correct comparison. Retain the original input digests and use fresh guest state for runtime gates. Historical reports remain evidence for their own builds.

## Recommended execution order and effort

| Order | Phase | Effort | Scheduling dependency |
| --- | --- | --- | --- |
| 1 | 0 — identify qualified artifacts | S | Local manifests, prior reports and retained fixtures |
| 2 | 1 — share verification | M | Baseline receipts and existing synthetic fixtures |
| 3 | 2 — trim, index and Native fixture | L | Full/trimmed pair, disk space, matching CLI and graphics adapters |
| 4 | 3 — overlay and provider handoff | L | Stable indexed base, HWC and controlled tailnet fixture |
| 5 | 4 — Linux build/export handoff | L | Book a clean x86_64 builder and privileged export environment |
| 6 | 5 — migrate callers and retire compare alias | M | Accepted results on both hosts and migrated comparison callers |

S is an inventory or documentation change. M covers a local interface and regression checks. L covers multi-artifact comparisons or runtime qualification. Reserve Linux capacity during Phase 0 so the receiving-host work can proceed on existing exports while waiting for the builder.
