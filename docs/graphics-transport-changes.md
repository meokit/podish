# Graphics transport changes — 2026-12-05

> **Current backend policy:** Only the pinned, packaged KosmicKrisp host ICD is
> supported. Historical multi-driver results below describe earlier experiments,
> not supported configurations. Use `PODISH_KOSMICKRISP_LIBRARY`; see
> [host Vulkan build and selection](host-vulkan-apple.md).

The earlier virtual GPU protocol experiment has been removed during
development, not retained as a compatibility fallback. The native
Vulkan driver, shared-buffer/fence layer, GPU compositor, Native ANGLE,
and browser WebGPU are independent components.

## Changes and migration

* Removed managed Venus/VirGL renderer classes and both virtual GPU
  protocol device nodes. The separate ordinary Vulkan custom device
  `/dev/podish-vulkan-direct` remains; `/dev/podish-gpu` owns
  shared allocations and common virtual sync files. No old transport
  fallback or guest capset is advertised.
* Removed Mesa guest transport HAL, custom guest Mesa Venus/VirGL/ICD
  build, guest GL driver selection, legacy PRIME provider, obsolete
  fence identity, UAPI probes and benchmark. The ordinary
  KMS/ANGLE implicit PRIME path is distinct and remains supported.
* The native package is now `PodishCompositor.framework`, built with
  DiligentCore and independent `PodishKosmicKrisp.framework`; no
  virglrenderer, libepoxy, guest protocol bridge or static protocol
  library is built or linked. The legitimate native Metal and linear
  fd import APIs remain. The old framework name appears only in
  packaging cleanup/rejection guards, never runtime selection.
* Use `scripts/apple/prepare-compositor.sh` and
  `PODISH_VULKAN_ARTIFACTS_DIR` / `PODISH_VULKAN_DEPS_DIR`.
  `prepare-kosmickrisp.sh` remains independently usable. In CLI use
  `--wayland-server --compositor /path/to/PodishCompositor.framework/PodishCompositor`.
  This only selects output; a trusted direct driver is chosen separately
  by `PODISH_KOSMICKRISP_LIBRARY`. A missing configured driver errors,
  rather than silently starting another graphics path.
* Android patch selection is consolidated into the real software,
  WebGPU and explicit direct profiles. `vulkan.podish-direct.so`
  is still Python-generated at managed build time; true gralloc/HWC
  modules are built with API 33 NDK and actual Android headers.
  Direct gralloc uses only the independent backing allocator. The
  software selection remains angle/redroid/pastel; WebGPU remains
  independent of host Vulkan.
* The Linux desktop Vulkan compositor build no longer embeds a guest
  Mesa ICD. Its current distro software GL selection is intentional
  until the separate Host GL direct integration is complete. The optional
  independent `PodishHostZink.framework` build remains, not the
  old guest VirtGL protocol. The existing Native ANGLE build still
  uses generated and legacy GLES platform glue.

## Mandatory shared GPU lifetime API for Host GL

See [the shared epoch contract](shared-gpu-epochs.md). Native import
owners call `SharedGpuPrime.AcquireDirect(file, size, alignment)`
(no legacy mode argument), retain the import through native teardown,
reserve writes via `lease.ReserveWrite(scheduler)`, wait for the
reservation's `Ready` without a device/display owner lock,
`TryBegin()`, and call `Publish()` only after native GPU completion.
Participation is mandatory for every GPU import of this backing.

A pending guest retire fence must be awaited **before** reserving the
backing write so an earlier legitimate asynchronous Wayland commit
can still be admitted. After the guest dependency signals, reserve
and independently wait for the host consumer's actual final GPU read.
Neither a signaled guest fence nor omitting a fence permits a concurrent
write. Both stages have bounded cancellation. The existing device-level
pending reservation remains during guest-fence wait, preserving
handle ownership and preventing duplicate acquire.

The compositor holds distinct consumer references on queued commands,
actual imports and retirement against native submission serials. Late
read tickets cannot resurrect retired publications. A failed import,
abandoned command, duplicate release, detach, queue/renderer shutdown,
or canceled producer operation releases only its own lifetime.

Host GL should select the new independent allocator via
`PODISH_SHARED_GPU=1` or the host shared-backing request flag (CLI
compositor already enables it on macOS). Use the same typed backing
and publication contract for Host Zink or Host ANGLE. Do not create a
GL-only allocator, assume cross-device VkImage compatibility, or
treat a guest fence as a host reader retirement. Host GL's own branch
and implementation were not modified by this work.

## Verification

Native producer drivers: Apple M5 Max, KosmicKrisp and MoltenVK 1.4.1.
The independently built compositor uses the trusted pinned KosmicKrisp
driver framework, not either producer's VkDevice. The Mac compositor
was freshly compiled from DiligentCore and compositor-only Meson sources;
the pinned existing KosmicKrisp framework was copied into the independent
build directory. The renamed driver's full patch series also applied to
a fresh pinned Mesa 26.2.7 archive.

