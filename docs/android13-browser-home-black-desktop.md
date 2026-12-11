# Browser Android 13 HOME: black wallpaper and sparse launcher workspace (P05)

Baseline: `1c678c51` (I03 + ANGLE 0001–0040). This investigation
concerns the Android guest's real HOME, not the host window, and is
separate from P03 Activity lifecycle, which remains subject to its
original 60+1+60, exact pixel/barcode and actual canvas-touch gates.

## Historical and frozen inputs

The original evidence below was read only. All five Browser PNGs are
960×540. For each independently decoded RGB PNG, **all 269,568 pixels**
in the fixed rectangle `[96,108,864,459)` are exactly (0,0,0).
This region excludes the search bar and the navigation area; it is a
description of the symptom, not a general wallpaper acceptance threshold.

| Original PNG | SHA-256 |
|---|---|
| `/private/tmp/podish-browser-round7.GsPqQK/joint-0035/p03/background.png` | `ca225a9e0f8f1c4cb0cf41df57f46202d9db33ecc4538118218a2121621f7a50` |
| `/private/tmp/podish-browser-round8-input.9yl3Ub/p03-fixed-retry/background.png` | `dfc246c124c40a374985aaa4f2fe045c31c0a5dca7d4e539a1d88332976af7f9` |
| `/private/tmp/podish-browser-round9-stk.XZiHeY/p03/background.png` | `d9b0116c01723dee65f5c663b21ef9fc640212bd5aeb6832625348e8ddb4cd29` |
| `/private/tmp/podish-browser-round9-stk.XZiHeY/p03-retry2/background.png` | `ed1bd218a4bc0bfc4d241aab9d0fa9410875926acf48a6c107aa2928ad22a045` |
| `/private/tmp/podish-browser-round9-stk.XZiHeY/spd/q03-scheduled-home.png` | `c96fd9021b3fe8ec582513b2d118d280559267d450eef060d9f93f3e0c2c7a62` |

The separately reviewed historical Native ANGLE screenshot
`/private/tmp/podish-aosp-round2.HZ8ymr/nfc-trials/angle/background.png`
(SHA-256 `d048d26a165c9e853bd8c01aaa8280e4a562f55799223a88903e29b9c12263c3`)
contains the actual dark blue/purple textured stock wallpaper, camera,
gallery, contact and generic app icons. It is a 540×320 guest captured
in an enlarged 1080×704 host window; not a same-geometry controlled
Native rerun. Both are stock-derived images, but the Browser image
has deliberate app trimming and low-RAM properties.

New evidence root: `/private/tmp/podish-browser-home.ZHE5X6/`.
The normal run uses a fresh temporary guest with no persistent prior
data, one headless Chrome, 960×540/120dpi/30fps, 1536 MiB, one guest
vCPU, exact JIT and 8 MiB code cache, fresh clone of the Round9
final-publish, no changes to runtime/graphics or image layers.
Only a private prepared-image observation layer supplies the guest
test script and unchanged test APK.

| Frozen input | SHA-256 |
|---|---|
| ANGLE 0040 Wasm | `d9fe9b3974a9049c255b2452dcd01ce1568ee7b4055155917cd3244181724eb4` |
| ANGLE JS | `729c9b44580c8b104817c76d67d37fd5425a5a00d94e101c232e21261c74ca90` |
| GLES export table | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |
| dotnet.native Wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Fiberish.Core Wasm | `584de8fdd1c2f2910590e16c016a12a3cc2506b129d1113ca9b8a6b89f485055` |
| index.html | `179e81eb2b0a75ff15841742bb5fb871daf6035537eda1be8900162a23922f99` |
| Browser image.json | `c50eafcdb276bde91d7f933a9757f7a0638514cb95ed95845298aa0c98591d36` |
| OCI manifest digest | `b523fc69362fb5aeed8ba2ef64e69311a94f375d41ce7113ee214d01c6818375` |
| rootfs layer | `f62004a8a702f6abc2f131be1c729ecc80c9bc335af7f6df269f1eddd039d464` |
| graphics layer | `80ff9bbbabda7b73d7f2762451b220834ee9a54fc24a552f960bc0b8cb421734` |
| lifecycle layer | `1857e2c74e5b293a76e7fc8e611865f479bb1fb9ffac5c74c594fa83cdf9a5be` |
| Browser GLES guest adapter | `a8af22ef88b3f6e97fafb337eed1e1b513f797b1795c6de54b03f669c2207f9f` |
| Browser gralloc HAL | `fc7546d30ba41412166db34b424481ef836c380cfb5e393a5143a2469860dd9a` |
| Browser HWC HAL | `9792e1e05757528d8f8ef9efa6494c30c518808d90f46bb4e8b79d33e7745bd5` |

## Configuration vs content: the icons are not a single rendering failure

Read directly from the original Q03 Browser and Native tar-backed
indexes (files hashed by offset and size), `resource-identity.log`:

