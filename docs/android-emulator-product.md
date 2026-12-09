# Podish Android — product and first slice

Baseline: `feature/android13-emulator` @ `8be2f310`. **A small local Android
playground, not a general phone emulator or a validated game platform yet.**
Prioritize ARM64 Android 13 (API 33), offline/small games and a single low
resolution display. A device is a named launch configuration; a session is
one live guest, not a snapshot or a saved Android state. Do not imply
Play Store, Google services, x86 APK translation or game compatibility.

## Inventory and boundaries

* CLI `Podish.Cli/Program.cs` creates a `PodishRunSpec`, resolves OCI image
  config via `ContainerLaunchSpecResolver`, manages metadata and invokes
  `ContainerRuntimeService`. `run`, `start`, `ps`, `logs`, `rm`, image
  import/pull/list exist; Linux container start/exit is not Android boot
  completion. Android boots `/init`, opt-in Binder and pinned ReDroid properties
  from [android/README](../android/README.md). Runtime memory quota is guest
  pages/cache, **not total host RSS**; clean file reclaim is runtime-managed.
* `PodishContext.StartWithRootFileSystemAsync` and `StartResolvedAsync`
  convert the same spec into a `ContainerRunRequest`, then use the same
  service. Native runs have a dedicated runtime thread; browser sessions
  defer execution until the worker run loop. No pause/snapshot API.
* CLI image stores and `ContainerMetadataStore` support OCI indexed tar
  and per-container `overlay-silkfs` persistence; tmpfs is temporary.
  A prepared Android image can opt into an immutable layerfs root, writable
  boot tmpfs and a separate per-device SilkFS /data (Native directory or
  Browser OPFS). Real ReDroid early-boot diagnostics verify storage reopening
  across two sessions; full Launcher/APK lifecycle remains a separate gate.
  `BrowserLayerRootfs` streams image.json/indexes/blobs using HTTP range RPC;
  legacy temporary profiles still use a tmpfs upper.
* `Podish.Core.Native/PodishNativeApi` already has JSON create, start, stop,
  inspect, terminal and logs. **Not an Android display bridge.**
  `PodishDesktopApi` and `PodishDesktopSession.swift` currently start the
  bundled i386 Debian desktop with persistent SilkFS. `MetalDesktopView`
  drives AppKit/UIKit pointer/key/text and a CAMetalLayer. Do not repurpose
  that Debian session as Android or change its boot path. Future Android
  adapter must use the common spec and real Wayland presenter; stop and
  tear down the old session before sharing its Metal layer. Both Apple
  targets should share one SwiftUI device view.
* `Podish.Display` is native output/input abstraction; CLI Wayland SDL
  presenter already supports display and keyboard/pointer events.
  This does not prove Android touch injection. Browser React currently
  auto-boots Linux or `?android=/android/image.json`; `BrowserExports`
  constructs spec in worker, invokes the runtime and streams software
  Wayland SHM to canvas; WebGPU path uses a separate OffscreenCanvas and
  ANGLE JS worker. SAB exit signal and stop exist. Browser software boot
  reached Launcher3 with a prepared compatibility image, but pointer/touch
  forwarding is still pending.

## Capability matrix

**C** common user choice, **A** advanced/diagnostic, **Auto** by capability,
**Later** hidden or explicitly unavailable. This is a design matrix,
not a feature checklist; “slice” is the first implementation.

