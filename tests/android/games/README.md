# Android 13 real-game admission and performance gates

This is an **admission** runner for real, pinned Android APKs. It uses the
existing Android framework boot fixtures, native CLI, Browser streamed OCI
image and actual ANGLE hardware display path. It is not a game benchmark
until the game reaches a reviewed, fixed gameplay scene. Missing evidence
is not a compatibility failure of the game.

## Inputs and isolation

- macOS ARM64 native stock boot fixture produced by the existing
  [SurfaceFlinger stock-window test](../../gles/run-android-stock-window.sh):
  `android-state/.fiberpod/oci/`, `android-trial/{init,init.rc,boringssl.rc,
  fuse-connections,services/volumes.txt}` and the local volume files. Use a
  trusted fixture whose init starts `/podish-desktop/home-probe.sh` and
  logcat. The runner APFS-clones **only the OCI store** into a new workdir,
  copies trusted init/services, and creates an empty writable diagnostic
  directory. No original image, data overlay or profile is mutated.
- Native CLI publish, .NET executable, actual host ANGLE Metal driver
  directory and compositor binary built for the same revision.
- Browser **diagnostic** publish, trusted ARM64 Android 13 prepared hardware
  image (`image.json` with blobs and indexes; init runs
  `/podish-desktop/home-probe.sh`), Chromium, Playwright and psutil. Use
  `-p:PodishBootProfile=true` for real guest kmsg evidence. The normal
  release logger filters guest kmsg at Information; the UI can draw a boot
  frame without exposing any proof of Android framework readiness.
- Android SDK build-tools (`aapt`, `apksigner`), Python 3.11+, an external
  APK cache and external artifact directory. No real accounts or saves.
  The runner never downloads or installs unpinned APKs. `fetch.py` is an
  explicit opt-in download from a manifest-pinned official release/F-Droid
  URL; it checks SHA-256, signer certificate, API33 signature validity,
  declared version, launch activity, min SDK and ARM64 native ABI.
- Native boot uses the stock fixture 540×320, dpi 120, requested 60 fps,
  one vCPU and JIT exact. The default temporary-overlay trial now passes
  the product Android device profile's runtime memory quota (currently 1536 MiB);
  `--native-memory-mib` selects one of the device profile budgets. A
  disk-backed diagnostic overlay retains the previous no-quota behavior
  unless this option is supplied. Browser legacy hardware
  uses the default Android spec (540×320, dpi 120, requested **30** fps,
  one vCPU, 1536 MiB, JIT exact + 8 MiB block cache). These are not
  apples-to-apples configurations. The diagnostic profile adds overhead.
  Actual guest screen size, density, memory and renderer props are logged
  after boot gate. An app may choose its own display orientation.
- A boot-ready clean device uses normal wake and non-secure keyguard
  dismissal commands. No setup-complete property modification or credential
  change, no preinstall of an app as a system package, no storage workarounds
  or renderer feature advertisements. No direct Vulkan in the Browser.

## Commands

```sh
cd /path/to/repo
games=tests/android/games
python3 "$games/run.py" --list
python3 "$games/run.py" --game shattered --backend native-angle --dry-run
python3 -m unittest discover -s "$games" -v

cache=/path/to/external/apk-cache
bt="$HOME/Library/Android/sdk/build-tools/35.0.0"
python3 "$games/fetch.py" --game shattered --cache "$cache" --build-tools "$bt"
apk="$cache/ShatteredPD-v3.3.8-Android.apk"
out=$(mktemp -d /tmp/game-admission.XXXXXX)
python3 "$games/run.py" --game shattered --backend native-angle \
    --preflight-only --apk "$apk" --build-tools "$bt" --out "$out/apk"

# Optional: capture only the actual CLI process's own macOS window, not a
# screenshot of the entire host desktop. Requires macOS screen capture access.
swiftc tests/gles/surfaceflinger-window.swift -o "$out/window-finder"

python3 "$games/run.py" --game shattered --backend native-angle \
    --apk "$apk" --build-tools "$bt" --out "$out/native" \
    --fixture "$native_stock_fixture" --cli "$cli" --dotnet "$dotnet" \
    --angle-dir "$angle_dir" --compositor "$compositor" \
    --window-finder "$out/window-finder"
```

