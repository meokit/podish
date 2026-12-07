# Android 13 Luanti 5.18.1: Native Zink `SIGSEGV` & Browser Menu Blocker Fixes

## Scope and Baseline

- **Base commit**: `690139b1` (`feature/android13-emulator`)
- **Branch**: `fix/luanti-zink-browser-crashes`
- **Target game**: Luanti 5.18.1 (`net.minetest.minetest`, APK SHA-256 `c421f0afa5ff25c0473c5df764ec1b38dc76090de58e4a490c633eaa6c1dfdc1`)
- **Independent scratch/evidence root**: `/tmp/podish-luanti-fix.WimUGI/` (all read-only Round-6 evidence directories, rootfs images, and APKs were left untouched).

---

## Root Causes & Minimal Fixes

### 1. Native Zink Host `SIGSEGV` (Two Independent Concurrency Bugs in `PodishHostZink`)

Neither fix introduces a global `glFinish`, disables Gallium `threaded_context` (`gdrv0`) or Zink `threaded_submit` (`zfq0`), nor falls back to software rendering.

#### 1a. Mesa `glthread` accidentally re-enabled on all GLES contexts after ES 3.0 promotion (`0x330` and `0xf0` `SIGSEGV`)

- **Root cause**: `scripts/apple/host-zink/mesa-gles2-glthread.patch` previously guarded `enable_glthread = false` with `ctx->st->ctx->API == API_OPENGLES2 && ctx->st->ctx->Version < 30`. After `mesa-es3-without-tf.patch` promoted `PodishHostZink` to ES 3.0, Mesa upgraded even `EGL_CONTEXT_CLIENT_VERSION=2` contexts to `ctx->Version == 30`, silently re-enabling `glthread` on every GLES2 and GLES3 context.
  - This caused `AngleDevice.Marshalling.cs` to release pinned client-array `GCHandle`s before `glthread` consumed draws and to issue non-marshaled `_mesa_MapBufferRange` concurrently with `glthread` on the same Gallium `threaded_context`, crashing at `host addr=0x330` (`zink_resource_buffer_barrier <- zink_set_vertex_buffers <- tc_batch_execute <- _tc_sync <- tc_buffer_map <- _mesa_MapBufferRange`).
  - It also caused all `podish_mesa_*` direct bridge hooks in `src/mesa/main/texobj.c` to call `_mesa_flush(ctx)` / `st_context(ctx)->pipe` concurrently with `glthread`, crashing at `host addr=0xf0` (`kk_draw <- kk_CmdDrawMultiEXT <- zink_draw <- tc_batch_execute <- _tc_sync <- threaded_context_unwrap_sync <- podish_zink_submit_linear <- podish_mesa_copy_draw_linear`) and breaking `tests/gles/host-gl-linear.py` and `tests/gles/host-gl-reader.py`.
- **Fix**:
  - `scripts/apple/host-zink/mesa-gles2-glthread.patch`: disable Mesa `glthread` for all `API_OPENGLES2` contexts (both ES 2.0 and ES 3.x) while preserving Gallium `threaded_context` and Zink `threaded_submit`.
  - `scripts/apple/host-zink/mesa-linear-copy.patch`: call `_mesa_glthread_finish(ctx)` at the start of every `podish_mesa_*` bridge entrypoint in `src/mesa/main/texobj.c` as defense-in-depth.

#### 1b. Unlocked cross-thread `zink_tc_fence` / `bs->fence.mfences` race in background retirement polling

