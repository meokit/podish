# Short real stock software EGL fence fixture

Baseline `e186f4fb`. This follows the [actual Launcher content milestone](browser-android-launcher-gate.md)
and the [remote framework build preflight](browser-android-remote-framework-preflight.md).
The source-built LMKD overlay is still unavailable; this is a separate
short graphics diagnostic, not a replacement framework or a Launcher
acceptance run.

## Fixture and acceptance

A real NDK-built AArch64 Android executable calls the stock EGL/GLES2
loader in the existing lean ReDroid image. It requires the reported
renderer to contain both ANGLE and SwiftShader. It creates a 540×320
pbuffer, compiles shaders and submits a full-screen red triangle
over a blue clear. It creates a genuine `EGL_SYNC_FENCE_KHR` and
uses the same `EGL_SYNC_FLUSH_COMMANDS_BIT_KHR`, two-second
`eglClientWaitSyncKHR` deadline as the stock GLESRenderEngine path.
It records the actual fence status before and after each call and
monotonic elapsed time.

On timeout, it performs a second two-second wait on **the same
fence**, without resubmitting or forcing it to signal. The final
fixture also allows one eight-second follow-through wait for diagnosis.
It does not change SurfaceFlinger's deadline or present a fake frame.
Only actual signaled completion permits `glReadPixels`; the center
pixel must be (255, 0, 0, 255) for each of 1, 4 and 16 triangle draws.
Even if the diagnostic follow-through eventually passes pixels, a
missed initial two-second deadline is still reported as failure
(exit 2). If the fence never signals within the entire finite
window the service exits 1 without reading a pixel.

The fixture adds just a new executable and a new oneshot init stanza
to a separate overlay layer. The trigger is real
`init.svc.surfaceflinger=running`, so the measurement is deliberately
under early Android boot load, with the original software compositor
and boot animation continuing to run. No existing service, image
file, boot marker, graphics backend, HWC path, property or input was
replaced. The base metadata is the same known six-layer lean SHA-256
`32d898df2aa354843e577b2b787e042f7468dbb886ca3e15ac3d540db788470d`.
The diagnostic profile and ARM64 Chrome runtime are the same type
as in the Launcher observation (1.5m baking, exact Wasm JIT,
one vCPU, 1536 MiB guest budget).

## Actual bounded results

Three short observations were used, with predetermined limits
120, 90, and 90 seconds, respectively:

* Initial setup: Android init really started the probe; it exited 1
  at 27.964 s. The existing lean logcat filter omitted the new tag,
  so there was insufficient fixture detail. A destroyed-mutex
  FORTIFY warning appeared at process teardown; this is not sufficient
  evidence that it caused the original fence deadline.
* Diagnostic log visibility fixed: the probe logs its own measured
  status directly to the diagnostic guest kmsg, as well as Android
  logcat, without impersonating SurfaceFlinger or another service.
  Actual renderer was ANGLE / Vulkan SwiftShader. The first draw took
  1,542.60 ms to submit, then both two-second waits expired.
* Final follow-through: the same setup was rebuilt from the fixture
  including one finite eight-second diagnostic observation.
  The actual renderer was again ANGLE / Vulkan SwiftShader.

| Real measured stage | Logged fixture | Final follow-through fixture |
|---|---:|---:|
| Renderer identified | T+21.669 s | T+21.500 s |
| First draw wall time | 1,542.60 ms | 1,665.43 ms |
| Fence status before wait | UNSIGNALED | UNSIGNALED |
| First wait return / elapsed | TIMEOUT / 2,003.73 ms | TIMEOUT / 2,007.40 ms |
| Second wait | TIMEOUT / 2,008.76 ms | TIMEOUT / 2,012.84 ms |
| Follow-through wait | Not attempted | TIMEOUT / **8,018.00 ms** |
| Fence status after last wait | UNSIGNALED | UNSIGNALED |
| Pixel verification | Not reached | Not reached |
| Actual init oneshot exit | 1 | 1 |