Native framework boot deadline 240 seconds by default. Once actual
`BOOT_READY` is observed, the app admission gate gets a bounded 420-second
budget. The per-run shell checks exact PackageManager and ActivityManager
service responses and RUNNING_UNLOCKED, runs real `pm install` (90s guest timeout) and
`am start -W` (180s guest timeout, adjusted once after observed 117s Browser launch), then repeatedly collects ActivityManager, WindowManager and
SurfaceFlinger layer evidence (up to twelve bounded snapshots, two consecutive
focused/resumed observations before capture; the host still checks reported
drawn). It does not interpret an ActivityRecord,
`Status: ok` or an Android first frame as a game-rendered frame. The
scripts terminate only the processes/sessions they own. `--timeout`
overrides boot deadline within 1–1200 seconds.

For Browser, publish from this revision (the official ANGLE WebGPU build
assets must also be staged in the publish's `wwwroot/angle-webgpu/` as
documented in [Direct host GL](../../../docs/direct-host-gl.md)):

```sh
dotnet publish Podish.Browser -c Release -p:FiberGuestI386=false \
    -p:FibercpuBakingPreset=1.5m -p:WasmBlockJit=ON \
    -p:PodishBootProfile=true -o "$out/browser-publish"
# Stage the matching trusted ANGLE build assets (mjs, wasm, commands).
cp -R "$angle_webgpu_assets" "$out/browser-publish/wwwroot/angle-webgpu"

python3 "$games/run.py" --game shattered --backend browser-angle \
    --apk "$apk" --build-tools "$bt" --out "$out/browser" \
    --wwwroot "$out/browser-publish/wwwroot" \
    --base-image "$hardware_image_json" \
    --chrome "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
```

The optional `--dismiss-system-dialog` switch follows a real observed
Android immersive first-fullscreen confirmation: the guest uses
`uiautomator dump`, rechecks the system modal focus and reports only
the exact `android:id/ok` node; the host requires a unique enabled,
clickable in-bounds system button and performs one real canvas pointer
tap. It saves before/after PNGs and node evidence. No guessed coordinates,
no secure setting override, no AI or game image inspection; if the
node is unavailable the system-dialog gate stays blocked. This is a
system interaction, not proof of game touch handling or multitouch.

For Native GLES only, `--qa-native-modal --window-finder "$finder"` is an
explicit operator-reviewed alternative for a fresh system immersive
confirmation. When the actual 540×320 guest has that window focused and
the game resumed, the trial pauses up to 60 seconds. Review the actual
`native-modal-before.png`; only if it clearly shows the normal system
confirmation, copy `qa-modal-request.json` to `qa-modal-approval.json`
and add a `"tap": [x, y]` property with the visible confirmation button's
coordinates in the guest framebuffer (exclude host window titlebar and
account for capture scale). These must be chosen from the current actual
capture, not a previous run. The runner verifies the exact PNG hash and
scene request, bounds the coordinates, rechecks guest window and activity
and issues one standard Android tap. It captures `native-modal-after.png`.
Review whether the confirmation actually disappeared; the input command's
successful return alone is not proof. No approval or a changed focus
means no input. Default trials neither review the PNG nor issue this tap.

The adapter clones the publish, appends a new APK + shell observation
layer using `android/append-framework-overlay.py`, starts the existing
range/COOP/COEP server on loopback, launches a fresh Chromium context,
and uses the legacy `?android=/game-image/image.json&rawwasm=1&angleWebGpu=1`
hardware path. It omits Playwright's default `--use-angle` (which selected
`--use-gl=disabled` on this host and made the WebGPU adapter unavailable).
It does not force a software fallback. Browser boot deadline is 1200
seconds; once boot is ready, another 420 seconds for admission. If no
guest kmsg appears within 180 seconds, the build's observability is
inadequate and the trial is stopped as `OBSERVABILITY_BLOCKED`, not
classified as a guest boot failure.

The native runner defaults to `--fs-backend overlay-tmpfs`. For large official
APKs rejected by Android PackageInstaller for real available storage, use
`--fs-backend overlay-silkfs` to allocate a separate disk-backed writable
upper for the disposable clone. This changes the tested configuration; the
runner records it and logs `df -k /data` before installation. Do not call
trials using different storage backends a performance comparison or modify
PackageInstaller's storage decision.

