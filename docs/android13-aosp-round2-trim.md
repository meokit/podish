# AOSP r83 Round 2: source trim and A/B validation

## Scope and status

Baseline: Stage 2 source build at Podish `8349e956`, runtime snapshot
`b44e29e6`; Native tar 1,278.018 MiB, Browser tar 1,057.051 MiB.
Candidate source build and export: `172cfe03`. Offline verification
and size-comparison helpers introduced in `b190684b`. Runtime sources are unchanged from `b44e29e6`.

This is a source-level trim, not a post-signing APK edit or an OCI
whiteout overlay. The core candidate and independently isolated NFC-only variant have
completed source builds, immutable exports and all four required
lifecycle/admission regressions. The final selected image is the NFC
variant, built from detached experiment commit `98ae9321` (now merged).
One strict acceptance caveat remains: real WebView HTML/JS rendering
is blocked by a pre-existing isolated-process identity failure in
the untrimmed baseline as well as both trimmed variants.

## Source audit

- AOSP manifest `f5d5c1675fabbca4cebc0d1b618ff6f7b6f14025`, ReDroid patches
  `a5c70c0dd89c12b5027c902ab4182f31d38f3bb7`; builder image
  `sha256:923afc38bd89f742ac7dd9e76ff8fa43c2ce8ea66df58ff706526c77223a121d`.
  All resolved project revisions match the Stage 2 build exactly
  (byte-identical project revision manifest). Before reapplying the
  series, every previously patched project was backed up (binary diff,
  untracked tar, revision) and the Stage 2 patch series reversed.
  The new series passed `apply-patches.py --check`: 44 patches in 18
  projects, then applied and reverse-verified. The exact pinned Git commit/tree objects and touched-file blobs were
  copied to an external local sparse-checkout fixture (no bulk AOSP
  checkout). The **same** local `apply-patches.py --check` and apply
  succeeded with 44 patches across 18 projects, independently of the
  full remote checkout.
- `external/chromium-webview` revision
  `fd5c5a79bced8e4d824fd50da7717eb232b83e7a` uses
  `android_app_import`, with `default_dev_cert: true`, required loader
  and platform support libraries, and a dual-ABI
  `prebuilt/arm64/webview.apk`. The selected Stage 2 installed APK is
  181,611,176 bytes. Its four arm32 JNI entries total **63,616,552 bytes**
  (about 60.67 MiB; not 88.817 MiB on this exact baseline). The
  generated Soong Ninja rule is configured only for this 64-bit-only
  product and passes the filtered unsigned input to the ordinary
  import/signing pipeline. Other arm64 products copy the original
  input unchanged. No verification bypass, presigned flag, or edit
  to the installed APK is used. The AOSP build handles alignment,
  certificates and dexpreopt normally. Stage 2's APK already verifies
  with APK signature schemes v2 and v3 and zipalign.
- The physical Vulkan variants originate in
  `device/redroid-prebuilts/prebuilts.mk` and `prebuilts_arm.mk`,
  not the main `device/redroid/redroid.mk`. The product-conditioned
  patch excludes only nouveau, radeon, freedreno, panfrost and
  broadcom. Their Stage 2 tar payload sums to **41,147,648 bytes**
  (39.241 MiB). `vulkan.pastel` is explicitly selected in
  `redroid.mk`; `vulkan.lvp` remains in the prebuilt package list
  but the arm64 prebuilt tree and Stage 2 installed vendor image
  contain no lvp library. `vulkan.virtio` remains selected.
  The module declarations remain available; other product selections
  are unchanged. Direct Vulkan code and frozen runtime paths are
  untouched.

### Optional components — conservative retention

Source inspection of the pinned checkout:

| Component | Stage 2 installation and coupling | Decision |
| --- | --- | --- |
| NfcNci | `handheld_system.mk`; persistent when NFC feature exists, boot-completed receiver disables app if NFC is not advertised; SystemUI NfcTile references NfcAdapter | Accepted after isolated removal and full runtime comparison |
| SecureElement | both `base_system.mk` and `handheld_system.mk`; `com.android.se` persistent and direct-boot-aware, exposes `android.se.omapi.ISecureElementService` | Retain; service and API loss is not established compatible |
| Telecom / TeleService | `handheld_system.mk`; Telecom also in `PRODUCT_SYSTEM_SERVER_APPS`. `SystemServer` starts TelecomLoaderService for microphone **or** telecom **or** telephony feature. The installed handheld hardware XML advertises microphone and telecom; loader binds specifically to `com.android.server.telecom.components.TelecomService` at activity-manager-ready. TeleService is persistent/direct-boot-aware. | Retain; removing either APK is not shown compatible |
| Bluetooth APEX | installed bootclasspath contains `/apex/com.android.btservices/javalib/framework-bluetooth.jar`; its systemserverclasspath contains `service-bluetooth.jar` | Retain unchanged |

