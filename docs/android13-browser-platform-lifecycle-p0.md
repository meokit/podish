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
  --build-tools /path/to/android-sdk/build-tools/35.0.0 \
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

## Stage 1 source-built services overlay — real Browser verification

2026-12-07, source baseline `a8b96e7ad2f61a313d3a508665a51fe5f0cfc625`,
branch `verify/p03-browser-stage1`. This experiment supersedes the
earlier **NOT_RUN** source-build gate for the framework only. No
Native trial, guest setting workaround, LMKD daemon enablement or
change to the Activity gate was made.

### Inputs and reproducibility

Artifact root: `/private/tmp/podish-p03-verify.4cjmZ8/` (local,
external to the repository). Verified the independent AOSP Stage 1
tar, source provenance and both patch reverse-checks (0003 and 0006);
0004 is no longer in the patch set. The tar contains exactly
`system/framework/services.jar` and whiteouts for
`oat/arm64/services.art`, `services.odex`, `services.vdex`,
`services.jar.prof` and `services.jar.bprof` beneath the appropriate
framework directories. The JAR contains executable `classes.dex`
and `classes2.dex`; the tar member matches the standalone JAR.
The Stage 1 overlay deploys **only services**, not the separately
built init artifact.

| Artifact | SHA-256 |
| --- | --- |
| framework-overlay.tar | `0077fa50bc76c2f3f618e44a1f033304e3f62fed69cddcef1b40a7dda4323ab6` |
| services.jar | `f27c98664eeff4f7f1b7d7435c43c918662670af7e5a4717ff09d25fc206be66` |
| init (built, NOT deployed) | `3134606225a7526b3abd22c0398dfca7f0ea57e47c8b071088d1b86e96a26002` |
| Browser overlay image.json | `697d534298694b7c40c442fcce6d8aee6f12c2c194a7616e9acd680036d0a6eb` |
| ANGLE WebGPU WASM | `26798850c38dac1bdb54f64fb81f832b275fc51e60a06f396cb84a2d71f47c64` |
| dotnet.native.od74xo2tdq.wasm | `5c7f10c1b7c6d6193220d3175ab08d25d267624c9b63254158ad4626ed02878d` |
| signed synthetic frame-probe.apk | `0fd045909f74ddd421ce3b5775865cfcebe049e6af3cd8ca13a2155075985b46` |

The existing eager-Zygote/input fixture was the immutable base.
The overlay helper adds one indexed layer in a new store, with
symlinks to the base files. Base file stat manifests (size, inode,
mtime, ctime) and image.json SHA-256 were unchanged before/after
appending. The runner clones the published runtime per trial and
adds a separate guest probe/APK overlay. The native reference
runner output is read only; its config.json and APK were copied
into `native-probe-ro/`, and the APK checksum was verified
against that config before running.

Reproduction (fresh external output; SDK, ANGLE assets and base
image are supplied local inputs, not downloaded or rebuilt):

```sh
out=$(mktemp -d /private/tmp/podish-p03-verify.XXXXXX)
mkdir -p "$out/tmp" "$out/dotnet-home" "$out/native-probe-ro"
cp -cR "$SDK" "$out/dotnet-sdk"
export DOTNET_ROOT="$out/dotnet-sdk" DOTNET_CLI_HOME="$out/dotnet-home"
export TMPDIR="$out/tmp" PYTHONDONTWRITEBYTECODE=1
"$DOTNET_ROOT/dotnet" publish Podish.Browser -c Release \
  -p:FiberGuestI386=false -p:FibercpuBakingPreset=1.5m \
  -p:WasmBlockJit=ON -p:PodishBootProfile=true -o "$out/publish"
cp -R "$ANGLE_ASSETS" "$out/publish/wwwroot/angle-webgpu"
python3 android/append-framework-overlay.py "$EAGER_BASE_IMAGE" \
  "$STAGE1/framework-overlay.tar" "$out/browser-lmkd-image"
cp "$NATIVE_PROBE/config.json" "$NATIVE_PROBE/frame-probe.apk" "$out/native-probe-ro/"
chmod a-w "$out/native-probe-ro/"*
python3 tests/gles/run-android-frame-lifecycle-browser.py \
  --out "$out/lifecycle" --native-probe-out "$out/native-probe-ro" \
  --wwwroot "$out/publish/wwwroot" \
  --base-image "$out/browser-lmkd-image/image.json" --chrome "$CHROME"
python3 tests/android/games/run-browser-scene.py \
  --game shattered --cts-immersive-confirmed --apk "$SHATTERED_APK" \
  --build-tools "$BUILD_TOOLS" --wwwroot "$out/publish/wwwroot" \
  --base-image "$out/browser-lmkd-image/image.json" --chrome "$CHROME" \
  --out "$out/shattered"
```