| APK (same bytes in both images) | SHA-256 |
|---|---|
| framework-res.apk | `7a73dbb5211c34429489297ec2008f557faba7de44ed73ad8951ed76689ef2b1` |
| Launcher3QuickStep.apk | `b222869eec2dbab009edc01a48e1231b0d6de97986087799fafd09d4a84aa33e` |
| SystemUI.apk | `3d3ee16dfcdc675e567397cd42cbfe4c6a65f4c5bf158ffb5003161a3b3deabc` |
| Contacts.apk | `2877891097a9c10f23a2c3f2a22d0292ecba9f75dd289987fb00a048881c85a1` |

The original framework APK contains nodpi, sw600dp and sw720dp
`default_wallpaper.png` resources (819,883 / 2,933,464 / 4,223,976 bytes).
The Launcher APK contains stock 3×3, 4×4, 5×5 and 6×5
`default_workspace` resources (read with aapt2, `workspace-xml.txt`).
They resolve intents for dialer/messaging/browser/camera/gallery/email/
music/maps/market depending on grid. **Browser trim deliberately removes
Camera2, Gallery2, Browser2, Music and other stock applications** in
`android/trim-browser-rootfs.py`; the retained Contacts, Settings,
Files and Search drawer entries are real. Missing Camera/Gallery
workspace icons therefore cannot be treated as proof of a general
bitmap failure; restoring removed stock apps is a separate image/product
choice, not an acceptable workaround for a black wallpaper.

## Normal 0040 Browser fresh HOME and real input

Run `baseline/`, `run.py`, `guest.sh`, `run.log`, exit 0. That exit
means the bounded observation finished; **not** visual HOME PASS.
Actual Chrome 158.0.8127.108. Boot ready (system boot completed and user
running unlocked) T+167.314. Quickstep selected T+182.803; the first
snapshot T+186.638 is during launcher startup (not accepted as a stable
HOME); by T+214.788 the search widget is rendered on exact black.

| Canvas PNG (not guest screencap) | T+ seconds | SHA-256 |
|---|---:|---|
| fresh.png | 186.638 | `4b032bda641d8bd33146247f0dac2fb2b87bf214b5aeb85fa81b1ca5570ebd55` |
| installed.png | 214.788 | `66b01a24d0de3388f42c8cf54e92950bf91d3dea12018add31244f428b9ef18e` |
| action-1093351625445583.png (drawer) | after 229.382 swipe | `b26a2b1a3351bf7486979808a74deec522196905e9625efd0a6ffb439589f2e4` |
| observe3.png (Settings) | 266.003 | `d237b97c9e1de9c6a4314b8c21798327f627c382ce1d57cf3fb71285de5933d4` |
| action-1093410535888375.png (return HOME) | after 288.292 tap | `a00453ae8d3b66ac01ff27d1dce38f5a5f39baec33bbc2e3bc2d9abeb4ccdbf7` |
| final.png | 387.745 | `c61968ec3cbc72ab505836e6aaa8ea33e00b97e91b68bc4c30114031e575a6e3` |

Reviewed actual drawer: swipe canvas (480,455) → (480,120) opened
search+four colored icons and text, Contacts, Files, Search, Settings.
Tap Settings icon (532,129) T+237.609 produced actual Settings splash,
then the Settings UI with a normal Taskbar tutorial. The guest reported
`com.android.settings/.Settings` top-resumed T+250.817 and T+265.496.
Tap the visible DONE button (658,444) T+280.141; tap the actual HOME
navigation button (728,517) T+288.292. The black HOME returns, with the
same Quickstep ActivityRecord `208abba` at T+294.050 and T+390.565.
The synthetic FrameProbe APK installed RC0 but has no visible launcher
entry; this is positive real stock Settings icon launch, not a test
APK launch claim.

### Actual window and graphics state

The bounded stock dumpsys calls are independently retained in
`baseline/console.log` (prefixed `GAME_ADMISSION DUMP`).
Window/Activity/Wallpaper/SF commands return RC0. Some lines in the
guest kmsg stream are truncated, so only positive unambiguous values
are used, not completeness inferred from absence.

- T+190.4 Activity: top-resumed and current focus QuickstepLauncher.
  T+191.56 Window: PID522; `SHOW_WALLPAPER`, hardware accelerated,
  transparent format, requested and actual frame 960×540, visible,
  `mHasSurface=true`, `isReadyForDisplay()=true`, `HAS_DRAWN`,
  surface alpha 1.0.
- T+191.95 wallpaper service: actual SystemUI
  `com.android.systemui.wallpapers.ImageWallpaper` component,
  bound service and engine proxies, display0, dim amount 0.0,
  no persisted custom wallpaper name, default component null.
  Window PID323, has surface/visible/on-screen/HAS_DRAWN,
  RGBX window request but RGBA8888 active SF buffer, requested
  2160×2400.
- T+192.44 SF: active Wallpaper BBQ wrapper#70 buffer 2160×2400,
  premultiplied blend, alpha 1, source crop [98,648,2062,1752],
  output visible region and displayFrame [0,0,960,540]. Quickstep#94
  active RGBA8888 buffer 960×540, premultiplied and not opaque.
  Both are final HWC CLIENT composition layers; the wallpaper
  surface is present in composition, not absent or fully clipped.
  Final SF T+392.13 still has a 2160×2400 active wallpaper buffer.
  This does not prove that its texels have the expected color.