The exact baseline bootclasspath protobuf also includes
`telephony-common.jar`, `voip-common.jar` and `ims-common.jar`.
The APKs are not themselves bootclasspath JARs; this distinction
does not make eliminating their services safe. No KeyChain,
AndroidKeyStoreProvider, SystemUI, fonts, Launcher, flattened APEX,
eager Zygote, LMKD, vold or perfetto policy changes are included.

## Independent baseline WebView probe

Before testing the trimmed image, a fresh `b44e29e6` Native CLI build
(3m bake, AArch64 JIT) booted the original Stage 2 image, installed a
synthetic two-activity test APK, and queried the actual WebView service.
No sandbox/identity override or modified platform runner was used.

- `dumpsys webviewupdate`: valid and preferred `com.android.webview`,
  version 109.0.5414.123; 1/1 RELRO creator completed.
- StorageProbe: PASS, mounted external storage, matching marker contents
  and inode at all three expected aliases.
- Instantiating WebView logged `WebViewFactory: Loading com.android.webview`
  and `cr_LibraryLoader: Successfully loaded native library`, with the
  classloader using the APK's arm64-v8a path.
- The HTML/JavaScript callback **did not pass** on the original image:
  WebView's isolated sandbox child aborted at
  `setresgid(99000) failed: Operation not permitted`; system_server later
  received SIGABRT and the activity command failed with broken pipe.
  This is an existing runtime compatibility issue on the untrimmed
  baseline, not evidence of a Round 2 regression. Do not suppress the
  sandbox, change identity handling, or claim an end-to-end WebView
  render PASS on the basis of service and native-library load alone.

The candidate must use the exact same probe and compare the failure
signature; the strict criterion of successful HTML rendering remains
unmet if both profiles exhibit this failure. The probe source, APK,
launch configuration and untouched logs are in the external evidence
directory.

## Core Round 2 build and size result

The corrected archived source commit `172cfe03` completed a fresh
`m -j32 systemimage vendorimage` in 32:34 with
`WITH_DEXPREOPT=true`. The actual installed APK passed AOSP signature
verification (v2 and v3) and page alignment. Export succeeded with both
ext4 partitions mounted read-only, metadata-preserving tar packaging,
the existing physical Browser profile, and the Round 2 verifier.
Remote and local SHA-256 manifests both passed (19/19 outer files and
5/5 partition/tar/report artifacts).

| Profile | Stage 2 bytes (MiB) | Round 2 bytes (MiB) | Saved bytes (MiB) |
| --- | ---: | ---: | ---: |
| Native | 1,340,098,560 (1,278.018) | 1,235,322,880 (1,178.096) | 104,775,680 (99.922) |
| Browser | 1,108,398,080 (1,057.051) | 1,067,253,760 (1,017.812) | 41,144,320 (39.238) |

The native installed APK is 117,987,536 bytes, down 63,623,640 bytes
(60.676 MiB). Comparing **all** extracted APK entries by SHA-256
showed exactly the four unwanted ARM32 libraries removed; no additions,
and only the three signature metadata entries changed. Both APKs
verify against the same signing certificate
`a40da80a59d170caa950cf15c18c454d47a39b26989d8b640ecd745ba71bf5dc`.
The four remaining ARM64 libraries, dex, manifest and all resources
are byte-identical. Independent local SDK apksigner and zipalign also
passed. Browser still removes the entire WebView tree.

Five Vulkan paths are the **only** filesystem paths removed relative to
Stage 2 in either profile. No new paths were added. The remaining
small size variations are fresh-build variations, not additional
intentional trims (e.g. system/bin/init, services.jar, build.prop).
The major directory payload comparison below uses signed savings
(negative means growth) rather than attributing them to the trim.