The actual publish succeeded using a copied preview .NET SDK
and isolated CLI home/TMPDIR (initial isolated-home attempt was
cancelled in favor of the SDK copy). Compile/link warnings are
retained in publish.log. The two exact runner commands are in
run-lifecycle.sh and run-shattered.sh. Chrome 158.0.8127.108;
same device profile as earlier trial. Lifecycle prepared image.json
SHA-256: `e771739bc8dd128c4a50ecbe015004cc70f50aa964aa13b880ecce950b78e05f`.

### P03 actual lifecycle and visual evidence

All times are host-observed T+ seconds, not guest monotonic time.

| Event | Stage 1 |
| --- | ---: |
| Installed AndroidKeyStoreProvider (3 ms) | 47.623 |
| First WebGPU client target | 170.358 |
| Probe started / BOOT_READY | 192.597 / 211.329 |
| Install RC=0 / start RC=0 | 253.474 / 264.081 |
| Phase 1 capture | 280.667 |
| Real canvas touch (269,168) / delivered | 294.734 / 296.299 |
| Phase 2 capture | 302.833 |
| HOME command returned | 313.139 |
| LIFECYCLE PAUSED phase=2 | 314.052 |
| LIFECYCLE STOP phase=2 | 317.979 |
| QuickstepLauncher top-resumed | 318.525 |
| Background capture | 329.007 |
| LIFECYCLE RESUME phase=3 / resume start RC=0 | 339.141 / 340.322 |
| Phase 3 capture | 353.159 |
| Back exit / DESTROY phase=3 | 364.280 / 366.334 |
| COMPLETE and DONE | 367.601 |
| Final capture | 369.321 |

The previously missing STOP now occurs 4.840 s after HOME
returns; PAUSED occurs after 0.913 s. Both HOME window/activity
dumps returned 0. Actual browser input is proven; no guest
control touch was sent. The continuous app evidence contains
60+1+60 strictly monotonic consecutive GPU readbacks, including
all required lifecycle callbacks and COMPLETE. The background
and final canvas both visibly show the Launcher search widget,
wallpaper and Contacts icon (not just status/navigation bars).
The initial boot capture is black; successful boot means the
runner captured `end-admission.png`, not `end-boot.png`.
SurfaceFlinger actual-present history contains 60, 61 and 61
valid rows at phase1, touch and phase3; display instrumentation
records 545 submits and 545 completions. Neither metric counts
deduplicated presented app frames, and no FPS is inferred.

| Capture | SHA-256 | Result |
| --- | --- | --- |
| boot-frame.png | `776407065f98864ba384fff01c6d25a70ea7d94ba2bb28b1446b8daa1a219c63` | Initial black frame |
| phase1.png | `19e895a297d74bdd27412e81dfcf21b4b6f9a04851abd6d9e601d52ad410cc81` | Exact center/barcode PASS |
| touch.png | `339a245766fa1a97d1f9d41681ebedc6be5835bb221762e8dac0a6839321e67a` | Exact center/barcode PASS |
| background.png | `792022fa3cd8a586909a192e92a548df8f24e2a727783931e2498e5afc3a6cf6` | Launcher visibly drawn |
| phase3.png | `1910884c8c095f294c959fe06492a873dbb495033bf26edda74281e81c0e2215` | Independent exact center/barcode PASS (below) |
| end-admission.png | `beda75b162b9b6fa21413848a00eebdba077f2fb3a6dc500ebf3417f4b598c09` | Launcher visibly drawn |