- Launcher gfxinfo RC0: Skia OpenGL, 40 rendered frames and 19 slow
  bitmap uploads in fresh dump. The real drawer proves icons/text can
  render on this runtime. Neither metrics nor `HAS_DRAWN` prove that
  wallpaper pixels were actually uploaded or sampled correctly.
- Normal guest `screencap -p` fails RC1 in fresh and post-return
  snapshots; no nonempty PNG obtained. This is independent of actual
  Browser canvas capture, whose status/search/nav/drawer/Settings
  are visible. The gralloc HAL currently rejects SW read/write usage
  and offers no CPU lock (`android/gralloc/webgpu.c`). Historical
  `captureScreenCommon: Buffer failed to allocate: 5` is therefore
  not evidence of absence of the already allocated visible wallpaper
  layer. Do not change gralloc usage just to obtain a screenshot.
- Startup FallbackHome and Provision pause timeouts precede Launcher
  selection. No matching observed ANR/fatal exception/SIGILL or
  Dawn validation error in this baseline console; this is bounded
  observation, not full platform health proof.

## Targeted diagnostic: wallpaper producer is empty before composition

Second serial trial `diagnostic/` exit 0, ended T+376.795;
unchanged 0040 Wasm and original base image, but **diagnostic only**.
The private copy of `angle-webgpu-display.mjs` (original
`fa4d0d90d991c7b7c0c6bcc6f327e9a7a12a0ea7b9870f0b31fbc527e64c639a`,
modified `950213ed1948764a02d8385d98f96d3284d43e4a07cf30327eddd4ce71ecaa88`)
retains normal commands, textures and validation. It logs bounded
large-surface GLES command metadata and uses a separate
`copyTextureToBuffer`/mapAsync on nine 1×1 points of the actual large
gralloc textures and final 960×540 client target after normal present
submission. No texture is written, no shaders/buffers are substituted.
The full private runner and injection are preserved in
`run-diagnostic.py`, `guest-diagnostic.sh`, `readback.mjs.inc`.

T+189.006 actual `dumpsys activity service
com.android.systemui/.wallpapers.ImageWallpaper`: SystemUI PID325,
`ImageWallpaper$CanvasEngine`, visible and reported visible,
`mSurfaceCreated=true`, `mDrawingAllowed=true`, valid surface,
surface frame and **bitmap dimensions 2160×2400**, downsample bitmap
128×142. The main bitmap reference is null at the time of the dump;
the service has already drawn, and null at dump time does not show
that the bitmap was absent at draw time. This is a real Canvas/HWUI
wallpaper rather than a host background. Source window and buffers
were present.

At T+153.296/153.605/153.696, actual imported GPU allocations of
2160×2400 have IDs 18/19/20. GLES context 3 on draw ID18 and ID19
creates a texture with `glTexImage2D(GL_TEXTURE_2D,0,GL_RGBA,
2160,2400,0,GL_RGBA,GL_UNSIGNED_BYTE,NULL)`, sets
`GL_UNPACK_ALIGNMENT=1`, queries that alignment, then draws a
four-vertex `GL_TRIANGLE_STRIP` sampling the texture. No
`glTexSubImage2D` arrives at the JS transport in either sequence.
This absence is bounded to the logged commands, not direct observation
of a rejected guest call. All 14 large-texture readback records across
12 sample rounds have all nine RGBA points exactly (0,0,0,0);
the surviving ID19 remains empty across launcher startup, drawer
and app launch. This is positive evidence of an empty wallpaper
producer, not a lost SF layer or generic host canvas fill bug.
Final client target samples are opaque black where HOME is black,
and actual nonblack on ordinary UI. No readback error, Dawn validation,
or matching ANR/fatal signature observed in this bounded run.

**Primary suspected functional defect:** the Browser GLES transport
has a 16 MiB per-command transfer cap in
`Podish.Browser/BrowserAngleGles.cs`, including op169/174
(`glTexImage2D` / `glTexSubImage2D`).
A legal full 2160×2400 RGBA/UNSIGNED_BYTE upload is 20,736,000 bytes,
3,958,784 bytes over that cap. The size branch returns `-E2BIG` before
the JS transport; the normal void GLES thunk discards that return.
This matches the observed null allocation, alignment query, absent
payload and transparent wallpaper pixels. Native `GuestMemory.MaxTransfer`
is 64 MiB. The specific rejected wallpaper call's return value was
not captured by the JS-side diagnostic; controlled wire RED→GREEN
and normal fresh HOME comparison are required to turn this into a
confirmed root cause rather than a strong candidate.

The second trial used the unchanged Shattered Pixel Dungeon APK
(SHA-256 `f4d0323def2790a6709cea2405b0f492ccb23a853232846bbd70b339ac56bcf9`).
Actual drawer swipe T+236.474 displays the previous four icons plus
a fifth, SPD. Actual tap (634,128) T+250.644 yields guest
`START u0` from launcher UID10046 with category LAUNCHER and
`com.shatteredpixel.shatteredpixeldungeon/.android.AndroidLauncher`
top-resumed T+255.044. Actual intro menu visible after ordinary
Taskbar tutorial DONE tap T+290.954. The ensuing real bottom-edge
swipes revealed transient navigation; clicks were too late or did
not return HOME, and the final observed Activity remained SPD.
This is a positive app-drawer launch gate, **not** an SPD HOME/HOT
acceptance. Baseline Settings return remains independently positive.