An uncapped generic tmpfs with an explicitly disabled runtime memory quota
has no known capacity contract and conservatively reports zero through statfs.
The native temporary-overlay runner passes the actual product profile memory
budget to the CLI, not a separate statistical capacity. Existing native
overlay creation uses an independent memory context for the writable upper
(its page-pool default quota is 2 GiB). Consequently the guest memory
budget and the observed filesystem capacity need not match; record both.
The generic unconfigured tmpfs capacity policy and native overlay
memory-context propagation are separate runtime design questions.

Repeat or batch runs, **serially**, with new artifact directories.
Pass repeatable `--game` selectors to batch to run only selected catalog
games within the chosen `--priority` (e.g. `--priority P1 --game stk --game unciv`).
For metadata-only verification of all available pinned APKs,
`batch.py --priority P1 --backend native-angle --preflight-only
--apk-dir "$cache" --build-tools "$bt" --out "$out/apk-batch"`
does not launch a guest.

```sh
python3 "$games/batch.py" --priority P0 --backend native-angle \
    --apk-dir "$cache" --build-tools "$bt" --out "$out/native-batch" \
    --fixture "$native_stock_fixture" --cli "$cli" --dotnet "$dotnet" \
    --angle-dir "$angle_dir" --compositor "$compositor" \
    --window-finder "$out/window-finder"

python3 "$games/batch.py" --priority P0 --backend browser-angle \
    --apk-dir "$cache" --build-tools "$bt" --out "$out/browser-batch" \
    --wwwroot "$out/browser-publish/wwwroot" --base-image "$hardware_image_json" \
    --chrome "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
```

A spontaneous native host runtime crash closes the current backend sweep; remaining
selected games are `NOT_RUN` rather than repeating that path.
A shared framework boot/observability blocker or an actual app and stock
process fault with identical signal, address, PC and LR stops subsequent
games on that backend (NOT_RUN, reason recorded). An unrelated stock
crash, app launch blocker or single app crash is not automatically
generalized. Native Zink uses the same guest GLES adapter with
`--backend native-zink --zink-library "$zink" --zink-driver "$kosmickrisp"`
instead of `--angle-dir`, and a known-good Zink-compatible stock fixture.
Browser direct Vulkan is NOT_SUPPORTED; WebGPU GLES is not Vulkan
passthrough. GRID remains PENDING_LICENSE (no purchase, DRM bypass or
APK). STK's Android APK contains GEVulkanDriver and freedreno; the
presence of native code does not establish which driver actually runs.
Verify backend selection and no fallback before any Vulkan result.

### Pinned local Godot exports (trusted test-only APKs)

The catalog pins Godot 4.3-stable official macOS engine and export
templates by SHA512, and the official demo archive by commit and SHA256.
Download those three exact URLs once to an external cache. The exporter
verifies them before extracting or running anything. It isolates the
editor and a generated local test-only signing identity, imports the
unchanged demo assets, sets the same seed (49301), and creates explicit
ARM64 renderer variants. TPS defaults to GLES only; its pinned original
FSR2 defaults are replaced with supported bilinear scaling for the
Compatibility/Mobile profiles, with the modified settings hash recorded. The engine's real RenderingDevice presence and
adapter version are logged at runtime; the Vulkan variant exits on
a Compatibility fallback. The runner still requires actual Vulkan
backend evidence and game pixels, not merely the renderer settings.
Native Zink supports GLES 3.0 Compatibility without transform feedback
(returning `GL_INVALID_OPERATION` on TF calls), so `squash-gles.apk` and
`tps-gles.apk` run normally on `native-zink` without preflight short-circuiting.

```sh
python3 "$games/export_godot.py" \
  --engine "$godot_cache/Godot_v4.3-stable_macos.universal.zip" \
  --templates "$godot_cache/Godot_v4.3-stable_export_templates.tpz" \
  --source "$godot_cache/demos.tar.gz" \
  --sdk "$HOME/Library/Android/sdk" --java "$JAVA_HOME" --build-tools "$bt" \
  --out "$out/godot"

# Both local artifacts are rechecked against the generated export
# manifest, actual APK hashes, local signer and API33 signature.
python3 "$games/run.py" --game godot-squash --backend native-angle \
  --preflight-only --local-export-manifest "$out/godot/export-manifest.json" \
  --apk "$out/godot/squash-gles.apk" --build-tools "$bt" --out "$out/gles-apk"

# TPS uses an official fixed 4.3-compatible demo commit, not moving master.
# Only the GLES variant is requested while direct Vulkan admission is frozen.
python3 "$games/export_godot.py" --game godot-tps --variant gles \
  --engine "$godot_cache/Godot_v4.3-stable_macos.universal.zip" \
  --templates "$godot_cache/Godot_v4.3-stable_export_templates.tpz" \
  --source "$godot_cache/tps-34b6977f3524a0ad513bda0bc06bea27e795c154.tar.gz" \
  --sdk "$HOME/Library/Android/sdk" --java "$JAVA_HOME" --build-tools "$bt" \
  --out "$out/godot-tps"
```