- **Root cause**: `NativeGpuRetirementPump` polls `podish_zink_poll_linear` / `podish_zink_poll_fence` on a background thread without `_displayGate`. Previously those entrypoints held a `struct pipe_fence_handle *` (`zink_tc_fence`) and called `screen->base.fence_finish` (unlocked writes to `bs->fence.completed` and `bs->usage.usage`) and `pipe->fence_reference(..., NULL)` -> `destroy_fence` (unlocked `util_dynarray_delete_unordered(&bs->fence.mfences, ...)`) concurrently with `zink_flush` / `zink_batch_state_destroy`. Independently reproduced under `MallocScribble=1` (`SIGSEGV` in `zink_batch_state_destroy` dereferencing freed `0xaaaaaaaaaaaaaaaa + 0x7a`).
- **Fix**:
  - `scripts/apple/host-zink/mesa-linear-copy.patch`: capture only the immutable `uint64_t batch_id` (`screen->sem` timeline value) on the display-locked flush thread (`podish_zink_flush_batch_id`), and poll/wait directly via `vkWaitSemaphores` on `screen->sem` (`podish_zink_poll_timeline`, `podish_zink_wait_timeline`). Removed the obsolete `_Thread_local podish_zink_timeline_poll_status` hunk in `zink_screen.c`.
  - Added regression test `tests/gles/host-zink-concurrent-poll.py` verifying concurrent background polling, pixel-accurate async linear copies, and concurrent context create/destroy under `MallocScribble=1 MallocGuardEdges=1`.

---

### 2. Guest `com.android.systemui` `SIGILL` (`ILL_ILLOPC`) & Cascading Browser Binder Deadlock / Native `UnzipService` Stall

- **Root cause**: All Round-6 Luanti trials (both Browser and Native Zink) hit `Fatal signal 4 (SIGILL), code 1 (ILL_ILLOPC)` inside `com.android.systemui` (`GrallocUploadTh` / Skia) at `libhwui.so+0x33cde4`:
  ```asm
  6e71b431: sqrdmulh v17.8h, v1.8h, v17.8h
  ```
  `libfibercpu` implemented indexed `SQDMULH`/`SQRDMULH` (`VectorFamily::MulByElement`), but omitted three-same `SQDMULH`/`SQRDMULH` (`VectorFamily::Three`, `operation == 22`). Immediately after `net.minetest.minetest` started, SystemUI uploaded a launcher/splash icon through Skia's bilinear NEON pipeline, crashed with `SIGILL`, and triggered:
  - Browser `GrallocUploadTh` crash and SystemUI restart to launcher wallpaper (`luanti-0033-prime-cold`),
  - Browser `MainActivity` Binder transaction (`code=23/24`, `handle=1`) futex stall during SystemUI crash recovery (`luanti-0033`, `luanti-0033-retry`),
  - Native `UnzipService` `BackgroundServiceStartNotAllowedException` and Launcher stall (`luanti-zink-stability-retry`).
- **Fix**:
  - `libfibercpu/src/aarch64/vector.h`: implemented AArch64 three-same `SQDMULH` (`u=0`) and `SQRDMULH` (`u=1`) (`operation == 22`) for vector (`4H`, `8H`, `2S`, `4S`) and scalar (`H`, `S`, `q=1`), rejecting `size=0`, `size=3`, and invalid scalar forms, with exact `FPSR.QC` saturation tracking.
  - `libfibercpu/src/aarch64/vector_simde.h`: implemented the matching SIMDe path (`simde_vqdmulhq_s16`/`s32`, `simde_vqrdmulhq_s16`/`s32`) with active-lane-only `FPSR.QC` (`a == INT_MIN && b == INT_MIN`).
  - `tests/native/aarch64_test.cpp`: added `VectorSaturatingDoublingMultiplyThreeSame()` covering `0x6e71b431`, all 6 valid shapes, rounding ties, active/inactive lane `QC`, and 15 reserved encodings (verified on both SIMDe and non-SIMDe `-DFIBERCPU_AARCH64_SIMDE=0` builds).
  - `tests/native/aarch64_jit_test.cpp`: added `CheckThreeSameSaturatingMultiplyFallback()` exercising `0x6e71b431`, `0x4ea3b442`, and `0x7e65b484` across JIT prefix fallback in both `exact` and `region` modes.