| Diagnostic-only canvas PNG | SHA-256 |
|---|---|
| installed.png (black HOME) | `a62905f3f669a1cf10f36b6442252f7c509da78ade6733593778390bdd8e558a` |
| action-1093781432899208.png (five actual drawer icons) | `4411298ab2717a4c13e2817fe5d3a36b9da9c29d85c574bd182526e387cf7205` |
| action-1093835912543583.png (SPD intro) | `9843940b80c0f18bcbc6c83620917526d94025c8c544d71a98506b0387df6e74` |
| final.png (SPD remained foreground) | `3a9d70777642ebffa096c7c766ba85f31faf008695e82afb568d782ac6a42eb2` |

## Candidate and validation plan (offline; not yet executed)

The 2160×2400 reproduction is not a sufficient new texture contract.
Games commonly use 4096×4096 RGBA8 images: 67,108,864 bytes = exactly
64 MiB. A 32 MiB limit would only mask the wallpaper case. The
candidate is a **64 MiB inclusive maximum for CPU-source 2D
`glTexImage2D` / `glTexSubImage2D` only** (op169/174), matching the
existing Native `GuestMemory.MaxTransfer` bound. All other commands,
including 3D textures, readback, buffers and client arrays, retain the
original 16 MiB cap. PBO offsets, dimensions/format checks, checked
actual byte-span calculation, full guest memory copy checks and real
ANGLE validation stay unchanged. No wallpaper-specific exception,
format emulation, texture rescaling, larger global limit or AOSP layer
change.

The cap must apply to the existing checked `BrowserGlesWire.PixelBytes`
result, not just width×height×format bytes: GL_UNPACK_ROW_LENGTH,
SKIP_ROWS, SKIP_PIXELS and alignment determine full consumed source
span. For example, 4096² RGBA8 with one additional source pixel per
row and one skipped pixel, or one skipped source row, needs
67,125,248 bytes and must be rejected. A tight 4096² RGBA16F upload
requires 128 MiB and is not promised. Preserve the raw negative wire
return for a rejected transfer, and report GL_OUT_OF_MEMORY for the
scoped 2D cap/allocation failure so a caller using a void GL thunk
does not mistake the failure for an upload. Actual resource exhaustion
must return an honest error where recoverable, not produce a synthetic
texture or silently relax validation. A browser process terminated by
host OOM cannot be made recoverable by this change.

Memory tradeoff: one accepted 64 MiB upload may coexist with a 64 MiB
guest source, 64 MiB managed staging byte array, 64 MiB shared reply
and 64 MiB ANGLE Wasm scratch allocation, plus GPU texture storage
and backend staging. The additional three CPU-side buffers alone are
192 MiB; freed/reused capacity is not necessarily immediately returned
to the host. Source inspection shows bounded SAB request length and
ANGLE Wasm `ALLOW_MEMORY_GROWTH=1`; the normal request timeout remains
10 seconds. This is not proof a real 64 MiB request fits every device.
The guest memory budget is not a total browser-process memory limit.
Run the exact 64 MiB real wire case, inspect successful return/retirement,
absence of memory-growth/timeout/validation failures, and report the
actual configuration and measured available host memory information.
Do not claim support under a low-memory budget not exercised. If the
single transfer proves materially problematic, investigate a bounded
row-stripe implementation separately: honor original unpack stride
and skips without changing guest pixel-store state, use checked
offsets and validate the entire operation before modifying texture
contents, and preserve allocation/redefinition, error and completion
semantics. In particular, a naïve series of TexSubImage calls is not
an atomic substitute for a failed TexImage redefinition. No complex
chunking refactor is justified before measuring the direct 64 MiB path.

Offline fixtures (not compiled or executed during the scheduler's
exclusive interval):
- `tests/gles/browser-large-texture-wire.c`, selected by the existing
  serial guest wire runner's optional `large-texture` argument:
  ES2 2160×2400, small upload control, null allocation followed by full
  subimage, and full image replacement; actual raw return and four
  exact distinct RGBA corner texels.
- Separate `large-texture-4k` variant: ES3 4096×4096, same subimage
  and image exact-texel gates, positive padded 2×2 upload with row
  length/skips/alignment, exact 64 MiB boundary and both over-cap
  (padded/subimage and skipped-row/image) checks with sufficient valid
  source memory. Retain raw -E2BIG and GL_OUT_OF_MEMORY for rejection,
  confirm unchanged texture content, independently check that ordinary
  BufferData above 16 MiB is still rejected.
- Extend existing `browser-es3-net` byte-span math tests including
  wallpaper size, exact 64 MiB, padded/skipped over-cap, RGBA16F.
- Once exclusive slot is reassigned: compile/run frozen 0040 RED
  fixtures, preserving real failure logs; only then apply/compile the
  narrow candidate, run both GREEN wire fixtures and the original
  ES3 wire fixture. Keep unchanged ANGLE 0040 and image digests.
