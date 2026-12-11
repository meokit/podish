# Android device UI — verification and remaining gates

## Single-device welcome / fullscreen UI (current)

The original profile-library UI below is historical. Current Browser launch:
open `?devices=android`, choose orientation and memory, then Start Android.
Advanced settings can select fixture image paths and temporary storage
(empty volume ID). Click Settings in the navigation bar to stop/cancel,
change orientation or memory, see diagnostics, or confirm data reset.

Frontend-only verification (synthetic worker, real SAB ring and OPFS):

```sh
(cd Podish.Browser/frontend && npm ci && npm run dev -- --port 5174)
# Another terminal:
python3 tests/android/browser-welcome-ui.py --out artifacts/android-ui-check
```

This checks desktop/mobile layouts, edge margins, host rotation, all three
navigation packet values, settings restart, cancellation of reset, selective
data removal and refusal to reset a volume leased by another tab.
`Fiberish.Tests/VFS/EvdevTests.cs` separately verifies the actual evdev
capabilities and down/up records. After a full Wasm publish, the
browser-device and touch fixture scripts exercise real SHM and guest input.
The separate navigation fixture verifies all three Linux key press/release
pairs and the per-session `qemu.hw.mainkeys=1` override in a real guest process:

```sh
tests/android/build-browser-device-fixture.sh "$cli" /tmp/device-navigation navigation
# Serve the resulting image directory as /navigation alongside the Wasm build.
python3 tests/android/browser-navigation-ui.py --url http://127.0.0.1:8081
```

The refactor was validated with a qualified ARM64 Browser publish (37/37
shared memories verified), real synthetic guest portrait and landscape SHM
frames, stop/cancel/exit, product and legacy touchscreen delivery, and all
three HTML navigation actions delivered to guest evdev. The mobile UI and
OPFS reset tests also passed, as did the NativeAOT ARM64 publish, AppKit
launcher compilation, evdev and display aspect-fit unit tests, and local
fixture DMG packaging (including bundle and mounted-image preflight).
A separate disposable Browser session using the historical prepared Android
image with persistent storage received its first frame at T+170.4 s and
showed Android wallpaper/search/navigation by T+330 s. Reset from the
running session completed successfully. The full boot-completed and Launcher
log milestones were not observed in that window. This observation preceded
the mainkeys refinement; the final property override and navigation delivery
were verified by the synthetic guest fixture, not by a second full Android
boot. The packaged macOS fullscreen window still needs visual qualification.


## Historical initial implementation

Tested on macOS arm64, Xcode 27.2, Chrome 158, Node 22.21.1, and the
`global.json` .NET 12 preview SDK/workload. All work was in
`feature/android-emulator-product-gui` based on `8be2f310`. No host
graphics branch changes, real user images, accounts or application data.

## Run the preview