---

### 3. Browser Luanti Main Menu Completeness (Revealed Once SystemUI Crash & Binder Hang Were Eliminated)

Once the `SIGILL` fix unblocked Browser Luanti, the first live Browser trial (`luanti-browser-fixed`) booted and rendered the menu background, 3D clouds, tabs, and button outlines with 0 crashes and 0 Binder hangs, but visual inspection of `scene-00.png` revealed two remaining Browser-only GLES2 rendering defects:

#### 3a. Missing text glyphs (`glDrawRangeElements` on GLES2)

- **Root cause**: `Podish.Browser/BrowserAngleGles.cs` lacked the GLES2 `glDrawRangeElements` (op `207`) compatibility handling that Native received in `e7430093`. Luanti's IrrlichtMt calls `glDrawRangeElements` with active client vertex arrays on its ES 2.0 context; `BrowserAngleGles.cs` bypassed `DrawClientArrays` and forwarded op `207` directly to ES 2.0 ANGLE (or returned `-EINVAL` for 64-bit guest pointers), dropping all glyph draws.
- **Fix**: `Podish.Browser/BrowserAngleGles.cs` now validates `end < start` (`GL_INVALID_VALUE`), rewrites ES 2.0 `glDrawRangeElements` to `glDrawElements` (op `105`), and routes it through `DrawClientArrays`.

#### 3b. Solid black `menu_header.png` (`672x72`) and `settings_btn.png` (`19x19`) (`GL_OES_texture_npot`)