- Normal fresh 960×540 HOME visual/wallpaper actual canvas acceptance;
  true SPD drawer cold and hot icon launch, stock KEYCODE_HOME and
  returned visual HOME; exact unchanged P03 60+1+60 with original
  touch and barcode audit; relevant standalone/managed/frontend
  regression gates. No diagnostic-only output counts as product
  acceptance.

The initial two guest trials have finished and all their Chrome/guest
processes have exited. The exclusive slot has been released to the
scheduler investigation. Production code has not been changed and
RED/GREEN must wait for explicit slot reassignment.

## Frozen 0040 wire RED

After scheduler release, both original 0040 actual Browser wire runs
were performed serially; original source artifacts untouched. The
first fixture build exposed an unused test-only dlerror helper
(`red-*.log`), corrected to print the actual loader error. Frozen
`red2-large-texture` then failed at the expected transfer (exit 1).
Frozen `red2-large-texture-4k` first failed the padded positive control;
that first failure is retained. A second fixture iteration retained
the padded result and also collected both actual full upload returns.

| Frozen trial | CPU RGBA8 span | glTexSubImage2D raw rc | glTexImage2D raw rc | exact final image corners | status |
|---|---:|---:|---:|---:|---|
| `red3-large-texture` (ES2) | 20,736,000 | -7 | -7 | 0/4 (all transparent zero) | exit 1 |
| `red3-large-texture-4k` (ES3) | 67,108,864 | -7 | -7 | 0/4 (all transparent zero) | exit 1 |

The real PG raw result -7 is E2BIG; both image returns are followed
by GL error 0, consistent with the void GLES thunk losing the error.
The small upload control succeeds. This directly confirms the
marshalling cap independently of launcher composition.

Separate **pre-existing padded unpack semantic failure**: the
frozen 0040 ES3 positive padded 2×2 source (row length 5, alignment
8, skips one row and one pixel; actual span 60) produces
`00000000,00000000,00000000,ff102030` instead of
`ff102030,ff405060,ff708090,ffa0b0c0`; error 0. This
is consistent with skipped source offset not being honored by the
existing path, but no backend attribution or repair is inferred.
The full strict 4K fixture retains this gate and original failures.
A separately named `large-texture-4k-bound` test isolates tight 4K
uploads, actual padded/skip over-cap rejection and the unchanged
non-texture limit. No claim of general padded pixel correctness is
made by that independent test.

## Candidate scope

The candidate uses the Native 64 MiB transfer constant only for
op169/174 with positive CPU source span; existing 16 MiB limit
applies elsewhere. Negative/invalid spans keep the existing raw
error, full source copy and PBO pointer checks are unmodified.
Over-cap CPU texture uploads return raw -E2BIG and set
GL_OUT_OF_MEMORY; recoverable managed staging OutOfMemoryException
and SAB allocation RangeError for CPU 2D payloads return raw
-ENOMEM with GL_OUT_OF_MEMORY. Failed dispatched CPU uploads
retain their negative raw result and record a GL error. The JS
worker request plumbing, timeout, ANGLE allocator and backend
validation otherwise remain unchanged.

The current input-only transfer path is guest→managed byte array→
SAB→ANGLE heap, with ANGLE internal mapped staging/GPU transfer and
the generic SAB→managed copy-back even for input-only opcodes.
These are actual existing copies, not a claimed zero-copy path;
cross-worker staging optimization belongs to a separate task rather
than this cap correction.

## Fresh publish and wire GREEN (tight texture scope)

`publish-candidate.sh` exports the baseline source into a separate
new tree, overlays only the candidate source/tests, uses the pinned
Round9 SDK, same 1.5m AArch64 archive, exact Wasm flags and copies
the unchanged 0040 ANGLE assets. Fresh publish exit 0; no reuse of
old managed publish. There is no source change to Fiberish.Core or
Podish.Core, though the fresh Core managed Wasm bytes differ from
the historical publish. The native Wasm and all ANGLE module bytes
are identical to the historical values above.

| Candidate artifact | SHA-256 |
|---|---|
| dotnet.native Wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Fiberish.Core Wasm | `6379398bf764be5fe877bcebc708876843ad4b8d85ba6e9af41b15654946c6fd` |
| Podish.Browser Wasm | `9924bb8d17a44ac40c9a945355171ba8dc18867006d1d8981c0f2e9963f17465` |
| Podish.Browser R2R Wasm | `8f3b273daac46be1ba0c55578be31ed8bc6cdf8e1fd99d3fee667a0518689a40` |
| angle-webgpu-probe.mjs | `b53d7f2683ddb375e041da93a1003d60b13e7ec7f15d84cdf97916c2ccbf2314` |
| ANGLE 0040 Wasm | `d9fe9b3974a9049c255b2452dcd01ce1568ee7b4055155917cd3244181724eb4` |

`red4-*` repeats both frozen REDs with bounded terminal retention,
showing both direct raw -7 results and each of the four all-zero
subimage/image corners. The same fixture implementation was then
run against the fresh candidate, serially:

