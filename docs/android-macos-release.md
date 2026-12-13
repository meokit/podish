# Andish for Apple silicon

Andish is an independent Android 13 emulator app, not the Debian desktop
`PodishApp`. It packages the existing `Podish.Cli android run` runtime with
the portable device profile, physical Android Native tarfs image, SDL,
SkiaSharp, HarfBuzz, and ANGLE (Metal presentation). The guest still uses
its own software EGL and Wayland HWC. No .NET installation, Homebrew
libraries, container image import or Terminal command is required on the
destination Mac.

## CI

Run **Build Andish macOS** (`.github/workflows/android-macos.yml`) with
the ID of a successful **Build Andish Android images** workflow. This
downloads the complete `andish-android-images` artifact (both Native and
Browser stores) and verifies its source receipt and hashes. Only the
Native store is copied into the app. An image fixture, even if its static
checks pass, is never accepted by this workflow.

The workflow uses the pinned .NET and Rust toolchains, Apple Clang, and a
NativeAOT ARM64 guest-only build. `AArch64Jit=ON` is required by the
shared Android device profile's `JitMode=exact` setting. This enables AArch64
SMP by default. The packaged Andish preflight checks that `android run` selects
four vCPUs. For local CLI comparisons, pass `--vcpus 1` to `android run`.
A generic CLI
publish without this flag can open the host SDL/ANGLE window but fails
when configuring the guest CPU; it is not an emulator release.
The CI build sets `MACOSX_DEPLOYMENT_TARGET=14.0` for the native archives
and rejects linker warnings about objects built for newer macOS
versions; the packager reads the concrete Mach-O deployment targets.
Running a package on a newer Mac is not an OS-version compatibility test.

Output artifact `andish-macos-arm64` contains:

- `Andish-arm64.dmg`: the complete app and image with a drag-to-Applications alias.
- `package-manifest.json`: runtime commit, image hashes, host ANGLE hash,
  minimum OS, architecture, signing and qualification status.
- `sha256.txt`: checksum of the DMG.

The package step verifies the ARM64 slice and host link dependencies of
each Mach-O, checks the copied image, builds the native launcher, signs
all nested binaries and the app, and runs `Andish --preflight`. This
preflight uses only system PATH, loads the actual bundled dylibs, and
runs the real CLI's `android run --dry-run --check-runtime`, which
configures the CPU profile through the native options parser (including
the required JIT). The packager then verifies the DMG checksum, mounts it
read-only, verifies the app's signature and install alias, and repeats
the preflight from the mounted image. It does not need a WindowServer
guest-boot session for these static/launch-configuration checks.

## Build locally

