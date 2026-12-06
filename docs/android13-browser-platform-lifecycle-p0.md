# Android 13 Browser platform health and lifecycle — P01/P03

2026-12-07. Follow-up to [the game admission experiments](android13-game-admission.md)
and [P01/P03 in the compatibility tracker](android13-game-compatibility-followup.md).
This report distinguishes source-backed root cause, deployed fixture evidence
and remaining blockers. It does not supersede the earlier game matrix or
claim gameplay/FPS.

## KeyChain provider initialization (P01)

The three previous Browser trials
`frame-lifecycle-browser-fixed-slots-index/`, `shattered-browser-cts-scene/`
and `unciv-browser-fixed-scene/` under
`/private/tmp/podish-game-hwui-debug.qswy0C/` each recorded two KeyChain
fatal Java exceptions and one crash-dialog event. All matched the same
exception chain: `KeyChainService.onCreate` → `getKeyStore` →
`KeyStore.getInstance("AndroidKeyStore")` →
`NoSuchAlgorithmException: AndroidKeyStore KeyStore not available`.
This is failure to find a JCA provider's algorithm, not an operation on
a key or proof of a binder transaction failure with keystore2.

In the actual Browser input-patched indexed fixture, the effective
`/system/etc/init/hw/init.zygote64.rc` came from layer
`sha256:77173a3c9c3fdcc664785736b5de6c41aea1a9a6bbfa3d085da54ba26bebf98f`.
It adds `--enable-lazy-preload` to the stock primary Zygote command.
The original stock layer has no such argument. In the old lifecycle
run, `guest-markers.log:1026` records the actual argv (same line at
T+59.414 s in `console.log:15834`):

```text
<6>init: Control message: Processed ctl.start for 'idmap2d' from pid: 216 (/system/bin/app_process64 -Xzygote /system/bin --zygote --start-system-server --enable-lazy-preload)
```

The earlier temporary `add-lazy-layer.py` under
`/private/tmp/podish-android-wasm.yzy5Z7/` documents how the old overlay
was constructed. A separate source-level patch introduced in
`b062954a` also enabled lazy preload via `ro.boot.podish_wasm`; it
was not needed to explain the explicit option in this stock-derived
fixture.

The pinned AOSP Android 13 r83 sources explain why the primary
64-bit Zygote cannot use this optimization unchanged:

- [ZygoteInit.java](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/core/java/com/android/internal/os/ZygoteInit.java):
  `preload()` calls `warmUpJcaProviders()`, which installs
  `AndroidKeyStoreProvider` before forks. With lazy preload selected,
  `main()` skips that entire path, forks system_server and enters the
  Zygote select loop.
- [SystemServer.java](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/services/java/com/android/server/SystemServer.java):
  `SecondaryZygotePreload` calls `preloadDefault` only if
  `Build.SUPPORTED_32_BIT_ABIS` is nonempty. The actual guest reports
  `--cpu-abilist=arm64-v8a`; the log's SecondaryZygotePreload message
  does not imply a primary preload took place.
- [ZygoteConnection.java](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/core/java/com/android/internal/os/ZygoteConnection.java):
  the explicit preload request can trigger `lazyPreload()`; the old
  logs contain neither that event nor `Installed AndroidKeyStoreProvider`.