| Area | Desktop CLI / proposed GUI | Mobile Apple app | Browser GUI (slice) |
|---|---|---|---|
| Devices | C named profiles; OCI imported store or trusted arm64 OCI ref. Native GUI not wired | C local profiles; future bundled/imported image via sandbox picker; existing app Debian only | C named local configs; same-origin prepared Android OCI metadata path; no download catalogue |
| OS/ABI | Auto Android 13 ARM64 only | Auto ARM64; packaging needs Android-specific image/native build | Auto Android 13 ARM64 only; trimmed image recommended, no WebView/camera/etc. in lite |
| Lifecycle | CLI start/exit/stop via signals; native general container stop; Android GUI adapter later | Later Android lifecycle; background visibility != pause; iOS can suspend/kill process | C Start/Stop (discards boot tmpfs; optional /data retained); cancel by terminating worker during preparation; show session start, first frame and exit separately |
| CPU/vCPU/JIT | Auto safe build default, A exact/region/off only if build supports native AArch64 JIT; 1 vCPU default, 2/4 after SMP capability check (native opt-in) | Auto interpreter/AOT as packaged; iOS executable-memory/JIT entitlement restrictions, do not show JIT toggle; SMP not assumed | Auto 1 vCPU, exact Wasm JIT profile with 8 MiB decoded cache/address space; no native options |
| Memory | C 1.5 GiB reference budget, selectable after measurements; A cache/reclaim stats; reserve host headroom | Auto conservative host-qualified budget (no fixed claim across devices); memory warning/termination; app RSS separate | C 1/1.5/2 GiB guest budget (1.5 existing baseline; others trials); initial Wasm heap 512 MiB, max 4 GiB in standard build; reclaim reuse not RSS release |
| Screen | C low landscape 540×320 / portrait 320×540, higher resolutions after tests; host viewport scales independently | C same two profiles eventually, never rotate Android just because host rotates | C preset orientation/resolution, 120 dpi automatic; A 15/30 requested fps, not guaranteed measured rate |
| Graphics | Auto guest software ANGLE/SwiftShader first; A diagnostics only for native direct Vulkan/KosmicKrisp, native ANGLE/Zink work in progress | Auto packaged backend; Debian ANGLE Metal vs Vulkan Metal4 packaging ≠ Android hardware support | Auto guest software SHM; WebGPU experimental legacy probe path only, no silent fallback or toggle |
| Audio | Existing Linux Pulse daemon, Android audio not integrated/verified | Later audio routing/mute/interruption | Later Android audio; no volume toggles |
| Input | Existing SDL/Wayland keyboard/pointer; Android touch unverified; future mapping per device/game | UIKit touch pipeline exists for Debian; Android touch, multi-touch, hardware keyboard later | Display only; no fake clicks, gamepad or mapping; terminal diagnostic output only |
| Storage/APK | CLI import OCI/tar; opt-in independent SilkFS /data with immutable Android image; APK via future guest PM adapter; no arbitrary host shell | Later sandbox file importer, quota, explicit reset; no APK install today | Temporary default or explicit per-device OPFS SilkFS /data with optional quota; JSON profile saved locally; Android APK install not exposed |
| Networking | Default private for Android diagnostic; advanced published ports/DNS only if backend support | Later capability based; no arbitrary bind/exposed ports by default | Auto browser host bridge (private downgraded by runtime); HTTP streaming not evidence of general sockets; no port controls |
| Logs | A container logs, exit code, guest stats, copy redacted diagnostics | A local bounded logs and lifecycle errors | A bounded boot output, last error, first-frame evidence; console engine logs; no telemetry/upload |

Graphics are two independent decisions: guest producer and host presenter.
[Transport changes](graphics-transport-changes.md) removed Venus, VirGL and
MoltenVK; native Vulkan is KosmicKrisp **only**. The [direct Vulkan WSI
gate](direct-vulkan-android-wsi.md) still lacks stock SurfaceFlinger/swapchain;
three shared GPU frames and headless Vulkan work are not Android game
compatibility. Native generated GLES, ANGLE Metal for Debian, browser
ANGLE/WebGPU and Host GL/Zink experiments have different prerequisites.
Host GL/shared allocator interfaces remain WIP on their owner's branch.
No backend implementation or speculative API binding in this GUI branch.

## UX

* Desktop: compact device rail with create/select, editable profile and live
  screen in a spacious workspace, diagnostics secondary. Empty state starts
  with “Create device”; no download/boot until explicit Start.
* Phone and narrow browser: stacked workspace, display/stop above
  diagnostics while running, full-width buttons and native scrolling, touch
  sized controls; no desktop-only hover gestures. Host viewport resizes/rotates
  the canvas, not guest properties. Apple native entry will be a separate
  device sheet/library reached without changing Debian's existing start.