The runner accepts explicitly locally built manifests for the pinned Squash
and TPS sources, not a trust attestation for an arbitrary APK. The current
native direct Vulkan game path is `BLOCKED_AT_HOST_RUNTIME` and is **not**
part of further game trials pending separate defensive review. STK Vulkan
selection remains unvalidated. Godot 4.3's Vulkan template emits some
string-valued manifest attributes that legacy AAPT cannot parse;
AAPT2 reads the original APK metadata without patching the signature
or feature declarations. Both Squash variants and the TPS GLES export passed API33
`apksigner` verification and ARM64 AAPT2 metadata checks. This is
APK preflight, not proof of runtime compatibility.


## Evidence and status

The current parser may become stricter as actual evidence is collected.
Re-evaluate old, immutable artifacts and aggregate their original and
current statuses without changing the raw run:

```sh
python3 "$games/reanalyze.py" --run "$out/native" --run "$out/browser" \
    --out "$out/reanalysis"
```

Each new directory contains `config.json`, `manifest.json`, APK
badging/signature outputs, `summary.json` / CSV, and `qa.json`.
Native has `boot.log`, `host.csv`, `android-trial/engine.log`,
`android-trial/output/{runner.log,logcat.txt,admission.png}` (if capture
succeeds) and optionally real host window capture; Browser has
`console.log`, `guest-markers.log`, `http.log`, `host.csv` and actual
canvas PNGs. Host CSV is diagnostic resource sampling (native ps CPU/RSS,
Browser recursive Chromium CPU/RSS), not a measurement of GPU busy time.
Raw output and large binaries stay outside git.

| Status | Meaning |
| --- | --- |
| APK_PREFLIGHT_PASS | Provenance/metadata verified; no app launch attempted. |
| BLOCKED_AT_BOOT | Framework admission evidence missing after bounded trial. |
| BLOCKED_AT_INSTALL | Boot gate passed, no actual successful package install. |
| BLOCKED_AT_SYSTEM_DIALOG | Actual resumed/drawn game Activity, but regular Android immersive system confirmation has focus. |
| BLOCKED_AT_LAUNCH | Install succeeded, no ordered am-start and same-snapshot resumed/focused/drawn visible game Activity evidence. |
| BLOCKED_AT_HOST_RUNTIME | A spontaneous native host fatal signal or managed crash report was observed before cleanup; not a guest app crash. |
| FAIL_APP_CRASH / FAIL_APP_ANR | Actual fatal app PID / package ANR evidence; inspect shared platform correlation separately. |
| ADMISSION_ONLY | Focus, resume and reported-drawn visible Activity evidence; actual game pixels, renderer, gameplay and stability are **not** proven. |
| CAPTURES_PENDING_QA | Admission evidence plus a mechanically valid PNG, awaiting separate review. |
| OBSERVABILITY_BLOCKED / RUNNER_ERROR | Evidence transport or host runner failure. |
| NOT_RUN / NOT_SUPPORTED | Not attempted / impossible backend, not a game failure. |

Optional diagnostics: `--observe-after-admission 60` extends a focused/resumed admission with bounded guest thread-stat snapshots (not gameplay performance). Native `--host-crash-report` selects the managed fatal-crash report instead of the libfibercpu signal handler for that trial only; failures still terminate the process. Neither option is used for benchmark measurements.

An opt-in Native ANGLE Squash diagnostic (`--qa-retry`, with
`--window-finder` and a bounded `--observe-after-admission` if needed) waits
for the real focused game activity and GLES renderer marker. It saves
`qa-retry-before.png` and a `qa-retry-request.json` naming that PNG hash,
scene and the single allowed Enter action. Only after a separate operator
review confirms the current, upright retry prompt may that operator copy
the request to `qa-retry-approval.json` in the same external run directory.
The runner matches the exact request, rechecks guest focus, and issues one
normal Android Enter key event; it captures `qa-retry-after.png` for
independent review. No approval or wrong scene means no input. This is a
bounded diagnostic checkpoint, not a validated full gameplay route or
benchmark. A post-fix real trial died before the gate, so no actual Enter
was issued in that run.