| Actual Browser wire trial | Sub/image raw rc | Exact RGBA corners | Guest monotonic call durations (sub/image) | Exit |
|---|---|---|---|---:|
| `green-large-texture` ES2 2160×2400 | 0 / 0 | 4/4 + 4/4 | 24 / 26 ms | 0 |
| `green-large-texture-4k` ES3 4096² | 0 / 0 | 4/4 + 4/4 | 91 / 62 ms | 1 (original padded gate remains RED) |
| `green-large-texture-4k-bound` ES3 4096² | 0 / 0 | 4/4 + 4/4 | 68 / 63 ms | 0 |

All successful full uploads are exact real FBO readback of corner
words, little-endian RGBA: `ff1428e0 ff28c814 ffd0401e ff80a0f0`
for the full subimage, `ffebd71f ffd737eb ff2fbfe1 ff7f5f0f`
for image replacement. GL error 0. On both 4K trials the positive
span 67,108,864 bytes succeeds and each actual over-cap 67,125,248
byte span is rejected with raw -7 and GL_OUT_OF_MEMORY. Prior image
corners remain exact, and ordinary BufferData >16 MiB still returns
-7. Strict fixture's padded 2×2 color output is identical to frozen
RED (0/4, error 0), intentionally not repaired in this narrow cap
change. Independent 4K-bound exit 0 includes true final fence/present.
The original `green-godot-es3` actual wire (shader queries, UBO,
high pointer reflection, sync) also exits 0; exact pixel
`64,128,191,255`. No new validation or wire timeout was observed
in these runs.

Memory/latency data from `monitor.py` and `*.rss.csv`, sampling
the invocation's process tree every ~0.5 seconds; aggregate RSS sums
per-process RSS, may double-count shared memory, and may miss the
instantaneous peak. The measured call duration is through the raw
PG command return, **not physical GPU completion or per-frame FPS**;
subsequent real FBO readback and fence/present verify results.

| Trial | Sampled peak aggregate RSS (MiB) | Minimum host available (MiB) |
|---|---:|---:|
| frozen red4-large-texture | 1361.7 | 39657.8 |
| frozen red4-large-texture-4k | 1416.2 | 39473.1 |
| green-large-texture | 1509.7 | 39509.5 |
| green-large-texture-4k | 1883.5 | 38746.8 |
| green-large-texture-4k-bound | 1888.5 | 38580.0 |

The reference legacy hardware-display path uses the default 1536 MiB
guest quota. The 4K transient process-tree sampled crest is
~472 MiB above the frozen rejected 4K run, not a measurement of
one particular allocation or a unique resident footprint. With
ample real host available memory the bounded direct path works
without reaching the existing 10 s request deadline. No claim for
the experimental 1024 MiB configuration (legacy test entry point
uses the default profile), low-memory phone/browser, pressure-driven
allocator failure, 128 MiB formats, or general padded pixel-store
semantics. Those are explicit remaining limits, not grounds for
expanding this change into a staging architecture rewrite.

## Normal 960×540 HOME — restored actual stock wallpaper

`green-home/` uses the fresh **non-instrumented** candidate runtime,
same frozen stock-derived base image and the unchanged SPD signed APK.
No camera/gallery restoration or vendor/launcher configuration change.
Run exit 0 at T+383.198. Boot-ready T+156.678. The first pre-install
capture at T+178.132 was still flat lavender during launcher startup
despite resumed Activity; retained and not counted as successful
HOME. By T+214.388 on the same fresh boot after ordinary APK install
RC0, actual HOME shows the same blue/purple textured stock wallpaper
as the historical Native control (different geometry/crop), search
widget and navigation. No host background or synthetic pixels.

| Normal canvas PNG | T+ s | SHA-256 |
|---|---:|---|
| fresh_home.png (startup, not stable) | 178.132 | `44c78ad733b35ab569f6e8c040d39bd7927d6e1ff28bbf037b56147bc4f4987d` |
| installed_home.png (stable real HOME) | 214.388 | `cb15cb58606f71bd1fab54904d89670a1892d72123b3815c38c9c06240696a59` |
| action-1095453177978750.png (actual drawer) | after 220.742 swipe | `33b4692fb74d16d73142afb4e4d79f4c5ce4083b60b9b61f5b8c770ce8b9326b` |
| cold_app.png (SPD intro, normal Taskbar tutorial) | 301.586 | `8eafda9ab264f4bcfa5b6e75571da66d366197c496db3c1dffeb46269b553846` |
| returned_home.png | 319.968 | `8928b805b8e6648ec89b75455051ded62ad69f0e96193149b1351ba1df606149` |
| action-1095564808158083.png (actual returned HOME drawer) | after 332.370 swipe | `209b437128fb9ad90e93e906959cd1db78e7a92bfba31e7950a36e10591262b1` |
| hot_app.png (clear actual intro) | 364.810 | `a93367b52c3c00a2e438bd9b2e27d1fd9ac7702cf767fb6c287fff95e69e470f` |
| final_home.png | 377.009 | `b4fa6db9004961f918378d110a490cac9ce52d557b2d4171989addf2fbc74cda` |