The underlying EGL return values were
`EGL_TIMEOUT_EXPIRED_KHR = 0x30f5` and
`EGL_UNSIGNALED_KHR = 0x30f3`; both GL and EGL error state
were otherwise clear at the final assertion. The final fence
remained genuinely unsignaled across approximately **12.04 seconds
of wait calls**. Other real guest processes continued running;
SurfaceFlinger had its own actual two-second fence timeout around
T+33.7, but a first real Wayland SHM frame followed at 33.781 s.
Thus this is not confined to a compositor-native FD fence or a
late Launcher/SystemServer Binder wait. A stock pbuffer draw also
fails the deadline, with a real unsignaled EGL fence and no HWC
dependency. The earlier Launcher observation did sometimes see
normal timely wake and visible content. The short probe shows one
specific cold draw not completing within the extended window, not
a proof that **all** fences are permanently broken.

This does not determine whether the SwiftShader producer was
CPU-starved, blocked in another synchronization dependency, or missed
a wake. A process that times out and exits cannot prove eventual
completion after its exit. The next targeted diagnostic should
trace the specific SwiftShader producer and condition-variable
wait/wake plus per-thread scheduling; compare the same probe
on Native versus Wasm and under isolated versus concurrent workload.
Do not fix fidelity by synthesizing successful EGL waits, falsely
signaling a fence, or silently lengthening production timeouts.

The existing observer's successful first-frame condition is
independent of the probe, which **failed** in all three windows.
No boot-completed or Launcher-displayed milestone occurred in these
short windows (none was requested), and no input was enabled.
The bounded Stop did not acknowledge before its normal fallback;
the worker was terminated and temporary data discarded.

## Reproduce

Build with an existing Android NDK (tested r27d, API 28 compiler)
and a trusted local stock-derived prepared lean image. No AOSP
source checkout is required for this client fixture:

```sh
tests/android/build-software-egl-fence-fixture.sh \\
  /path/to/ndk/toolchains/llvm/prebuilt/host/bin/aarch64-linux-android28-clang \\
  /path/to/base/lean.json /tmp/egl-fence-fixture

dotnet publish Podish.Browser -c Release -p:FiberGuestI386=false \\
  -p:FibercpuBakingPreset=1.5m -p:WasmBlockJit=ON \\
  -p:PodishBootProfile=true -o /tmp/egl-fence-browser
ln -s /tmp/egl-fence-fixture/image /tmp/egl-fence-browser/wwwroot/android-probe
python3 scripts/serve_browserwasm.py --dir /tmp/egl-fence-browser/wwwroot --port 18970
# Separate terminal, with Playwright and psutil installed locally.
python3 tests/android/browser-android-boot-observe.py \\
  --url http://127.0.0.1:18970 --image /android-probe/image.json \\
  --out /tmp/egl-fence-result --profile-host --timeout 90 --after-frame 90 \\
  > /tmp/egl-fence-result.log 2>&1
# The probe result is separate from the observer's first-frame result.
grep -E 'PodishEglFence:|podish-egl-fence-probe.*exited' /tmp/egl-fence-result.log
```

Use `--chrome` pointing to installed Chrome if the Playwright
bundled executable is absent. The result log must contain the probe's
actual PASS line and real service exit 0 to pass both its deadline
and pixel gates. A timeout, an unobserved probe, or observer exit 0
alone is not a pass.

The final source compiles with NDK `-Wall -Wextra -Werror`; the
overlay helper indexes only the two intended fixture files, preserving
the base store. The repository commit hook applied clang-format after
the observed run, changing assertion source line numbers but not the
fixture logic; the committed source was rebuilt successfully. The four
existing Python tests also passed. Final test overlay SHA-256
`dcf13bcb1483a9dafbd7089829097fbcfbbcd144c374da5e891e795cca7f55d7`;
final test local metadata SHA-256
`6701b668fac9ff37d25a9fffca04886c023889e629e6b60f30e4b724b911a191`.
No generated binary or image is committed.

Evidence:

* [Selected real timestamps and statuses](browser-android-egl-fence-evidence/timeline.txt).
* [Initial setup original console](browser-android-egl-fence-evidence/egl-console.log.gz).
* [Two waits original console](browser-android-egl-fence-evidence/egl-logged-console.log.gz).
* [Final follow-through original console](browser-android-egl-fence-evidence/egl-followthrough-console.log.gz).