No default invocation uses AI, remote QA or pixel-based game assertions.
The PNG header, dimensions and SHA-256 are recorded. A host-window
capture may include native titlebar/retina scaling; distinguish it from
the actual guest framebuffer and browser canvas. A boot screenshot is
never named `first-game-frame.png`. A failed/empty screenshot is preserved
and identified as failed capture, not as a black game screen. Later review
the actual files independently (with the scene ID, expected checks, host
timestamp, backend, dimensions and input step), and write a separate QA
decision; do not overwrite the raw PNG or promote admission to game PASS.

## Gameplay and performance (gated future stages)

The manifest lists the fixed intended scenes, not observed or validated
input routes. Do not invent coordinates for a game that never appeared.
Before recording FPS, pin the exact scene/seed or self-authored offline
save, orientation and replay steps; require a genuine game menu, gameplay
checkpoint, successful scripted input and multiple new app-produced
frames, pause/resume, ordinary exit/save/re-entry and no game-related
crash/ANR. Check renderer evidence from the app, not only SurfaceFlinger
or the host device. Save menu, first-game-frame, before/after input and
scenario checkpoints to files in a separate QA trial. Audio remains
NOT_TESTED until confirmed.

For comparable performance, use matched device dimensions/dpi/requested
FPS, CPU/memory budgets, backend versions and identical fresh save/route;
do three cold starts and three 15s warmup + 60s capture trials, no
parallel load. Keep APK install/launch, QA capture and warmup outside
the sampled time window. A baseline trial must be distinct from profiled
trials (macOS `sample` and/or emulator counters, Chromium CDP/Wasm
profile). GPU busy requires real GPU timestamps; unavailable otherwise.

`frame_metrics.py` is a strict offline parser for monotonic
`timestamp_ns` CSV of **unique frames from a named source** (not a
collector). It rejects zero/pending timestamps, duplicates, reversal and
out-of-window records. For actual frame samples in [start,end), FPS =
count / measured duration, percentiles use nearest rank on inter-frame
intervals, 1% low = reciprocal of mean of the slowest ceil(1%) intervals,
stall = gap > max(100 ms, three requested frame periods). Dropped frames
are N/A absent explicit producer/present evidence. Browser canvas
updates report canvas rate only, not game FPS. SurfaceFlinger layer
present times must identify the real game layer; deduplicate the
producer's rolling timestamp buffer before passing to the parser.

```sh
python3 "$games/frame_metrics.py" /path/to/real-frame-timestamps.csv \
    --source surfaceflinger_layer_presented --start-ns "$start_ns" \
    --end-ns "$end_ns" --target-fps 60
```

No fixed gameplay scene or gameplay-frame collector was validated in the
admission trials yet. Therefore there are **no real game FPS results**
and no raw gameplay frame CSV. The unit tests are synthetic parser fixtures,
not measured evidence. See the [run evidence](../../../docs/android13-game-admission.md).

The optional diagnostic observation also retains raw SurfaceFlinger
`--latency` histories of the actual game's SurfaceView BLAST layer (up
to four) before/after the bounded wait. For the Native raw guest log:

```sh
python3 tests/android/games/surface_latency.py \
    "$out/android-trial/output/runner.log" "$out"
```

This writes all three timestamp columns to `surface-latency.csv` and
counts finite history rows in `surface-latency-summary.json`. The first
line is a display refresh period, not app FPS. The desired timestamp
is not completed presentation. Zero/pending present timestamps and
missing layer histories remain unavailable; repeated snapshots can have
the identical old rows. This is not a continuous sample or benchmark.
The diagnostics try the exact app process from ps or ActivityManager
and retain raw guest thread listings; if no PID is established, they
explicitly log that limitation. Do not use duplicated/procfs aggregate
CPU fields as per-thread CPU measurements.

For Unciv Native only, the opt-in `--qa-unciv-language --window-finder ...`
checkpoint requests review of the current game language-selection capture.
Only a recognizable English/UK flag on the actual current selector can be
approved, using `qa-language-request.json` plus `"tap": [x,y]` in
`qa-language-approval.json`. The runner rechecks exact PNG hash, guest
540×320 geometry, current focus/resumed game, then issues one touch and
captures the before/after files. No unlabeled subsequent control is
automatically pressed. This is not a fixed gameplay scenario.