Prepare a formal image bundle using
[the image producer](../android/README.md#andish-native-and-browser-release-image-bundle).
On an Apple silicon build Mac:

```bash
. scripts/podish-env.sh
export NetstackRustToolchain=1.99.1
export CMAKE_BUILD_PARALLEL_LEVEL=4
export MACOSX_DEPLOYMENT_TARGET=14.0
dotnet publish Podish.Cli/Podish.Cli.csproj -c Release -r osx-arm64 \
  -p:PublishAot=true -p:PodishQualificationTools=false \
  -p:FiberGuestI386=false -p:AArch64Jit=ON -p:FibercpuBakingPreset=3m -m:1 \
  -o artifacts/andish-cli-publish
python3 scripts/apple/package-andish.py \
  --images artifacts/andish-images --publish-dir artifacts/andish-cli-publish \
  --expected-runtime-commit "$(git rev-parse HEAD)" --out artifacts/andish-macos
```

The host ANGLE archive is the macOS ARM64 Kivy ANGLE builder
`chromium-7151_rev1` release, SHA-256
`fea89ee72ebb3426ef8fd5ec90db463f9b06beb74ea858a1091bcef5a2e99b73`.
The packaging script fetches and checks this exact archive; an offline
build may pass it via `--angle-tar PATH`. It extracts only the two
expected ANGLE dylibs and the license. The launcher and NativeAOT binary
live alongside these and the other RID-published native libraries. The
package includes project licenses, .NET notices, ANGLE license and the
system/vendor Android notices from the actual rootfs.

The new output directory contains the DMG and the uncompressed
`Andish.app` for local testing. The script does not replace existing
output. To inspect the exact launch without booting:

```bash
artifacts/andish-macos/Andish.app/Contents/MacOS/Andish --preflight
```

An explicitly qualified historical fixture can use `--allow-fixture`
for local development. It produces `Andish Fixture.app` and
`Andish-Fixture-arm64.dmg`, with its own bundle identity and distinct
Application Support namespace. A fixture will not receive a distribution
signature.

## User launch and storage

Open the DMG and drag `Andish.app` to Applications, then launch the app.
The native welcome screen offers orientation, memory, a 15, 30 or 60 FPS
limit and Start Android. New profiles default to 60 FPS. Package
`libpodish_display.dylib` with the runtime for the window's display clock.
The default 960 × 540 landscape device profile comes from
`spec/android/device-v1.json`. The launcher saves the selected preferences,
sets the bundled ANGLE path, then execs the NativeAOT runtime into SDL
desktop fullscreen. The guest preserves its aspect ratio with black margins
where needed. Close and reopen the app to change settings or choose
Reset Android data. Reset requires confirmation and holds the session lock
while removing only the guest data directory.

The immutable guest rootfs remains in the app. Guest `/data` uses the
existing persistent SilkFS layerfs volume (4 GiB default quota). The app
does not need write access to Applications or the image bundle. The
following are under the user's `~/Library/Application Support/Andish/`:

- `device.json`: locally selected GUI preferences.
- `data/`: persistent Android guest data.
- `.fiberpod/`: runtime state.
- `logs/console.log`, `logs/engine.log`: current session diagnostics.
- `session.lock`: exclusive session lock, held until the runtime exits.

Closing the emulator window uses the existing native Wayland shutdown path.
For a local fixture only, a developer can run with
`--state-dir /absolute/test/directory` to isolate runtime smoke tests
from the user's persistent emulator.

## Distribution gate

The CI installer is **ad-hoc signed**, not Developer ID notarized.
This provides a complete reproducible test package, but does not imply
Gatekeeper approval of a downloaded app on another Mac. A trusted
distribution operator must sign with a valid Developer ID identity
(`package-andish.py --sign-identity 'Developer ID Application: …'`),
notarize the DMG, staple and validate the notarization receipt, then
regenerate the final distributed checksum. Native JIT uses the bundled
`com.apple.security.cs.allow-jit` entitlement when the runtime is
signed. The packager's receipt deliberately records
`notarized: false`. Neither signing credentials nor tokens are embedded
in the package.

A fresh source image boot on macOS, first frame, pointer/touch, closing
the window, and persistent storage reopening are independent real-device
release gates. The preflight does not claim to prove them.

## Local fixture evidence (2026-12-11)

The package was built and run on an Apple M5 Max, macOS 27.2.1, with
the current worktree's NativeAOT JIT runtime and the explicitly
non-release historical Native 0005 image bundle. The final DMG is
`artifacts/andish-macos-validated-fixture/Andish-Fixture-arm64.dmg`
(588,411,337 B; SHA-256
`b54f9240bc135e85681d75c70c64912e49883b17898c700b01ad3ce27c1b1ac3`).
It passed the full signed app/DMG checksum and read-only mount checks,
bundle-local library loading, and actual native exact-JIT preflight.
Six package-contract tests and sixteen Native data-volume tests passed.
The local runtime linked against the 27.2 SDK; although its final Mach-O
deployment target is 14.0, some locally cached Rust/Ring objects warned
of newer deployment targets. This is why the new CI explicitly sets
the target and fails such warnings. macOS 14 compatibility was **not**
tested locally.

The runtime smoke exposed and corrected two actual lifecycle blockers:

1. The native Wayland/KMS compositor tried to create its `/sys/devices`
   mountpoints on the immutable layerfs root (`rc=-95`). Native
   separated-data Android boots using virtual KMS now receive an empty
   boot-only writable `/sys` tmpfs, while the Browser profile remains
   unchanged. A regression mounts the real synthetic DRM sysfs tree
   and checks that populated source `/sys` directories cannot be hidden.
2. Closing the native SDL/Wayland display stopped the compositor
   daemon, but the CLI waited indefinitely for Android init. It now
   signals guest init and waits for normal runtime teardown, like the
   existing framebuffer/KMS loops.

The final fixture was launched through macOS LaunchServices with
`open -n '.../Andish Fixture.app' --args --state-dir /absolute/isolated-test`
(only the fixture isolation override; no additional guest boot flags).
The actual software Wayland client connected and Android reached
`sys.boot_completed=1` in about a minute. A second launch using the
same persistent store was rejected by the device lock with exit 125.
The actual host-window screenshot showed Android status bar content
(`artifacts/andish-macos-smoke/validated-state/boot-frame-3.png`);
later it showed a **System UI isn't responding** dialog
(`boot-frame-4.png`). A separate earlier direct CLI test of the
`/sys` workaround rendered the Android Launcher but with horizontal
banding, so neither test qualifies clean guest HOME graphics or
interactive performance.

The final fixture received SIGTERM (SDL's real quit-event path) after
the screenshot. The Wayland daemon logged display closure, the native
process exited in four seconds, the session lock became available,
and the persistent data volume's SQLite `PRAGMA quick_check` returned
`ok`. This verifies termination and database integrity, not touch
input or all cross-boot data behavior. Actual clean HOME rendering,
Android application interaction, reopening persisted user data, a
fresh source-built release image, older macOS compatibility and
Developer ID notarization remain distribution gates.