Independent RGB decode of the *same fixed rectangle*
`[96,108,864,459)`: all three stable/returned/final HOME images
have **0/269,568 exactly black pixels**, 986 distinct RGB colors,
and identical crop-bytes SHA-256
`ba9744dff27e872336212fdc232999933bda0d4d052095b7fd7fd8d6aca4c278`.
This compares real textures across both HOME returns rather than
requiring identical full PNG (clock changes). The actual stock
workspace remains sparse by image design; the real drawer shows
colored Contacts, Files, Search, Settings and installed SPD icons.

Interaction chronology (all icon and drawer actions actual Browser
canvas mouse/touch, no `am start` or guest tap fallback):
- Swipe (480,455)→(480,120) T+220.742. First click (634,128)
  T+232.901 unexpectedly opens the real icon context menu;
  retained screenshot. Tap blank drawer T+257.132 to dismiss,
  then real icon again T+269.306. Guest START category LAUNCHER
  from launcher UID10046 at T+269.631, process start PID1403 at
  T+270.786, top-resumed SPD ActivityRecord `28c383b` T+275.024.
  Cold screenshot shows actual rendered intro with ordinary tutorial.
- Normal guest `input keyevent KEYCODE_HOME` returns T+309.026
  (same HOME mechanism as P03). Quickstep top-resumed T+311.323;
  a late tutorial-DONE attempted tap arrives just after HOME,
  no app restart is attributed to it. Real stable returned HOME
  pictured T+319.968.
- Real swipe and reselect visible SPD icon T+332.370 / 344.526;
  guest START category LAUNCHER T+345.089 from UID10046,
  same SPD ActivityRecord `28c383b` resumed T+350.467.
  HOT screenshot T+364.810 shows readable actual intro without
  modal. One observed SPD process start; `pidof` fields were blank,
  so PID continuity is not independently proven. Real second stock
  HOME command and final screenshot T+377.009 show the same
  wallpaper. This is launcher open/return and hot scene visual
  acceptance, not a complete gameplay-duration protocol.
- Historical SurfaceFlinger `captureScreenCommon: Buffer failed
  to allocate: 5` still occurs at T+273.676, 312.389, 373.594
  while actual wallpaper is now present. This independently
  excludes the capture error as the black wallpaper cause.
  Startup provision pause timeout remains; no matching observed
  ANR/fatal exception or Dawn validation failure in this run.

Taken together, (1) actual empty wallpaper producer and missing
large payload, (2) direct raw frozen cap RED / candidate exact
GREEN with identical ANGLE/image, and (3) restored real normal
wallpaper across actual launcher→SPD→HOME/HOT returns establish
the general CPU 2D marshalling cap as the black wallpaper cause.
The intentional sparse workspace, separate padded unpack defect
and unsupported guest capture remain distinct.

## P03 strict unchanged lifecycle gate