**Raw runner result remains exit 1, BLOCKED_OR_FAILED.** This is
an independent test-evidence collection defect, not a missing
Activity callback or an incorrect screenshot: the finite
`phase3-app.log` no longer contains the earlier TOUCH_TARGET
layout marker. The runner requires that marker in each stage
snapshot before invoking its pixel checker. It exists in the
continuous log, and the actual phase3 SF and input diagnostics
independently give the current BLAST SurfaceView bounds
`[141,72][398,265]` (257×193). The unchanged
`check_picture(phase3.png, (141,72,257,193), 3, 60)`
was executed offline with those phase3 bounds, not inferred from
the phase1 screenshot: center RGB=(21,38,30), exact expected
value, barcode bits 001111, both PASS. The separate
`phase3-independent-qa.json` records the source geometry, PNG hash
and exact checker output; reproduction script is
`phase3-independent-qa.py` in the artifact root.
Neither raw summary nor original screenshots nor the runner's
gate were changed. Thus the required observed platform
lifecycle/visual evidence is complete, but the automated
end-to-end runner gate still needs a correction to its
stage-geometry evidence collection and a fresh passing run.
Do not label the raw runner result PASS.

### Framework conclusion and Stage 2 boundary

The full guest log records 0 failed LMKD connections, 0 slow
OOM adjustment warnings (formerly 23,083 / 118), normal
AndroidKeyStoreProvider install, actual KeyChainService start,
0 KeyChain fatal/provider exceptions or crash dialogs, and 0
fatal exception/signal messages. These are counts of actual log
matches. LMKD rc parsing remains, but no start/reinit was
observed. There is no direct guest property/process/socket
readback in this runner, so daemon absence is not certified
beyond the observed logs.

The Stage 1 framework deployment removes the LMKD delay and
the previous HOME/STOP/Launcher obstruction in the actual
Browser fixture. It does not prove that every system_server
dependency matches stock preopt artifacts: ART reports 12
ClassLoaderContext checksum mismatches involving services.jar,
e.g. expected 3679669420, found 1753578690, and classes2.dex
checksum differs too. No fatal boot incompatibility was observed
in this lifecycle trial; system_server booted and the Activity
completed. These warnings were retained, not suppressed.
Stage 2 (source-built systemimage/vendorimage with 0006 init
and consistently built dependent ART artifacts) is still the
production deployment gate, with guest property/process/socket
absence, framework health and the same lifecycle regression to
be verified. There is no evidence from this trial that it is
necessary to fix another P03 runtime blocker.

### P01 regression with the same Stage 1 runtime — Shattered

The separate disposable trial `shattered/` used the same publish
and Stage 1 base image, the pinned unchanged 3.3.8 APK
(SHA-256 `f4d0323def2790a6709cea2405b0f492ccb23a853232846bbd70b339ac56bcf9`).
Signature/metadata checks and the normal CTS opt-in completed;
the immersive confirmation readback is `confirmed`, with
disposable-trial discard policy. Prepared game image.json SHA-256
`8ec19a43cad287df93bba583e7123ad184b18616660d1b676f67991040ecd557`.

| Actual log matching lines | Earlier eager baseline P03 | Stage 1 P03 | Earlier eager baseline SPD | Stage 1 SPD |
| --- | ---: | ---: | ---: | ---: |
| Failed to connect to lmkd | 23083 | 0 | 16541 | 0 |
| SLOW OOM ADJ | 118 | 0 | 100 | 0 |
| Installed AndroidKeyStoreProvider | 1 | 1 | 1 | 1 |
| KeyChain provider fatal/crash dialog | 0 | 0 | 0 | 0 |
| ClassLoaderContext checksum mismatch | 0 | 12 | 0 | 12 |

