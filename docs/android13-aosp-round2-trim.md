# AOSP r83 Round 2: source trim and A/B validation

## Scope and status

Baseline: Stage 2 source build at Podish `8349e956`, runtime snapshot
`b44e29e6`; Native tar 1,278.018 MiB, Browser tar 1,057.051 MiB.
Candidate source build and export: `172cfe03`. Offline verification
and size-comparison helpers introduced in `b190684b`. Runtime sources are unchanged from `b44e29e6`.

This is a source-level trim, not a post-signing APK edit or an OCI
whiteout overlay. The final acceptance status is pending the full
source build, immutable export and serial runtime regression runs.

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
| NfcNci | `handheld_system.mk`; persistent when NFC feature exists, boot-completed receiver disables app if NFC is not advertised; SystemUI NfcTile references NfcAdapter | Retain pending isolated removal/boot comparison |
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