| Directory | Native saved bytes | Browser saved bytes |
| --- | ---: | ---: |
| `system` | 63,615,211 | -8,429 |
| `system/apex` | -4,296 | -4,296 |
| `system/bin` | -4,096 | -4,096 |
| `system/etc` | -7 | -7 |
| `system/fonts` | 0 | 0 |
| `system/framework` | -27 | -27 |
| `system/lib64` | 0 | 0 |
| `system/product` | 63,623,640 | 0 |
| `system/system_ext` | 0 | 0 |
| `vendor` | 41,147,642 | 41,147,642 |
| `vendor/bin` | 0 | 0 |
| `vendor/etc` | -3 | -3 |
| `vendor/lib64` | 41,147,648 | 41,147,648 |

Full path inventories, all directory totals (including zero changes),
individual resized files, payload and tar overhead accounting:
`received/native-size-comparison.json` and
`received/browser-size-comparison.json`. Native payload savings are
104,762,853 bytes plus 12,827 bytes tar overhead. Browser payload
savings are 41,139,213 bytes plus 5,107 bytes tar overhead. Verification
reports zero whiteouts, 4,125 Native and 4,032 Browser entries, and two
capability-bearing entries in both tars.

Core artifacts SHA-256:

- Native tar: `fb58333199f4525c2c6476fdbf02eef495bea5a5071c3f98dbfa43d88f9ffabe`
- Browser tar: `40828c36eced651f5b09a22f651055b3d51cc7d7eee1230e1034b94166b8f784`
- system.img: `812f73f90eb153473034491b54dec68df0116904608f8ce5118faa6c0e44510d`
- vendor.img: `837d4c51c4d38cdcff411cab7fdfb026e6c50a81642da7c85be8528df5363edd`

The 99.922 MiB Native total is materially below the initial 128 MiB
estimate because the exact Stage 2 arm32 APK payload was smaller than
the earlier audit. The cut itself removed all requested ARM32 JNI and
all five physical drivers, without broader package removal.

## Core candidate runtime regression — serial A/B

Fresh CLI and Browser publishes from the unchanged `b44e29e6` runtime
sources (Native Release, 3m bake, exact AArch64 JIT; Browser Release,
1.5m bake, WASM block JIT and boot profile). Identical runtime binaries
and graphics adapters are used for the baseline and both candidates.
The sole Browser source-image layer is the physical tar; test graphics
and diagnostic launch adapters are separate, identified layers.
No stock platform binary or Stage 1 dex/JAR overlay was copied.

| Original runner | Repeated Stage 2 | Core Round 2 |
| --- | --- | --- |
| Native ANGLE | exit 0, 3/3 pixel/barcode | exit 0, 3/3 pixel/barcode |
| Native Zink | exit 0, 3/3 pixel/barcode | exit 0, 3/3 pixel/barcode |
| Browser P03 | exit 0 on repeat, 3/3 pixel/barcode | exit 0, 3/3 pixel/barcode |
| Browser P01 SPD | exit 0, entry and focus | exit 0, entry and focus |