| Check | Result |
| --- | --- |
| Shared GPU epoch unit tests + Native Core | 2456 PASS, 1 existing skip; four epoch tests include independent consumer holds, late/stale reads, cancellation, headless and cross-thread retirement |
| Wayland | 49/49 PASS after removing two obsolete provider-specific modifier cases |
| Generator | 9/9 PASS; MSBuild generation with PATH containing only Python and sh PASS |
| CLI Native/SMP builds and Native CLI publish | PASS |
| macOS Native desktop Vulkan NativeAOT publish | PASS, static archive; full signed Apple app/XCFramework packaging not executed |
| AArch64 browser Wasm publish | PASS |
| Actual Chrome WebGPU GLES | Generated Bionic GLES3 triangle and legacy EGL two GPU-only frames PASS, Apple Metal adapter, 540x320 red center and expected backgrounds |
| Actual Native ANGLE | Generated and legacy i386 GLES3 probes PASS, no host Vulkan driver needed |
| New compositor framework | Fresh macOS build PASS; `otool -L` links independent KosmicKrisp and system libraries, `nm -gU` exposes only 13 compositor API functions (including fd/Metal import); no protocol symbols or renderer source/link dependencies |
| Stock Bionic GPU presentation | Both drivers × Native/SMP PASS: late commit admitted while guest retire dependency pending, early signal held by actual consumer, cancel/retry without fd, three actual GPU compositions and old stock triangle + 4096-byte fenced readback |
| Bounded wait | Actual displayed buffer retained, acquire times out/fails rather than waiting forever, retry succeeds after genuine consumer retirement |
| Direct data plane | 8 dual-driver Native/SMP token/HAL draw/compute/sync/transfer runs PASS; four independent native-buffer allocation, pending/cancel/owner teardown tests PASS |
| Independent `sync_file` | Real Bionic Android libsync merge, poll readiness and signal-right validation PASS |
| Actual Android service allocator | Real stock init/HIDL allocator/mapper PGR1 read-only service allocation, stock Vulkan triangle GPU release-copy, 288 red/736 blue mapper readback PASS |
| Actual Android service presentation | Both drivers, real service allocated two GPU-only buffers, three frames via actual HWC helper and compositor, retire/reacquire PASS |
| Real software Android control | angle/redroid/pastel selected, actual SF/SwiftShader GLES3.1 RenderEngine running, HWC first 540×320 wl_shm frame PASS |
| Driver absence | Configured nonexistent direct driver fails explicitly, return 1 |

The service presentation test exposed a real ordering bug in the initial
epoch implementation: a third-frame acquire with a pending legitimate
guest retire fence could close reader admission before the first commit
reached Wayland. It disconnected that client. Commit `8b3cab18` fixes
the order. A dedicated Bionic test deterministically enters pending
acquire before sending the prior commit, then signals the guest fence
early while the actual consumer is still visible. All four native/SMP
producer-driver runs, bounded-timeout variant and both genuine service
presentation runs passed after the fix.

Relevant local logs/artifacts:

- `/tmp/no-venus-{accept-core,accept-wayland,generator,python-only,accept-cli,accept-native,accept-wasm}.log`
- `/tmp/compositor-only-build.log`,
  `/tmp/no-venus-kk-patch-check.log`; framework
  `/private/tmp/podish-compositor-only.ERbOhA/macosx/PodishCompositor.framework`
- `/tmp/no-venus-order-final-present-{kk,molten}-{0,1}.log`,
  `/tmp/no-venus-order-final-native-{kk,molten}-{0,1}.log`,
  `/tmp/no-venus-consumer-timeout.log`,
  `/tmp/no-venus-headless-{kk,molten}-{0,1}-{token,hal}.log`
- `/tmp/no-venus-angle-{0,1}.log`, `/tmp/no-venus-neutral-fence.log`,
  `/tmp/no-venus-invalid-driver.log`
- `/tmp/no-venus-browser-final.log`;
  actual Chrome screenshots in
  `/private/tmp/podish-no-venus-browser-final.2dGL2B/{generated,legacy}.png`
- Actual Android headless:
  `/private/tmp/podish-no-venus-boot-35F006FB/android-trial/output/runner.log`
- Actual Android service presentation:
  `/private/tmp/podish-no-venus-order-present-F5911868/android-trial/output/runner.log`
  (KosmicKrisp);
  `/private/tmp/podish-no-venus-molten-service-602F30FC/android-trial/output/runner.log`
  (MoltenVK), same directory's `engine.log` records three GPU
  compositions and `allocator-present.png` shows the true red
  triangle on blue at the end of the test.
- Software Android control path in
  `/tmp/no-venus-software-scratch`, its
  `android-trial/output/{software-probe.log,logcat.txt}`.

## Remaining limitations

The direct HAL is not complete Android Vulkan conformance. Real
SurfaceFlinger on direct graphics still fails its stock ANGLE
RenderEngine (first observed missing VK_KHR_maintenance1); public
native-window swapchain, full Android application/desktop and Linux
ICD remain future work. True Host Zink/Host ANGLE integration must
adopt the shared arbitration API. Software profile remains separate;
direct GPU paths do not relay pixels through CPU. Raw guest writable
CPU mmap accesses are not made exclusive by the GPU epoch protocol.
The new Debian software rootfs recipe and full signed Apple bundle
were not rebuilt end-to-end in this acceptance; actual software Android,
Native ANGLE, browser WebGPU, new native compositor and macOS static
NativeAOT publish were tested.

Implementation commits after independent lifecycle baseline:

- `fed80e8a` managed protocol removal and mandatory epoch contract
- `1da866f1` independent native compositor build/package
- `1f61910c` independent Android gralloc/profile
- `33b2141c` removed guest Mesa transport and revised tests
- `8f5da7cc` explicit selection/package checks and consumer rollback
- `8b3cab18` corrected two-stage pending acquire ordering
- `bd47161c` tested bounded consumer wait failure
- `4c7c47ae` required the active backing epoch at native release