- **Root cause**: ANGLE's WebGPU backend (`src/libANGLE/renderer/wgpu/wgpu_utils.cpp`) set `eglCaps->textureNPOT = true` but omitted `glExtensions->textureNpotOES = true` (unlike ANGLE's Metal and Vulkan backends), and `Podish.Browser/frontend/public/angle-webgpu-gles.mjs` omitted `GL_OES_texture_npot` from `guestExtensions`. In GLES2 without `GL_OES_texture_npot`, `glGenerateMipmap` on `672x72` fails with `GL_INVALID_OPERATION` (`1282`) and `GL_REPEAT` sampling on `19x19` is texture-incomplete, causing both textures to sample as opaque black `(0, 0, 0, 1)`.
- **Fix**:
  - `android/angle-webgpu/0035-enable-webgpu-oes-texture-npot.patch` (initially tested as `0034` and renumbered to `0035` on integration to avoid colliding with Track 4's `0034-preserve-webgpu-texture-mip-contents.patch`) and `android/build-angle-webgpu-wasm.sh`: enable `glExtensions->textureNpotOES = true` in `wgpu_utils.cpp` (verified forward and reverse `git apply --check`).
  - `Podish.Browser/frontend/public/angle-webgpu-gles.mjs`: expose `GL_OES_texture_npot` in `guestExtensions`.
  - Added standalone Chrome RED/GREEN gate `tests/gles/run-webgpu-npot-texture.py` + `tests/gles/webgpu-npot-texture.html` (0/2 FAIL on `module-0033-final`, 2/2 PASS on the NPOT module build) and Node extension check in `Podish.Browser/frontend/test/angle-webgpu-es3.test.mjs`.

---

## Rebuilt Artifacts (SHA-256)

| Artifact | Path under `/tmp/podish-luanti-fix.WimUGI/` | SHA-256 |
|---|---|---|
| `PodishHostZink` (Mesa 25.0.7) | `host-zink/macosx/PodishHostZink.framework/Versions/A/PodishHostZink` | `6d744b393e6970d9c987157f4c75d3903a92ab5850f4787bab3a99b0169f6714` |
| `Podish.Cli.dll` (AArch64-only, `3m`, JIT) | `cli-aarch64/Podish.Cli.dll` | `0c3a2f3ea26f24200de74eddcb360f64a176fae1e869d2bc124e9e63157c80e3` |
| `libfibercpu.dylib` (AArch64-only, `3m`, JIT) | `cli-aarch64/libfibercpu.dylib` | `5a6a041ed18f1a8eac8db84c1e8f3b36b78d412b81985d611128d623560078d4` |
| `angle-webgpu.wasm` (`module-0034`) | `angle-0034-build/module-0034/angle-webgpu.wasm` | `07d7970feda8468a85946d2dab82707f61a653559e92cd64f9880c84c41af2d4` |
| `dotnet.native.*.wasm` (`1.5m`, `WasmBlockJit=ON`, `PodishBootProfile=true`) | `browser-diag-0034/wwwroot/_framework/dotnet.native.tztecdbkp0.wasm` | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |

---

## Automated Verification Results

| Suite | Result | Details |
|---|---|---|
| Native `libfibercpu` CTest (`3m`, AArch64+i386 JIT) | **12/12 PASS** | Includes new `VectorSaturatingDoublingMultiplyThreeSame` & `CheckThreeSameSaturatingMultiplyFallback` (`exact` + `region`) + hardware differential |
| Non-SIMDe `fibercpu_aarch64_test` (`-DFIBERCPU_AARCH64_SIMDE=0`) | **PASS** | Verifies portable scalar C++ path in `vector.h` |
| Host Zink Python tests (`MallocScribble=1 MallocGuardEdges=1`) | **6/6 PASS** | `host-zink-lease.py`, `host-gl-linear.py`, `host-gl-reader.py`, `host-gl-writer.py`, new `host-zink-concurrent-poll.py` (1,920 concurrent fence/linear retirements), plus `clear+copy+glFlush+copy` reproducer |
| Standalone Chrome WebGPU probes (`module-0034`) | **ALL PASS** | `run-webgpu-npot-texture.py`: 0/2 FAIL on `0033-final` -> **2/2 PASS** on `0034`; `run-webgpu-triangle-fan.py`: **4/4 PASS**; `run-webgpu-godot-es3.py`: **ALL PASS** (0 validation errors); `run-webgpu-godot-wgsl.py`: **11/11 PASS** |
| Python `unittest` suites | **137/137 PASS** | `tests/android` (26), `tests/android/games` (75), `tests/gles` (19), `tests/vulkan` (2), `graphics/bridge` (15) |
| Node tests | **5/5 suites PASS** | `android-device-config.test.js` (7), `angle-webgpu-es3.test.mjs` (incl. `GL_OES_texture_npot`), `worker-output-irq.test.js` (1), `test_angle_manifest.mjs`, `http-rpc-shared.test.mjs` (2) |
| `.NET` test projects (sequential, `--disable-build-servers`) | **6,094 PASS, 0 FAIL, 1 SKIP** | `Fiberish.Tests` (2665/0/1), `Podish.Wayland.Tests` (53/0), `Fiberish.SilkFS.Tests` (14/0), `Fiberish.X86.Tests` (3277/0), `Podish.PerfTools.Tests` (32/0), `Podish.Pulse.Tests` (53/0) |
| Headless Bionic GLES probes | **3/3 PASS** | `run-aarch64-headless.sh` ANGLE (`PASS`), `run-aarch64-headless.sh` Zink (`PASS`), `run-android-window.sh` Zink opaque/ES3/reader (`PASS`) |

---

## Live Serial Android Verification & Visual Screenshot Review

All live Android trials ran strictly serially (at most one guest / Chrome instance at a time). All screenshots below were directly inspected visually.

| Trial | Evidence Dir (`/tmp/podish-luanti-fix.WimUGI/trials/`) | Exit / Status | Visual & Log Review |
|---|---|---|---|
| **Native Zink Luanti 5.18.1** | `luanti-zink-fixed/` | `EXIT=0`, `CAPTURES_PENDING_QA`, `process_exit_before_cleanup: null` | Full 35s post-admission observation (`84.98s -> 119.60s`). 0 host `SIGSEGV`, 0 SystemUI `SIGILL`, 0 `UnzipService` errors (`Extracting 586 entries` -> `Done extracting`). Renderer confirmed: `zink Vulkan 1.4` / `OpenGL ES 3.0 Mesa 25.0.7`. Visually verified `live-008.png` (`39eb6a87...`) and `native-window.png` (`85429ff6...`): crisp `"Luanti"` title, 4 tabs, gear icon, complete body text, `"Install a game"` button, and visibly moving 3D clouds across the 35s window. |
| **Browser Luanti 5.18.1 (`module-0033-final` + `SQDMULH` fix)** | `luanti-browser-fixed/` | `EXIT=0`, `ADMISSION_ONLY`, `crash_evidence.status: null` | First-attempt launch without any `sleep 20` workaround. 0 `GrallocUploadTh` `SIGILL`, 0 Binder `code=23/24` futex hang. Exposed black NPOT header/icon and missing ES2 `glDrawRangeElements` text glyphs in `scene-00.png`. |
| **Browser Luanti 5.18.1 (`module-0034` + `glDrawRangeElements` + `SQDMULH`)** | `luanti-browser-full-menu/` | `EXIT=0`, `ADMISSION_ONLY`, `crash_evidence.status: null` | Direct unmodified `run-browser-scene.py` launch. 0 `SIGILL`, 0 Binder hang, renderer `OpenGL ES 2.0 (ANGLE 2.1.1) / ANGLE (WebGPU, WebGPU, )`. Visually verified `scene-00.png` (`48798598...`) and `scene-01.png` (`2bd22a7d...`): full pixel-crisp `"Luanti"` title logo, settings gear icon, all 4 tabs (`Start Game`, `Join Game`, `Content`, `About`), complete body text, `"Install a game"` button, and continuously animating 3D clouds. |
| **Native Zink Mindustry (regression)** | `mindustry-zink-reg/` | `EXIT=0`, `CAPTURES_PENDING_QA`, `process_exit_before_cleanup: null` | 30s post-admission observation with 0 host `SIGSEGV` and 0 SystemUI `SIGILL`. Visually verified `native-window.png` (`54640033...`): crisp golden Mindustry `[SYSTEM] <RELEASE 150.3>` splash/loading frame on Native Zink (note: 30s observation window captures splash/loading rather than full ~65s main menu settle). |
| **Native ANGLE P02 (regression)** | `p02-angle-reg/` | `EXIT=0`, `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS` | `systemui_health: PASS` (single PID `363` across all 6 checkpoints, 0 failure events), exact `pixel_qa: PASS` for `phase1`, `touch`, and `phase3`. Visually verified `phase3.png` (`4ebc1a8c...`). |
| **Browser P03 (`module-0034` regression)** | `p03-browser-reg/` | `EXIT=0`, `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS` | Exact RGB & barcode matches for `phase1`, `touch`, and `phase3`, `display: submitted=489, completed=489`. Visually verified `phase3.png` (`cb03a41f...`). |
| **Browser Godot Squash (`module-0034` regression)** | `godot-browser-reg/` | `EXIT=0`, `ADMISSION_ONLY`, `crash_evidence.status: null` | Visually verified `end-admission.png` (`43fa57dc...`): 4 columns with directional shadows, `Score: 0`, light ground (no regression from `module-0033-final`). |

## Residual Notes

- **Unrelated stock redroid `BluetoothScanMa` `SIGABRT`**: continues to appear in headless Android 13 boots without a Bluetooth HAL (pre-existing stock redroid noise, unrelated to graphics or Luanti).
- **Host build artifacts**: `module-0034` (`angle-webgpu.wasm`) and `PodishHostZink.framework` remain out-of-tree under `/tmp/podish-luanti-fix.WimUGI/`; only source patches, scripts, tests, and documentation are committed.