Build the ARM64 browser bundle, prepare a supported Android image following
[the image guide](../Podish.Browser/README.md#boot-an-android-13-image),
then serve its indexed tar store under the deployed site's origin:

```sh
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" \
    publish --guest-arch aarch64 --out /tmp/podish-device-web
# Link or copy a trusted prepared image store to .../wwwroot/android
python3 scripts/serve_browserwasm.py --dir /tmp/podish-device-web/wwwroot
```

Open `http://127.0.0.1:8081/?devices=android`. Creation, editing and
profile import do not boot or download an image. Save, then Start.
Without the correct same-origin image metadata and its blobs, the
actual runtime returns an error. The product needs COOP/COEP and worker,
SAB and Wasm support; browser memory limits can still terminate the
worker. Configurations are origin-local, with an explicit JSON export.
No guest data survives a worker stop. Guest input and pause are absent. Repeated worker starts also exercise idempotent Brotli asset resolution (the runtime may hand an already-resolved .br URI back to the resource loader).

## Reproduce acceptance without Android user data

The synthetic fixture is an ARM64 Linux-musl `/init` that verifies guest
boot properties and uses the existing Android HWC SHM client to submit
three known colored bands. This is a real guest process, virtual
daemon, Wayland socket/SHM, Wasm memory and browser canvas; it is **not**
Android's init, SurfaceFlinger, Launcher3, an APK or a fake UI image.
The fixture provides a tiny independent gate for the GUI transport.

The original product-layer baseline used `nonblocking` mode (a test-only
copy of the HWC client) because its normal blocking poll/read stalled.
The [async syscall observer follow-up](browser-blocking-io.md) fixes
the kernel completion path; the default `blocking` fixture now uses
`android/hwc/wayland.c` unchanged. `exit` verifies the real zero exit
status without a display. The UI smoke imposes a timeout and closes
its browser.

```sh
dotnet build Podish.Cli -c Release -p:FiberGuestI386=false \
    -p:FibercpuBakingPreset=1.5m -p:AArch64Jit=ON
cli="$PWD/Podish.Cli/bin/1.5m/Release/net12.0/Podish.Cli.dll"
# Requires zig, Python 3, Playwright + a compatible Chromium.
tests/android/build-browser-device-fixture.sh "$cli" /tmp/device-probe blocking
tests/android/build-browser-device-fixture.sh "$cli" /tmp/device-exit exit
ln -s /tmp/device-probe/.fiberpod/oci/images/localhost_podish-device-probe_test \
    /tmp/podish-device-web/wwwroot/probe
ln -s /tmp/device-exit/.fiberpod/oci/images/localhost_podish-device-probe_test \
    /tmp/podish-device-web/wwwroot/exit
python3 scripts/serve_browserwasm.py --dir /tmp/podish-device-web/wwwroot
# Separate terminal:
python3 tests/android/browser-device-ui.py --out /tmp/device-evidence \
    --image /probe/image.json --exit-image /exit/image.json
```

`--dry-run` validates and emits structured CLI argv. The effective
memory, dimensions, DPI, FPS, vCPUs and CPU options match the browser
profile, except for platform-specific network, image source and boot
properties. A live native CLI run additionally requires the prepared
native Android image and existing CLI display prerequisites
(e.g. trusted host ANGLE libraries); don't infer native Android hardware
compatibility from this command. The test profile label isn't a hostname.

Other checks:

```sh
(cd Podish.Browser/frontend && npm ci && npm run build && \
    node --test test/android-device-config.test.js && \
    npx eslint src/AndroidDevices.jsx src/android-device-config.js src/main.jsx test/android-device-config.test.js)
dotnet test Fiberish.Tests -c Release -p:FiberGuestI386=false \
    -p:FibercpuBakingPreset=1.5m -p:AArch64Jit=ON \
    --filter FullyQualifiedName~AndroidDeviceConfigTests
python3 scripts/android/generate-device-contract-swift.py --check
```

## Measured results

| Check | Result |
|---|---|
| ARM64 Browser .NET publish, Vite production build | Pass; local server with actual linked Wasm |
| Device UI | Pass: empty library, invalid URL rejection, save/reload, JSON export/import/remove, disabled running settings, 1440×900 & 390×844; no runtime/file fetch before explicit launch |
| Missing image | Real HTTP 404 → Session failed; editor unlocked |
| Synthetic guest Wayland SHM | Pass: actual 320×540 and 540×320 frames, three exact RGBA samples each; profile boot attributes checked in guest |
| Lifecycle | Pass: fresh worker after Stop, actual exit code 0, cancel during preparation; Stop fallback terminates worker after bounded 5 s without acknowledgement |
| Legacy startup | Original `?android=...` software route rendered the same synthetic guest frame; `?import=1` loaded a generated ARM64 tar `/bin/sh` and produced its real exit output |
| Native CLI | Build pass, 15 configuration tests pass, exported profile `--dry-run` correct; actual dispatch reached SDL 320×540 and the matching boot properties, then reported missing host ANGLE prerequisite |
| JavaScript | 3 config tests pass; lint of new modules passes; full legacy lint has pre-existing rules/errors in App, optimize-wasm, worker-client and Vite config |
| Apple prototype | All Swift app sources typecheck on macOS 26 and iOS 26 simulator targets; isolated preview compiled and rendered on macOS and dedicated iPhone 17 Pro iOS 26.2 simulator. No NativeAOT app package claimed; no actual Android session on Apple |
| Additional existing .NET tests | With ARM64-only build, 6 legacy ContainerLaunchSpecResolver/ContainerMemoryLimits tests failed (i386 fixture/default platform assumptions); not presented as a green full regression suite |

## Historical product-layer Android boot and hardware gates

At the original GUI baseline, a prepared stock ReDroid diagnostic image from the existing test fixtures
was started through the new device UI with 1.5 GiB/540×320. It entered
the actual guest session but emitted no frame in a 12-minute observation
window. Stop re-enabled configuration and cancel worked. The original
software Android entry with the ordinary blocking synthetic HWC client
also stalled. Instrumented local test (not committed) showed real
Wayland `get_registry` and `sync` requests, all server global events
and the callback response, but no subsequent guest bind request.
Both blocking `poll` and blocking `read` trials stalled; nonblocking
receive/yield produced exact frames. This narrows the problem to the
existing guest wait/resume path but does not establish its underlying
kernel cause. No change to the kernel, Host GL or hardware graphics
was included in the original product slice. The follow-up
[blocking I/O investigation](browser-blocking-io.md) reports the actual
scheduler fix and subsequent boot results.

Do not market the preview as a working Android game emulator until
actual full Android cold boot, first Launcher3 frame, repeated frames,
input and APK testing pass. The initial software reference remains the
only product profile. Native Vulkan/SF/swapchain, host GL ANGLE/Zink,
native iOS runtime, audio, snapshots/pause, installation, mapping and
durable guest storage remain separate acceptance gates. No such control
is exposed as functional.

## Raw evidence

The screenshots below are actual Chromium / SwiftUI captures.
The colored screens are **synthetic guest frames**, not an Android home
screen. The native previews explicitly say “NOT CONNECTED”.

- [Browser landscape frame](android-device-ui-evidence/landscape-frame.png)
- [Browser portrait frame](android-device-ui-evidence/portrait-frame.png)
- [Browser mobile profile](android-device-ui-evidence/profile-mobile.png)
- [Browser mobile settings](android-device-ui-evidence/settings-mobile.png)
- [Browser empty state](android-device-ui-evidence/empty-desktop.png)
- [macOS native configuration preview](android-device-ui-evidence/native-macos.png)
- [iPhone simulator native configuration preview](android-device-ui-evidence/native-ios.png)
- [Acceptance log](android-device-ui-evidence/acceptance.txt)
- [Legacy Linux import regression](android-device-ui-evidence/linux-regression.txt)
- [Full Android boot observation log](android-device-ui-evidence/stock-boot.txt)
- [Exported JSON example](android-device-ui-evidence/exported-profile.json)
- [Native CLI argv](android-device-ui-evidence/cli-argv.json)

Original build logs, HTTP traces, native prototype harness sources,
Wayland diagnostic tracing and additional screenshots are retained in
`/tmp/podish-product-gui/` on the test host (not shipped as runtime assets).