Both Native lifecycle trials report
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`, 60+1+60 consecutive
frames and SystemUI continuity PASS. All boot, engine, logcat and
runner files have zero LMKD reconnect/start, SLOW OOM ADJ,
classloader checksum mismatch, vold bind EBUSY, traced_probes/rild
and identified SystemUI/NFC/SecureElement/Telecom/TeleService/KeyChain
fatal matches. P03 reports the same producer PASS and 3/3 QA.
The first **untrimmed** baseline P03 attempt completed the guest
sequence but lacked touch geometry evidence; its original runner
was retried without changes and passed. The failed attempt is kept.

SPD's bounded admission run is `ADMISSION_ONLY`, not a claim of
gameplay or all scenes. Its reviewed source screenshot confirms the
title and Enter the Dungeon entry button, with seven focused and
seven top-resumed game observations; installation/start return 0.
Zygote installed AndroidKeyStoreProvider and KeyChainService started;
no related or shared-platform fatal matches were reported.
The runner was finished using the reviewed exact screenshot request,
without altering the game or runner.

The independent real WebView/storage probe returned the same result
on **both** backends for Stage 2 and Core Round 2:

- boot ready, external storage mounted, StorageProbe PASS with byte
  readback and identical marker inode for all three storage aliases;
- valid preferred WebView provider, native Chromium library loaded
  successfully using arm64-v8a;
- HTML/JS rendering blocked by the same pre-existing isolated
  renderer `setresgid(99000)` EPERM, with broken-pipe activity
  command failure (probe exit 1). No successful HTML render is
  claimed. This is not a package/signature/ABI regression; runtime
  identity/sandbox changes are explicitly outside this work.

Boot warning counts below include repeated noisy messages and
timing-dependent warnings, not just unique failures. The full
normalized native message delta and Browser logger-level delta
are in `runtime-audit.json`. Do not treat variations in log counts
as failures without examining their messages.

| Log | Baseline W/E/F (or Browser WARN/ERROR/FATAL) | Core candidate |
| --- | ---: | ---: |
| angle | 8,178 | 6,785 |
| zink | 7,860 | 6,762 |
| lifecycle | 42,789 | 42,620 |
| shattered | 32,366 | 30,828 |

## NFC-only isolated experiment

NfcNci is the only optional APK with a promising no-feature guard:
the product advertises neither NFC nor HCE, `NfcAdapter.getNfcAdapter`
checks feature availability before querying its Binder service,
and SystemUI's NfcTile is feature-gated and catches the unsupported
adapter exception. The APK's boot receiver disables it on a device
without NFC. This does not prove clean removal, so it was evaluated
separately; all remaining optional APKs and Bluetooth APEX stay
installed. SecureElement is only 200,446 payload bytes including
preopt and exposes a persistent OMAPI API; no reason to risk removal.

The detached experiment commit `98ae9321` removes exactly NfcNci
from `build/make/target/product/handheld_system.mk` for this target.
Both local sparse fixture and remote full source checkout passed
`apply-patches.py --check` and apply (45 patches, 19 projects).
The original completed core output was preserved: a separate
copy of its Soong output, mounted at the same build path, ran
`m -j32 installclean` then `m -j32 systemimage vendorimage` against
the clean committed experiment source, preserving dexpreopt
and eliminating stale installation files. The second build took
03:09 after installclean/bootstrap. It exported the same two
physical profiles with zero whiteouts and verified matching SHA-256
manifests. All resolved project revisions are identical to Stage 2.

Relative to the core candidate, only NfcNci APK/oat and its exclusive
NFC JNI/HAL libraries/configuration were removed; no path was added,
and only NOTICE.xml.gz resized by 114 bytes. The WebView APK hash
is byte-identical to the core candidate. SecureElement, TeleService
and Telecom remain installed. Both tar profiles shrink by
15,800,320 bytes (15.068 MiB) additional savings. Independent runtime acceptance completed before the patch was merged;
see the final selection below.

## Final selection and NFC-only A/B runtime evidence

The NFC candidate repeated the four original runners serially:

| Gate | Core Round 2 (NFC present) | Final Round 2 (NFC omitted) |
| --- | --- | --- |
| Native ANGLE | exit 0, producer PASS, 3/3 QA | exit 0, producer PASS, 3/3 QA |
| Native Zink | exit 0, producer PASS, 3/3 QA | exit 0, producer PASS, 3/3 QA |
| Browser P03 | exit 0, 3/3 QA | exit 0, 3/3 QA |
| Browser P01 SPD | exit 0, KeyChain/Focus/Entry | exit 0, KeyChain/Focus/Entry |
| Native StorageProbe (separate boots, both backends) | PASS | PASS |
| Native WebView provider and arm64 library | PASS | PASS |
| Native WebView actual HTML/JS render (both backends) | pre-existing blocked | same pre-existing blocked |

Both final Native lifecycle runs have 60+1+60 consecutive frames,
3/3 pixel and barcode QA, SystemUI continuity PASS and zero LMKD
reconnect/start, SLOW OOM ADJ, ART checksum mismatch, vold bind EBUSY,
traced_probes/rild and identified optional-component fatal matches
across all four native logs. The final Browser P03 runner reports
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`. Final SPD entry is
the reviewed title/Enter the Dungeon screenshot, seven focused and
eight top-resumed game activity observations, KeyChainService start
and positive eager Zygote AndroidKeyStoreProvider installation,
zero related/shared-platform fatal events. Admission only, not a
claim of gameplay. All four original runners exit 0.

The final independent health probes again showed StorageProbe PASS
on **both** ANGLE and Zink, valid WebView provider and successful
arm64 native library loading, and the same pre-existing sandbox
`setresgid(99000)` EPERM and broken-pipe activity command (exit 1)
as the untrimmed baseline. The Telecom and secure_element Binder
services are found and their APKs plus TeleService remain installed.
No NFC package is installed. No new fatal related to removing NFC
was identified.

All 38 compared artifacts (classpath protobufs, services.jar/preopt,
and critical optional and SystemUI APKs) are byte-identical between the core
and NFC-only candidate. The VNDK APEX copy of
`android.hardware.nfc-V1-ndk.so` remains; only the exclusive system
copy is pruned by the build system. Bluetooth APEX is unchanged.