SPD provider install took 4 ms (T+47.361); KeyChainService
started at T+198.369. No fatal exception/signal, crash-dialog
or LMKD service start/reinit line was recorded. All 14 retained
window-focus observations identify the game's own Activity;
10 SCENE_READY events, no competing system modal. The title,
intro and Enter the Dungeon button are visibly rendered upon
the very first scene capture; no obscuring window.

| Host-observed time (seconds since run start) | Previous eager SPD | Stage 1 SPD |
| --- | ---: | ---: |
| Provider installed | 48.345 | 47.361 |
| First WebGPU client target | 166.655 | 167.394 |
| BOOT_READY | 220.169 | 204.610 |
| Install RC=0 | 275.918 | 258.856 |
| Start RC=0 | 335.159 | 277.758 |
| Install-to-start interval | 59.241 | 18.902 |
| First scene PNG | 359.071 (near-black) | 316.480 (visible entry) |
| Final PNG | 460.413 (visible entry) | 407.237 (visible entry) |

These are single cold disposable guest observations with
different published runtime hashes and unaligned observation
windows, not a controlled benchmark or exact time-to-first
game frame. Boot-ready was observed 15.559 s earlier and
install-to-start 40.339 s shorter.

For the optional single action, the operator reviewed the
actual request and its SHA before approving. Step 00's text
ROI changed with the animated backdrop, so the runner recorded
`target_changed_no_touch`. The newly reviewed step 01 used
the visibly static top of the Enter the Dungeon button icon
(ROI [181,270,208,287], guest tap [194,279]); the original runner
compared that ROI byte-for-byte with the immediate pre-touch
screenshot and sent exactly one real canvas pointer at
T+364.928. No other game tap or guest input control was sent.
Step 02 at T+369.030 and the final frame at T+407.237 still
show the entry screen, not the game menu; the bounded
observation ended with a finish approval. Therefore actual
entry focus and visible rendering PASS, real canvas pointer
**sent** once, but game touch receipt/menu transition is
**NOT_ESTABLISHED**. No claim of gameplay, FPS or complete
compatibility.

| Capture | SHA-256 | Visual result |
| --- | --- | --- |
| boot-frame.png | `105f22e91d45ca15dd1cf1a02323904f7711813a74901f1eb7836859f0f83ae9` | Initial boot |
| scene-00.png | `9b076875f9887b18977662a9d019266f6e14fe2d45523073910661b2e4f65040` | Visible entry |
| scene-00-before-action.png | `7e3ea4ec021f676d92c6e4b5a66b8e70dbf2cfb5b3f1703f84f034e6f09bf835` | Changed ROI, no touch |
| scene-01.png | `c04b9b734185636d26c5803dd94a98413685c7a4f5a4c25f39070796d338f5cc` | Re-reviewed entry |
| scene-01-before-action.png | `41e1ce6fc4b4c085c806169879e170f3ffc0c902f1035853ecba543b7d7f65a2` | Static icon ROI matched |
| scene-02.png | `9fb32a724ea3d0968e5f465a51f5120d35a7a73df40d5dd4d91eb2e228df5842` | Entry remains after click |
| end-admission.png | `370c8a78b7a333a44b0400c03b8401d2b4bb02e2c7e423f351ec035f6fa81e99` | Entry remains |

Raw SPD runner exit 0, `ADMISSION_ONLY`,
`CAPTURES_PENDING_QA`, `compatibility_pass=false`; no
related fatal/shared platform faults. The full guest marker,
console, screenshot/request/approval/scene-actions files and
config/summary retain the actual observations. The immutable
base file manifests and image.json SHA-256 still match after
both trials. No original artifact was intentionally modified
and no frozen Native Vulkan path was run.

**Disposition:** Stage 1 Browser P01 entry/focus and LMKD
regression PASS, P03 actual lifecycle/three visual checks PASS
with an independent phase3 pixel check; the raw P03 automated
gate is NOT PASS due to its missing phase3 geometry marker.
Keep P03 open until the automated gate is repaired/retested,
and both P01/P03 production closure subject to integrated
source-built deployment. P02 Native remains untested by this
Browser-only experiment.