* Before Start show the selected source, temporary or persistent storage mode and
  capability status. For each session: preparing runtime → loading image →
  session started (waiting for display) → first frame observed; never call
  it Android ready from start result alone. Failure/exit/stop retain
  bounded diagnostics. Editing disabled during preparation/run/stop;
  settings apply to the next session, no implicit reboot. No pause,
  restart snapshot, APK install, reset-user-data or input buttons until
  those operations are real. Stop warns about temporary data or retains opted-in /data, stops guest
  with SAB control where possible, releases worker; cancel before session
  start is worker termination. A new start is a fresh session.
* Configuration persistence in localStorage (per origin); optional guest /data
  resides separately in OPFS, leased to one worker at a time. No remote account.
  Device names are plain text. Image path is
  restricted to root-relative same-origin prepared image.json with safe
  path segments, no credentials, queries, fragments or traversal. Trust
  the served image and its indexes/blobs (they can reference other URLs
  in the legacy loader); serve only prepared trusted images. No arbitrary
  host command, mount, environment variable, URL fetch on profile edit,
  or user-controlled guest init args. No analytics; no guest logs or image
  data in profile store. Export JSON only on user request. CLI consumes
  the same profile but requires an explicit trusted native image
  reference; it does not turn a browser path into a host path.

## V1 contract and implementation sequence

[`spec/android/device-v1.json`](../spec/android/device-v1.json) is the
small versioned contract: `defaults` is the saved/exported JSON shape,
`browser` describes permitted choices and automatic fields. All launch
preferences are exact types/values; name 1–60 trimmed characters, printable
text, imagePath root-relative metadata path, memory/orientation/fps from
the policy. Unknown version/fields are rejected (no silent migration).
The runtime validates independently of React. Common effective settings
(width/height, DPI, requested FPS, memory and fixed CPU profile) map to
`PodishRunSpec`; platform adapter contributes image loading, browser-only
properties, daemon registration and network. No configuration field
accepts raw commands. Existing legacy advanced launch paths remain intact.
The native CLI adapter uses the same resolved values and existing run path
with explicit native image (private networking; no wasm property); CLI and
browser sources are deliberately not interchangeable. Use a prepared
Android 13 image containing the software Wayland HWC for visible output.
The optional version-1 `browserHwTimeoutMultiplier` preference (integer 1–10,
default 5 if omitted) is available under **Advanced preferences → Framework
timeout multiplier**. It only changes Browser Android's per-session
`/system/build.prop` before init; it neither modifies the prepared image
nor affects Native. Choose 1 (unscaled) and restart for a baseline run.
See the [measured rationale and boot retest](browser-tailscale-derp-design.md#712-正式化-browser-guest-超时乘数2026-12-10).


Implemented: browser product entry `?devices=android` (also linked from
the existing console), React local multi-profile library, independent
managed validation, actual worker/canvas, stop/cancel/exit and bounded
diagnostics; `podish android-run --config FILE --image IMAGE [--dry-run]`.
The exported profile name is a UI label, not an arbitrary host or guest
hostname. The native CLI uses the existing Wayland display path, which
may require trusted packaged host ANGLE libraries even with a guest
software renderer, and an AArch64 JIT build for this fixed reference
profile. `--dry-run` prints an argument array, never a shell command.

Native Apple now has a shared SwiftUI **configuration-only** preview,
available under the macOS Desktop menu and the expanded iOS floating
toolbar. It saves one portable profile in app preferences and exports
the same JSON; the policy is generated from the authoritative contract
(`scripts/android/generate-device-contract-swift.py --check`). The
browser image path is a portable source hint, **not** a native file
location. The future Android-specific native adapter needs the generic
JSON create/start path plus an actual Wayland presenter, device
capability qualification, and a dedicated Android image. No Start
button in the preview. Debian remains the running app session.
Browser narrow view is functional; the native iOS screenshot is the
SwiftUI prototype, not an Android runtime.

See [reproduction, current evidence and remaining gates](android-device-ui-verification.md).

Subsequent gates: actual fresh software launcher/input/APK test on each
supported platform; durable /data identity and reset semantics; device
capability detection (build flags, memory, browser isolation, graphics
probe); performance measurements at low DPI/FPS; input mapping/audio;
hardware render profiles only after end-to-end SurfaceFlinger/game frames.