All three old traces parse and start keystore2, credstore, gatekeeperd,
the software gatekeeper HAL and KeyMaster 4.1, and all three BoringSSL
self-tests exit 0. The actual indexed fixture contains those service
binaries, init rc files, KeyChain.apk, associated framework artifacts,
keymaster/gatekeeper libraries and VINTF manifests. No missing artifact
from the Browser rootfs trimming list was identified for this provider
failure. This is not an assertion of full cryptographic correctness:
the old traces report vold `earlyBootEnded` service-specific error
-68 (`HARDWARE_TYPE_UNAVAILABLE` in
[KeyMint ErrorCode.aidl](https://android.googlesource.com/platform/hardware/interfaces/+/refs/tags/android-13.0.0_r83/security/keymint/aidl/android/hardware/security/keymint/ErrorCode.aidl)).
[Keystore maintenance](https://android.googlesource.com/platform/system/security/+/refs/tags/android-13.0.0_r83/keystore2/src/maintenance.rs)
calls both TEE and StrongBox security levels; the fixture has no
separate StrongBox manifest, but the error alone does not establish
which level failed. It does not explain the earlier JCA algorithm
lookup failure. No attempt was made to alter that service outcome,
credentials, permissions, security policy or crash-window behavior.

The bug is tied to use of the lazy primary Zygote, not inherently
to WebAssembly: the historical Native frame probe's engine log also
contains the explicit lazy option. This investigation does not
reclassify Native P02 or claim it shares P01's cause.

### Production change and immutable image migration

Remove the source patch
`android/patches/frameworks/base/0004-enable-lazy-zygote-preload-on-wasm.patch`
to restore ordinary Android eager preload in new source builds.
For the legacy **stock-derived** Browser fixture,
`android/prepare-browser-zygote-image.py` reads the effective indexed
file, rejects ambiguous target whiteouts and incompatible service
commands, removes just the legacy option, preserves mode/uid/gid,
and appends one deterministic tar layer. It does not edit an existing
blob, index or image manifest. A source-built image that embeds the
removed patch requires a rebuilt framework/rootfs, not merely this
rc overlay. See [Android image preparation](../android/README.md).

The real migration used:

```sh
export TMPDIR=/private/tmp/podish-p0-browser.XUbkZu/scratch
export PYTHONDONTWRITEBYTECODE=1
python3 android/prepare-browser-zygote-image.py \
  --base-image /private/tmp/podish-game-hwui-debug.qswy0C/browser-input-patched-image2/image/image.json \
  --out /private/tmp/podish-p0-browser.XUbkZu/eager-zygote
```

Recorded identities (SHA-256; prefix `sha256:` omitted):

| Artifact | Digest |
| --- | --- |
| Input image.json | `506acb4113fd4f7b63f3ea78ec960bf5e835a89dea5fa9b93d0509d7d509a947` |
| Input manifest | `ec5b2335e6a5670fb6a88e782c21c6d55d6aaeb03f00998acb09e9053a9d9cd2` |
| Effective input rc layer | `77173a3c9c3fdcc664785736b5de6c41aea1a9a6bbfa3d085da54ba26bebf98f` |
| Before rc | `b8879ba82ea2c9987ef3c319a0155076b6ecda2d2b05fca7785032d3c877f24a` |
| After rc | `b45578ea6a5c57bac8dbaeaf15181b2eb0cab0ce34891fab2c551778c05ec1d5` |
| Added rc layer | `7a35a0a76c24ec1c1e3e8b4b77057752208a818a150dd76672125bf212ee0592` |
| Prepared manifest | `dc8115279c5dcf26375fd9d6ecc33dda81b4435d6791b323262b2f2043630f0d` |
| Prepared image.json | `b7b87a66e4f5d89ea87894db19be82b9dad39711d01bb595e304a8185f983e68` |

The final migration script independently reproduced identical artifact
identities in `eager-zygote-repro/`. Full report:
`/private/tmp/podish-p0-browser.XUbkZu/eager-zygote/manifest.json`.
Both generated images preserve all prior indexed layers, including
the actual input-preservation patch.
No C#, managed runtime, ANGLE or production JS modification was made.
The tests therefore use the supplied matched Browser publish and
ANGLE WebGPU assets.

## Real P03 lifecycle experiment

The real new run is
`/private/tmp/podish-p0-browser.validation.ncFmqI/lifecycle/`.
The runner additionally observes continuous tagged probe log lines
and bounded HOME state diagnostics. It does not alter the probe APK,
its producer counts, touch input, PAUSE/STOP, capture or exit gates.
This is a diagnostic run, not a performance sample. The same signed
probe APK was used, SHA-256
`0fd045909f74ddd421ce3b5775865cfcebe049e6af3cd8ca13a2155075985b46`.

The exact executed command lines and environment are archived in
`/private/tmp/podish-p0-browser.validation.ncFmqI/commands.txt`;
the corresponding `*.exit` files preserve process exit codes.
Equivalent reproduction from the repository, with all output in a
fresh external directory:

```sh
out=$(mktemp -d /private/tmp/podish-p0-browser.lifecycle.XXXXXX)
mkdir -p "$out/tmp" "$out/dotnet-home"
export TMPDIR="$out/tmp" DOTNET_CLI_HOME="$out/dotnet-home" PYTHONDONTWRITEBYTECODE=1
python3 tests/gles/run-android-frame-lifecycle-browser.py \
  --out "$out/lifecycle" \
  --native-probe-out /private/tmp/podish-game-hwui-debug.qswy0C/frame-lifecycle-angle \
  --wwwroot /private/tmp/podish-game-hwui-debug.qswy0C/browser-index-dirty-fix/wwwroot \
  --base-image /private/tmp/podish-p0-browser.XUbkZu/eager-zygote/image/image.json \
  --chrome "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
```

The runtime is the legacy hardware ANGLE WebGPU path with
`rawwasm=1&angleWebGpu=1`, 540×320, 120 dpi, requested 30 fps,
1536 MiB guest quota, one vCPU, Chrome 158.0.8127.108.
Source HEAD was `f2277cabf550689b11e0cb27e37942345ae4bd06` plus the
worktree changes (see `../source-status.txt` and `../source.diff`). The
probe-overlay image.json SHA-256 is
`e21329a015fda5d30fc9a3818ffb7bb5a3d89d6ddcd1f6695ba239de33f4617b`.
Exact inputs and runtime hashes are in the run's `config.json` and
`../input-hashes.txt` (ANGLE wasm `26798850…`, .NET native wasm
`3a78881b…`). The per-run display queue instrumenter is test-only.

### Actual results

- Eager preload begins at host T+33.704 s;
  `Installed AndroidKeyStoreProvider in 5ms.` at T+49.869 s, end
  preload T+49.874 s. The earlier eager boot latency concern did not
  prevent normal framework boot and app admission in this run.
- KeyChainService's process starts (PID 1004); there is no KeyChain
  fatal exception, crash-dialog event or other fatal exception/signal
  in the retained guest-marker log. This is actual validation of
  the specific provider-initialization repair, not a general
  keystore functionality or complete framework-health certification.
- Real app install/start, 60 validated consecutive monotonic
  phase-1 GPU readbacks and one validated phase-2 readback after
  actual Browser canvas DOWN/UP (269,168). No Android guest-touch
  fallback. Phase-1 and touch host PNGs pass exact center-pixel and
  barcode checks at 540×320.
- HOME input command returns T+337.519 s. The application logs
  `LIFECYCLE PAUSE_BEGIN phase=2` and `LIFECYCLE PAUSED phase=2`;
  the latter observed at T+357.744 s. There is **no STOP event** in
  the retained stream. The runner's combined PAUSE-and-STOP gate
  emits `BLOCKED PAUSE` at T+504.726 s; it does not mean that
  onPause was absent.
- Immediately after HOME the probe is still top-resumed; the final
  activity diagnostic at T+508.997 s reports
  `com.android.launcher3/.uioverrides.QuickstepLauncher` top-resumed.
  The actual final capture `end-boot.png` is black apart from
  system status/navigation bars. This is not evidence of the
  Launcher being drawn, healthy foreground UI, nor app STOP.
- Runner exit 1; final summary: `BLOCKED_OR_FAILED`, `guest_complete=false`,
  `lifecycle=false`, 60+1+0 readbacks, 2/3 required stage captures
  verified, reentry/phase3/Back/Destroy/COMPLETE not reached.
  SurfaceFlinger finite histories contain 61 and 31 actual-present
  rows at these checkpoints; whole-display WebGPU diagnostics show
  240 submits and 240 completions. These are not distinct app-frame
  counts or FPS; continuous presentation remains NOT_ESTABLISHED.

Primary artifacts: `summary.json`, `config.json`, `console.log`,
`guest-markers.log`, `home-probe.sh`, `app-extracted.log`,
`app-frame-readback.csv`, `surface-latency.csv`, `phase1.png`,
`touch.png` and `end-boot.png`. Captioned stage screenshot SHA-256:

| Stage | SHA-256 | Pixel check |
| --- | --- | --- |
| phase1 | `99ad1ce31947d603900c317085cfa049a7ca81eacadab19daaf6f5b41f74ce4b` | PASS |
| touch | `c4decbbf837999722c3bc0f0ecb7ac99cfe85ff1905667252ef67a2ec292d399` | PASS |
| phase3 | Not captured | NOT_RUN |

### Association with P01 and remaining independent platform blocker

The repaired instance reaches onPause without the old KeyChain crash;
the complete lifecycle gate still fails. Therefore the P01 dialog
may have contributed to the historical P03 result, but P01 is not a
sufficient explanation for P03's residual failure.

The exact interval between `HOME_COMMAND_RETURNED` and
`BLOCKED PAUSE` (167.207 host seconds) includes **52** guest
`SLOW OOM ADJ` warnings, summed **156.403 s** (individual durations
roughly 3 s), alongside persistent failed LMKD connections. The
count and sum are directly reproducible by selecting these two
markers in `guest-markers.log` and extracting the warning durations.
Summed durations do not necessarily equal exclusive host wall time.
The near-continuous 3-second waits are a strong timing candidate
for delayed ActivityManager lifecycle progress; they do not alone
prove why Launcher never visibly draws or why STOP was absent.

This matches the earlier
[LMKD boot evidence](browser-android-final-boot.md#a-concrete-late-boot-cost-not-an-absolute-readiness-gate)
and [Launcher gate investigation](browser-android-launcher-gate.md).
Stock ProcessList waits up to three LMKD reconnect intervals of
1,000 ms when no connection is available. The stock-derived fixture
lacks the daemon behavior and real kernel pressure/OOM dependencies
identified in the earlier capability probe. A pinned source patch
[`0003-skip-unavailable-lmkd-on-podish.patch`](../android/patches/frameworks/base/0003-skip-unavailable-lmkd-on-podish.patch)
already avoids the repeated waits/reconnect attempts for the
intentional light guest, returning failure rather than pretending
a daemon exists or a write succeeds.

This fixture does **not** deploy a verified source-built framework
with that patch. No trusted compiled patch artifact or local pinned
AOSP/Soong build tree was available. The actual build host is macOS
arm64; Docker daemon was unreachable and the stopped Podman VM
has a 2 GiB/100 GiB profile, not a validated x86-64 Linux Android
builder. The prior remote
[build preflight](browser-android-remote-framework-preflight.md)
also found no usable pinned build tree on its small ARM64 Linux
host. Do not replace a verified framework with ad-hoc ODEX edits,
a fake reserved socket/LMKD response or a test timeout change.

The next supported path, once a suitable authorized local
Linux x86-64 build environment with the pinned AOSP/ReDroid revisions
is available, is to
apply the repository patch series (including the eager-preload
change), build an actual services overlay and validate stock
bootclasspath compatibility:

```sh
python3 "$podish/android/apply-patches.py" --check "$build_root/source" "$build_root/redroid-patches"
python3 "$podish/android/apply-patches.py" "$build_root/source" "$build_root/redroid-patches"
bash "$podish/android/build-framework-lmkd-overlay.sh" \
  "$build_root/source" "$build_root/redroid-patches" "$build_root/lmkd-framework"
# On the Browser test host, with the real source-built artifact:
python3 android/append-framework-overlay.py \
  /private/tmp/podish-p0-browser.XUbkZu/eager-zygote/image/image.json \
  /path/to/verified/framework-overlay.tar /new/external/lmkd-image
```

This is a prospective command sequence, not an executed build.
The architecture decision below forbids LMKD enablement and remote
build/provisioning for the current follow-up.
See [build requirements and instructions](../android/README.md#smaller-framework-only-diagnostic-build);
record source and artifact hashes and use a fresh guest. If the
module-only overlay is incompatible, build the full pinned system
and vendor images. LMKD changes must preserve real memory-management
semantics; no daemon or actual key capability is to be spoofed.
Re-run the unchanged complete P03 gate on a correctly deployed
framework and inspect Launcher and Activity lifecycle evidence,
rather than repeatedly launching the unchanged blocked fixture.

### Automated tests

Recorded under `/private/tmp/podish-p0-browser.validation.ncFmqI/`:
`unit-gles.log` 10 passed / 0 failed;
`unit-games.log` 28 passed / 0 failed;
`unit-zygote.log` 4 passed / 0 failed.
All three exit codes are 0. These are parser, runner and image
migration tests; they do not supply missing lifecycle gates.
No managed project/runtime code changed in this patch, so no
affected-project managed test or re-publish is required for
this isolated image migration.

## Real P01 game entry: Shattered Pixel Dungeon

A separate fresh run with the same repaired base image and runtime
is archived at `/private/tmp/podish-p0-browser.validation.ncFmqI/shattered/`.
The pinned, unchanged official 3.3.8 Android APK passed signature
and metadata checks. Its SHA-256 is
`f4d0323def2790a6709cea2405b0f492ccb23a853232846bbd70b339ac56bcf9`;
the per-run game overlay's prepared image.json SHA-256 is
`68cfe74a59b4ec0e2327fbc3792892f1cbd9574696fba1dd9742377b82e73525`.

Equivalent reproduction (new disposable trial, not a rewrite of the
recorded artifact directory):

```sh
out=$(mktemp -d /private/tmp/podish-p0-browser.shattered.XXXXXX)
mkdir -p "$out/tmp" "$out/dotnet-home"
export TMPDIR="$out/tmp" DOTNET_CLI_HOME="$out/dotnet-home" PYTHONDONTWRITEBYTECODE=1
python3 tests/android/games/run-browser-scene.py \
  --game shattered --cts-immersive-confirmed \
  --apk /private/tmp/podish-game-admission.tFe9kY/apks/ShatteredPD-v3.3.8-Android.apk \
  --build-tools /Users/jiangyiheng/Library/Android/sdk/build-tools/35.0.0 \
  --wwwroot /private/tmp/podish-game-hwui-debug.qswy0C/browser-index-dirty-fix/wwwroot \
  --base-image /private/tmp/podish-p0-browser.XUbkZu/eager-zygote/image/image.json \
  --chrome "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" \
  --out "$out/shattered"
```

The existing CTS opt-in only confirmed the ordinary immersive-mode
teaching prompt in the disposable guest; readback matched the requested
value. No crash modal interaction or other setting change took place.

Observed in this run:

- `Installed AndroidKeyStoreProvider in 24ms.` (host T+48.345 s);
  KeyChainService process starts at T+219.498 s. No KeyChain fatal
  exception, crash dialog or other fatal exception/signal recorded.
- Actual framework ready T+220.169 s; install RC=0, T+275.918 s;
  launch RC=0, T+335.159 s.
- All 15 recorded `mCurrentFocus=Window{...}` observations identify
  `com.shatteredpixel.shatteredpixeldungeon/...android.AndroidLauncher`,
  including the last observation. Eleven SCENE_READY markers occur;
  the last is at T+458.206 s.
- The initial scene capture at T+359.071 s is near-black, despite
  game focus. No guessed input was sent. Following another bounded
  period of normal observation, the operator finished the trial
  without guest input to capture its final state.
- At T+460.413 s the actual 540×320 final canvas shows the
  identifiable Shattered Pixel Dungeon title, intro text and
  **Enter the Dungeon** button, without another window covering it.
  Independently reviewed screenshots and the separate
  `manual-qa-review.json` support the **P01 entry-focus/visible
  game gate PASS**.

| Capture | SHA-256 | Visual result |
| --- | --- | --- |
| scene-00.png | `fd83ff36b6339435c86c6efe2eba35b618144d418e361fef436fccd4495aad23` | Entry not visible |
| end-admission.png | `81f6f2880de7fe5fee52b3e49babe34f040a8955f823747d3d17ba85bc563a0a` | Identifiable unobscured game entry |

The actual runner exited 0; its raw `summary.json` remains
`ADMISSION_ONLY`, `scene_status=CAPTURES_PENDING_QA` and
`compatibility_pass=false`. Manual review applies only to observed
P01 entry/focus. It does not alter those raw statuses or establish
the Warrior scenario, actual gameplay, game touch, pause/resume,
save/reentry, app-specific renderer or FPS. Artifacts include
`config.json`, `summary.json`, `guest-markers.log`, `console.log`,
`scene-actions.json`, `scene-00.approval.json`, `qa.json` and
`manual-qa-review.json`.

## Additional real P01 focus trial: Unciv

The additional trial used the same repaired image and runtime, in
`/private/tmp/podish-p0-browser.validation.ncFmqI/unciv/`.
The unchanged pinned `Unciv-signed.apk` SHA-256 is
`f02e11184b4a0e2b22d963c687a6e189e83dc6310fcb7b6660c09d93b5516209`;
the per-run game overlay's prepared image.json SHA-256 is
`a5ff243062737f4ec2007ce8f9a7e1842ba644ed51fbe0e98bb4cf4fd70f3d94`.
The exact command in `../commands.txt` uses
`run-browser-scene.py --game unciv --cts-immersive-confirmed` and
the supplied APK/build-tools/Chrome/Browser publish/repair image paths.
No touch was authorized or sent.

- Provider installation logged (5 ms; host T+46.982 s).
  KeyChainService starts (PID 955). Retained logs contain no KeyChain
  fatal exception, crash-dialog event or other fatal exception/signal.
- Actual framework ready T+207.578 s, install RC=0 T+300.656 s,
  start RC=0 T+330.335 s.
- All 22 recorded window-focus observations identify the app's
  `com.unciv.app/com.unciv.app.AndroidLauncher` window. The last
  of 18 SCENE_READY markers is T+468.284 s.
- Actual first 540×320 capture T+359.067 s shows the identifiable
  colored hexagonal Unciv logo on white splash background, not its
  language selector or interactive game menu.
- After bounded waiting for an actual entry, the actual
  `end-admission.png` at T+470.690 s is near-black without an
  identifiable language selector, menu, interactive entry or
  blocking dialog.

| Capture | SHA-256 | Visual result |
| --- | --- | --- |
| scene-00.png | `04c91789a37d7c2c8bf237d432662307c52b214fc5ec203015f4d8371970c36c` | Actual logo splash |
| end-admission.png | `03eafe92c3f59fa10ebfd50669fff04cf2647a1365cc8491a687e82cc48c7023` | Near-black; no established entry |

Independent manual QA in `manual-qa-review.json` records
`FOCUS_PASS_GAME_ENTRY_NOT_ESTABLISHED`. The raw runner exited 0
(`../unciv.exit`) with `ADMISSION_ONLY`, a scene status
`CAPTURES_PENDING_QA`, and `compatibility_pass=false`. The
actual game focus has improved; a successful title/splash or
window-ownership check is not a substitute for a rendered
interactive entry or gameplay. No conclusion about Unciv's
remaining rendering/loading failure or FPS is established here.

## Scope of the result

| Gate | Actual outcome |
| --- | --- |
| Provider installation, repaired image | 3/3 actual Browser boots; no recorded KeyChain fatal/dialog |
| Shattered entry focus and visible title | PASS (isolated fixture; no gameplay) |
| Unciv entry focus and visible title/menu | Focus PASS; interactive entry NOT_ESTABLISHED |
| Complete P03 lifecycle | 0/1 PASS; 60+1+0 verified frames, two valid captures, PAUSE but no STOP |
| Python automated unit tests | 42/42 PASS |
| Affected managed project tests | Not applicable: no managed runtime code modification |
| Verified source-built LMKD overlay | NOT_RUN / unavailable trusted build environment |

The repaired fixture validates the P01 provider root cause and
requested mandatory Shattered entry-focus check. These are
isolated branch results; the historical follow-up's definition of
“closed” also requires integration into the mainline. P03 remains
blocked independently of the KeyChain crash. Until the framework
and Launcher lifecycle gates are actually addressed and re-tested,
there is no basis to update the complete gameplay or FPS matrix.
All raw run artifacts, images and APKs remain external.

## LMKD architecture and fixture audit

The subsequent product architecture decision is explicit: **do not run
LMKD in Podish Android**. No daemon enablement, unsupported kernel
pressure/OOM dependency implementation to accommodate it, reserved
socket/response/statistics emulation, ODEX edits, or remote build/
provisioning is authorized for this follow-up. This decision does not
change the completed run results above.

A read-only audit of the actual eager-Zygote image
`/private/tmp/podish-p0-browser.XUbkZu/eager-zygote/image/image.json`
resolves these effective files from the last matching indexed layer:

| File | Effective layer | Size |
| --- | --- | --- |
| /system/etc/init/lmkd.rc | `0d25b9c755baf28145a243be280f28c8527c45b7bdd8b0fba4af33d4d8834336` | 1979 |
| /system/etc/init/hw/init.rc | `ae808b9da937b62a374e56260d13ac7de206b8d3d3d58e05a83f06b9115fc734` | 57202 |
| /system/bin/init | `0d25b9c755baf28145a243be280f28c8527c45b7bdd8b0fba4af33d4d8834336` | 2085760 |
| /system/bin/lmkd | `ea535815ad56e91ee068cebedbeb1d9c5b2d8df5e831f05229083190e717d9da` | 71040 |
| /system/framework/services.jar | `ea535815ad56e91ee068cebedbeb1d9c5b2d8df5e831f05229083190e717d9da` | 17695348 |
| /system/framework/oat/arm64/services.odex | `0d25b9c755baf28145a243be280f28c8527c45b7bdd8b0fba4af33d4d8834336` | 48140392 |

The effective lmkd.rc's service stanza is exactly:

```text
service lmkd /system/bin/lmkd
    class core
    disabled
    user lmkd
    group lmkd system readproc
    critical
    socket lmkd seqpacket+passcred 0660 system system
    task_profiles ServiceCapacityLow
```

Effective init.rc lines 455–460 retain a stock comment about starting
lmkd and legacy kernel parameter writes/ownership changes, but contain
no `start lmkd` command. The effective init configuration does **not**
launch the daemon via its core class. The executable and some stock
configuration remain present; in particular, lmkd.rc still contains
the reinitialization action:

```text
on property:lmkd.reinit=1
    exec_background /system/bin/lmkd --reinit

on property:sys.boot_completed=1 && property:lmkd.reinit=0
    setprop lmkd.reinit 1
```

It also retains the stock `persist.device_config.lmkd_native.*`
property triggers. These are residual configuration, not observed
daemon starts. A read-only extraction of the effective init
executable (SHA-256
`f0e869be6dd3fdee9dea1c6fd784c8a5ed9dee79ff4b325095b868d3fb3be060`)
has no literal diagnostic `lmkd is disabled in the Podish guest`,
nor `ro.boot.podish` or `/system/bin/lmkd` strings. Thus the
effective legacy binary cannot be credited as a verified deployment
of the current source init guard. The historical services.odex
came from a compatibility layer, not a trusted new source build.

Across the three retained `guest-markers.log` files, none contains
init starting the LMKD service, running LMKD reinit, or reporting a
successful LMKD connection. The only matching init LMKD startup-related
line is parsing lmkd.rc (line 92 in each). SystemServer repeatedly
requests the absent LMKD service:

| Trial | Failed connection messages | Slow OOM adjustment warnings |
| --- | ---: | ---: |
| lifecycle | 23083 | 118 |
| shattered | 16541 | 100 |
| unciv | 19365 | 109 |

These are exact counts of log lines starting with the ActivityManager
failed-connection and `SLOW OOM ADJ` messages, not independent LMKD
calls or proof of exclusive wall time. For P03, the 52 warnings
during the HOME gate remain the specific measured candidate delay
reported above. No evidence links the retained reinit actions to
the P03 timeout. The actual boot profile's
`Podish.Core/AndroidDeviceConfig.cs:101` supplies
`androidboot.podish=1`, but none of the retained runs independently
reads out `ro.boot.podish` or `init.svc.lmkd`. Do not claim an
actual guest property readback from the configuration alone.

The smallest trustworthy source deployment follows the existing two
patches:

- `system/core/0006-skip-lmkd-on-podish.patch` changes init's
  `Service::Start` to reject the LMKD executable under the Podish
  property and skips LMKD registration/unregistration for Podish
  services. On Android 13 r83,
  [init/builtins.cpp](https://android.googlesource.com/platform/system/core/+/refs/tags/android-13.0.0_r83/init/builtins.cpp)
  routes `exec_background` through temporary service `Start()`,
  so the guard also covers the stock reinit action.
  [init/Android.bp](https://android.googlesource.com/platform/system/core/+/refs/tags/android-13.0.0_r83/init/Android.bp)
  builds `init_second_stage` with the installed stem `init`.
  A verified build must produce `/system/bin/init` and retain
  compatible linked dependencies.
- `frameworks/base/0003-skip-unavailable-lmkd-on-podish.patch`
  changes ProcessList's reconnect and write paths. Build `services`
  with dexpreopt disabled; package the actual executable-dex
  `/system/framework/services.jar`, removing old dependent
  services.art, ODEX, VDEX and profile artifacts via the existing
  overlay helper. The source patch's failure return is intentional,
  not fake LMKD success.

The existing fixture is an adequate disabled-startup control for
a future framework-only P03 experiment; the actual missing
`services` build cannot be supplied by another init rc change.
A formally released source-built rootfs must demonstrate both
patched binaries. If a legacy stock-derived migration is used in
future, residual reinit triggers must be audited explicitly; do not
enable the daemon to test them. The next source-build gate needs a
suitable local pinned AOSP/Soong build environment, which remains
unavailable. Record exact module hashes and compatible dependencies,
fresh guest property reads, actual daemon/process/socket absence,
init logs, absent connection retry storm and repeated slow OOM wait,
plus the original complete P03 lifecycle result before
claiming closure. No build or further runtime trial was performed
in this read-only architecture audit.