Original `run-android-frame-lifecycle-browser.py` and the original
Round8 independent checker, run once serially against the candidate:
`p03/` exit 0, `p03-audit.exit` 0,
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS` and
`PASS_EVIDENCE_GATES`, zero audit errors. Round8/9 historical first
22-pixel inset/barcode failures remain preserved; this candidate's
first attempt passed without changing the runner or retrying.
Real canvas touch DOWN/UP delivered (no guest-control fallback),
60+1+60 consecutive strictly monotonic counts, HOME pause/stop,
hot reentry, exact 3/3 center and barcodes, independently viewed.

| Original P03 checkpoint PNG | SHA-256 |
|---|---|
| phase1 | `0cfb81ac402cd4381e9c7782357dfcfcc4bd56a62222fdd1f73c4e7e79da5fe7` |
| touch | `408bc8c57db85e0c9768f5d93119c89cde9dd76289d18106762397a42b5ce93c` |
| background | `91f8f2ebc568e623c8cc576bd3387cf4a81ebb5bd15574482e491d0da0e882ab` |
| phase3 | `50fd2c04cbdeac810d8583c13e67d8dbb27a523a5b24ba1c8ff1da7797f3b690` |

The actual independent fresh P03 HOME capture shows the same restored
wallpaper. Fixed crop (same as previous): zero exactly black pixels,
986 distinct RGB colors, crop SHA-256
`ba9744dff27e872336212fdc232999933bda0d4d052095b7fd7fd8d6aca4c278`,
identical to all three stable normal HOME captures, independent app
and fresh guest. Display submits/completions 464/464 are whole
display queue observations, not physical app FPS. No matching new
ANR/fatal/validation signature observed in the bounded log.

## Host and focused WebGPU regression gates

Fresh source-tree regression command `run-regressions.sh`: all
individual exit files 0 (do not infer success just from wrapper
exit). Six .NET test projects: 6,098 pass / one existing skip,
no failures; `browser-es3-net` 25 checks, including all six new
byte-span arithmetic boundaries. Python 228/228 across GLES,
Android, Android games, LTP, Vulkan, graphics bridge and scripts
(the previous preinitialized stdlib platform cache is used for
LTP), Node frontend 9/9 and actual touch queue contract, Swift
device-contract check all pass. Fresh Native host library build
occurred as part of .NET test dependencies; no independent Native
Android guest or standalone CPU CTest result is inferred.

Eleven serial standalone Chrome suites on unchanged ANGLE 0040
and the candidate publish where applicable: NPOT 2/2, eight mip
cases, Godot ES3 27/27, triangle fan 4/4, framebuffer facing 3/3,
Godot WGSL 11/11, legacy luminance 2/2, sampler array, vertex
attributes, inspector smoke, and STK focused five cases. Each
exit 0 in `probes-final/`; wrapper exit 0. These are focused
tests, not standalone proof of Android app gameplay.

## Limited actual Android game regression on candidate

All trials use frozen APKs and the same candidate publish, serially.
In addition to normal SPD launcher/HOME/HOT and strict P03 above:

- Godot Squash normal original runner `godot/`, unchanged
  `squash-gles.apk` SHA-256
  `fa00fa5e04c50503ef5003c8e1cbd39ebbb50bc1416d600ffdc9bc3832fb84f8`,
  exit 0. Independently reviewed white active arena with orange
  pillars/player, gray game-over with readable retry text, and
  actual focused guest Enter (RC0 T+251.842) returning to active
  arena. PNGs: `early-08.png` T+219.340
  `c5584166caf9375346e2e21d5bcab9e26c5a18ff64be9f27d1d46490f2e897b3`;
  `early-10.png` T+223.640
  `89e5f05bcda17e441a4f33aeeb6a6cebd6e3a80ebc5695e3d178cf77feecc7df`;
  `early-24.png` T+253.590
  `c54f379dd1ef75333cc018bd6a83f6cf7c771b441918cbcacbe861187ef8538f`.
- Luanti `luanti/`, APK SHA-256
  `c421f0afa5ff25c0473c5df764ec1b38dc76090de58e4a490c633eaa6c1dfdc1`,
  strict original scene runner **exit 1 / BLOCKED_AT_LAUNCH**.
  Actual boot/install/start RC0 and 47 scene-ready heartbeats;
  first mandatory atomic activity snapshot did not establish app
  draw, second has visible/reportedDrawn but its focus line is
  truncated to `net.minetest.m` at T+232.790. Original admission
  predicate cannot authorize an operator interaction; no relaxation,
  no fabricated approval. At the natural bounded deadline the
  actual 960×540 `end-admission.png`
  (`cde4dc6901e329055e20762224020359dd26e30ca2c5f47de42c4909fc416ef6`)
  is independently reviewed: complete logo, Start Game/Join Game/
  Content/About, readable text, install-game button and gear,
  no bundled game. This is positive visual menu evidence, **not**
  full Luanti interaction/regression PASS; gear was not tapped.
- STK `stk-short/`, original APK SHA-256
  `e1f2f49152abfb8f3ed0ced47981e84096758bff9758563aa3b917111a2a3cbd`,
  original short admission runner exit 0 / CAPTURES_PENDING_QA,
  focused/resumed/drawn gate true. Actual reviewed
  `end-admission.png`
  (`d29784141b0135d9f4ddf78c788b7b62e90d56f1c901f01d52d4692b33c17f54`)
  has clear original control-choice panel, steering wheel,
  readable Apply and background menu. This is admission visual
  evidence only. No Apply/race-driving/pause-resume or 90-second
  performance protocol was rerun; the five standalone STK
  graphics cases passed on unchanged ANGLE.

No matching new ANR/fatal/validation signature in the bounded
three game logs; no claim of full gameplay, physical present FPS or
long-running resource stability. The strict Luanti failure is
retained, not hidden behind the visual screenshot.

## Disposition

Black stock HOME wallpaper on the tested Browser 960×540 path:
**fixed and normal visual/interaction acceptance passed**.
The causal fix is the bounded CPU 2D upload transport, not
the stock launcher, AOSP configuration, capture API, ANGLE shader
compiler or Core scheduler. Tight RGBA8 4096² image/subimage is
supported at the measured reference configuration, and the
64 MiB inclusive boundary is tested independently. Intentional
trimmed-app workspace remains sparse; actual drawer and app
icon interaction are correct. The pre-existing ES3 padded
unpack pixel failure, software gralloc/guest screencap,
experimental low-memory guest/profile compatibility, and the
cross-worker copy/staging cost are tracked independent residuals.
No claim of new Native Android runtime acceptance or full-game suite
certification. Original evidence, images and APKs are unchanged.
All feature-test Chrome/guest/compilation processes ended before
the exclusive slot was explicitly returned to coordination.

Final `final-input-sha.log` rehashes every original Browser layer,
image.json, five original APKs and all three 0040 module files,
all equal their fixed input digests; candidate reused and rehashed
1.5m AArch64 archive `libfibercpu.a` SHA-256
`61556427ca986f4ba091e203b9a7212106deac1bf59295d17753ce210cb6cbca`.
Final staged diff and 27 guest-facing evidence file/chunk streams:
`CLEAN_NO_HOST_INFO`. `git diff --cached --check` passes; only
two scoped production source files, three test source/runner files
and this report are committed. No binary/PNG/APK/image or generated
runtime artifact enters git.