The three original native NFC log messages (duplicate shared id
and two JDWP trust errors) disappear on both backends; no new NFC
W/E/F log appears. The repeated SystemUI non-protected-broadcast,
MediaProvider xattr and Bluetooth dead-object messages were present
in baseline/core logs; the final Zink run also reproduced the
transient immersive confirmation BufferQueue error documented in
the earlier accepted Stage 2 Native logs (4 matches there and in
this run), not a new component failure. No runner QA failed.
Raw log counts vary with timing and runtime profiling:

| Log | Core W/E/F (or Browser WARN/ERROR/FATAL) | NFC-only final |
| --- | ---: | ---: |
| angle | 6,785 | 6,599 |
| zink | 6,762 | 6,591 |
| lifecycle | 42,620 | 43,215 |
| shattered | 30,828 | 31,876 |

Consequently NfcNci is included in the final patch series, while
SecureElement, Telecom, TeleService and Bluetooth APEX are retained.
No further optional trimming is claimed safe.

### Final size versus Stage 2

| Profile | Stage 2 bytes (MiB) | Core Round 2 bytes (MiB) | Final Round 2 bytes (MiB) | Total saved bytes (MiB) |
| --- | ---: | ---: | ---: | ---: |
| Native | 1,340,098,560 (1,278.018) | 1,235,322,880 (1,178.096) | 1,219,522,560 (1,163.027) | 120,576,000 (114.990) |
| Browser | 1,108,398,080 (1,057.051) | 1,067,253,760 (1,017.812) | 1,051,453,440 (1,002.744) | 56,944,640 (54.307) |

Final totals: 114.990 MiB Native (9.00%) and 54.307 MiB Browser
(5.14%). Native payload savings 120,532,773 bytes plus 43,227
tar overhead; Browser payload savings 56,909,133 bytes plus
35,507 overhead. Final verifier reports 4,109 Native and 4,016
Browser entries, zero whiteouts and two capability-bearing entries
in each. Final full directory/path comparison is in
`nfc-final-native-vs-stage2.json` and
`nfc-final-browser-vs-stage2.json`; the independent core-to-NFC
comparisons are in `nfc-received/*-size-comparison.json`.

Final artifact hashes:

- Native tar: `694d26a93aaccb8fa9713a92f180d9bdc5f9524797f7b18f55889106697af3be`
- Browser tar: `f62004a8a702f6abc2f131be1c729ecc80c9bc335af7f6df269f1eddd039d464`
- system.img: `d7c6017fd1d917e09c95c5be6528d6562a8dbe61f50e66fffde81a1143c0b2ed`
- vendor.img: `7c5115f6401280f3023523824b9f627bc622f1938bee5c2d1d6da86612c76670`

### Evidence and reproduction

External evidence root (local, not in Git):
`/private/tmp/podish-aosp-round2.HZ8ymr/`.

- `received/`: core artifacts, source provenance, build/patch logs,
  resolved manifests, exact size comparisons and SHA-256 manifests.
- `nfc-received/`: final artifacts, independent build/patch logs,
  source provenance, resolved project manifests and SHA-256 manifests.
  Local verification: `nfc-local-sha-verification.log`.
- `nfc-rootfs-verification.json`: final stricter `--round2-nfc`
  verifier report; original artifact verification from export remains
  immutable. `nfc-classpath-retention.json`: 38 matching selected hashes.
- `baseline-*/`, `angle/`, `zink/`, `lifecycle/`, `shattered/`,
  `candidate-health-*/`: independent Stage 2 and core runtime trials.
  `runtime-audit.json` contains their full normalized warning deltas.
- `nfc-trials/`: final four serial runner outputs, original summaries,
  screenshots and reviewed entry request, separate health probes,
  `runtime-audit.json` with core-to-final warning comparison.
- `health-apk/`: reproducible synthetic StorageProbe and WebViewProbe
  Java sources, Android manifest, signed APK.
  `run-health.py`, `guest-health.sh` are the independent test harness;
  none of the repository's GLES or runtime code was changed.

Rebuild the merged series with the documented full Stage 2 wrapper;
the final export verifier is now `--round2-nfc`. The incremental
NFC build and full core build are separately traceable to their exact
archived commits. User-level compatibility is supported by the
unchanged runner evidence, not by source inspection alone. The
strict absolute HTML-render criterion remains open because the
pre-existing isolated-process identity failure is outside the
authorized source-trim scope. No APK signature bypass or WebView
sandbox modification was used.
