# Podish on CoreCLR WebAssembly

`Podish.Browser` targets `net12.0` and uses the CoreCLR `browser-wasm` runtime with CoreCLR ReadyToRun (R2R) enabled for publish. The
.NET SDK links the Emscripten build of `libfibercpu` into the Wasm runtime and
produces the fingerprinted and compressed assets used by the browser frontend.
On Emscripten, the i386 engine enables the hand-written single-block WebAssembly
JIT (`FIBERCPU_ENABLE_WASM_JIT=ON`, with native Wasm FP/SIMD128 SSE/SSE2 lowering
and threaded interpreter fallback), disables i386 static baking by default
(`FIBERCPU_I386_STATIC_SPECIALIZATION=AUTO`), and omits offline handler reflection
symbol tables (`FIBERCPU_ENABLE_HANDLER_REFLECTION=OFF`). Set
`-p:FibercpuBakingPreset=1.5m` when publishing to shrink AArch64 baked tables.

## Build and serve

The shared Browser build supports both i386 Linux and AArch64 Android by
default, with 1.5m baked tables, Wasm block JIT,
composite R2R WebCIL, and the shared synchronous GLES transport. A stock
`wasm-tools` workload is not compatible. On macOS arm64 install Python 3.12+,
Node.js 22.21.1, CMake, Ninja and Git, then run from the repository root:

```sh
export TOOLCHAIN="$HOME/.cache/podish/browser-shared"
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" bootstrap
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" publish --out artifacts/browser
python3 scripts/serve_browserwasm.py
```

Choose a new output directory on subsequent publishes. Bootstrap verifies the
public input hashes and builds the patched runtime, Crossgen2 and WebCIL tools;
publish verifies the toolchain and all 38 shared-memory Wasm modules in the default build before
exposing the output. See [toolchain lock and CI](../docs/browser-shared-toolchain.md).

AArch64 and dual builds include [guest SMP](../docs/browser-smp.md) by default.
Android starts with two vCPUs and Linux with one. Set `?vcpus=2`, `?vcpus=3` or `?vcpus=4`
to start one additional pthread Worker per extra vCPU. Use `publish --no-smp`
for a single-core build and omit `--smp` when auditing that build.

For GLES/WebGPU, build the **independent** ANGLE module with the existing pinned
source pipeline, not the CoreCLR Emscripten SDK:

```sh
python3 Podish.Browser/scripts/angle_module.py \
  --build-root "$HOME/.cache/podish/angle-source" --out artifacts/angle-webgpu
mkdir artifacts/browser/wwwroot/angle-webgpu
cp artifacts/angle-webgpu/{angle-webgpu.mjs,angle-webgpu.wasm,gles-commands.mjs,probe.html} artifacts/browser/wwwroot/angle-webgpu/
python3 Podish.Browser/scripts/audit_shared_browser.py --smp artifacts/browser/wwwroot \
  --angle-dir artifacts/browser/wwwroot/angle-webgpu --out artifacts/browser/browser-abi-manifest.json
```

Open `http://127.0.0.1:8081/?import=1` to upload a rootfs archive. To serve the
default streamed rootfs, use `build-rootfs.sh` to prepare `image.json`,
`indexes/`, and `blobs/` under `frontend/public/rootfs/` before publishing.

## Android emulator

Visit `?devices=android` (or the dedicated Andish site). The welcome page
only asks for the screen orientation and guest memory budget. Start Android
saves the preferences locally and opens the guest display; new narrow portrait
viewports default to a portrait guest. The display scales to the viewport
without changing guest resolution. A safe-area-aware HTML bar provides Back,
Home, Recent apps and emulator Settings. These navigation actions send
Android evdev key taps, not simulated taps on guest pixels. The Browser
product asks Android to hide its own navigation bar to avoid duplicate
controls. Advanced settings can restore the guest bar.

The Andish release prefers ANGLE/WebGPU and falls back to the Wayland
software display when WebGPU fails to initialize. Use `angleWebGpu=0` to
select software.

Settings can stop/cancel the session, apply display/memory changes on a clean
restart, show bounded diagnostics or reset local Android data. Other device
preferences, including the prepared same-origin `image.json` path, are under
Advanced settings on the welcome page. Fresh installations use a persistent
OPFS SilkFS `/data` volume (4 GiB logical quota); the old first saved device
profile, including its volume ID, is reused if present. Other old profiles
and volumes remain untouched. An empty volume ID opts into temporary storage.

Reset asks for confirmation, stops a running guest, then erases only the
selected volume while holding its exclusive lease; another open tab cannot
reset a running volume. The prepared image, image cache and emulator settings
remain intact. The legacy `?android=...` and Linux console/import routes remain.
The first Wayland frame is not proof that Android has finished booting.

See [product design](../docs/android-emulator-product.md) and
[smoke tests and known limitations](../docs/android-device-ui-verification.md).

## Boot an Android 13 image

Use the [Android 13 arm64 image](../android/README.md) with `hwcomposer.podish.so`
at `/vendor/lib64/hw/hwcomposer.podish.so`. The [HWC build instructions](../android/README.md#present-android-in-the-cli-window)
produce this library. Add it to the rootfs before importing the tar with
`Podish.Cli --root .fiberpod import rootfs.tar localhost/podish-android13:browser`.

For a smaller ReDroid 13 image for standalone games, run
`python3 android/trim-browser-rootfs.py rootfs.tar rootfs-browser-lite.tar`
from the Podish checkout and import the resulting tar. The profile enables
Android's low-RAM setting, reduces the ART heap limits, and removes WebView,
camera, Bluetooth and printing support along with bundled apps such as the
browser and gallery. Use the full image for apps that require those features.

```sh
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" publish --guest-arch aarch64 --out /tmp/podish-browser
ln -s "$PWD/.fiberpod/oci/images/localhost_podish-android13_browser" /tmp/podish-browser/wwwroot/android
python3 scripts/serve_browserwasm.py --dir /tmp/podish-browser/wwwroot
```

The Browser Worker drives the guest scheduler through synchronous RunSlice
calls with an 8 ms scheduling budget. Android uses grouped AArch64 JIT with
same-module direct calls and a separate compiler Worker. The independent
ANGLE WebGPU module uses JSPI for its graphics calls.

For the WebGPU guest display, build the Android EGL and gralloc libraries
with the Android API 33 NDK and the Mesa 26.2.7 headers, then publish with
the HAL bundle. Stage the independent ANGLE module as above.

```sh
bash android/build-webgpu-guest.sh "$ndk" "$mesa_source" artifacts/webgpu-hal
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" \
  publish --guest-arch aarch64 --webgpu-hal-dir artifacts/webgpu-hal --out artifacts/browser-webgpu
```

WebGPU startup bind-mounts the bundled libraries read-only under
`/vendor/lib64` before Android init. Use the same prepared Android image with
the existing HWC and WebGPU boot selection script. The bundled WebGPU path
is selected by default on a capable browser. Use `angleWebGpu=1` to require
WebGPU explicitly, including with images that supply their own HALs.

Open `http://127.0.0.1:8081/?android=/android/image.json`. The page streams the
image, starts `/init` with Binder enabled, and shows boot output below the default 960 × 540
display (540 × 960 in a portrait device profile). In software mode, Android
sends frames through the Wayland HWC bridge over `wl_shm`.

The trimmed ReDroid 13 OCI image with the Android compatibility overlays reached
a visible Launcher3 desktop in headless Chromium using guest ANGLE and
SwiftShader at the earlier 540 × 320 fixture resolution. On this cold boot, Android reported
`sys.boot_completed=1` several minutes before Launcher3 drew the desktop.
The first-run provisioning activity ran during that interval, and
SurfaceFlinger logged EGL fence timeouts before the desktop appeared.

Android 13 uses ordinary eager Zygote preload, including AndroidKeyStore provider
registration before any forks. Older stock-derived Browser images with the
`--enable-lazy-preload` init overlay should be migrated using
[`android/prepare-browser-zygote-image.py`](../android/prepare-browser-zygote-image.py);
see [image preparation](../android/README.md).
The Wasm heap can grow to 4 GiB. Android's 1.5 GiB page budget includes the
streamed root filesystem cache. Reclaim can discard clean file pages once they
are unmapped and unpinned. Subsequent accesses reload them from the HTTP range
cache or the source tar. Reclaim makes space reusable inside the Wasm heap.
Browser Android uses a 64 MiB decoded block budget per address space and a 384 MiB global budget.
The AArch64 Wasm build excludes the native direct-index TLB. The Wasm JIT
uses the tagged software TLB that the interpreter already maintains, saving
an additional 8 MiB allocation for each guest thread.

## Run in Node.js

The historical i386 benchmark requires an i386-capable archived publish (not the
Android-only AArch64 build). Run a noninteractive i386 guest command from an uncompressed rootfs tar. The
runner uses the same published Wasm bundle as the browser, writes guest output
to Node's standard streams, and returns the guest exit status. Guest stdin is
closed and the native host JIT is disabled.

```sh
node Podish.Browser/node.mjs rootfs.tar /opt/bench/coremark 0 0 0x66 100000 7 1 2000
```

Set `PODISH_WASM_APP_DIR` to the published `wwwroot` directory when using a
custom publish location. It must contain `_framework/dotnet.js`.

See the [CoreMark benchmark results](../benchmark/coreclr-wasm-v8.md).

## Optional verified persistent TAR cache

Create the cache sidecar **after** preparing the image and indexes (the default
`build-rootfs.sh` also does this):

```sh
python3 Podish.Browser/scripts/build_image_cache_manifest.py /path/to/store/image.json
```

Serve the generated `image-cache.json` adjacent to `image.json` together with
the existing local store-relative indexes and TAR files. The generator hashes
the **actual served uncompressed TAR**, not the OCI registry descriptor (which
can refer to compressed bytes), and emits 1 MiB block hashes plus exact lengths
and image/index hashes. A trusted same-origin server must serve this sidecar;
it is an integrity manifest, not a signature or a way to trust arbitrary
images. Publish content before updating metadata and sidecar; use immutable
versioned store paths if replacing substantial contents concurrently.

By default (`?imageCache=on`), a prepared store with this sidecar caches
verified aligned blocks, metadata and indexes in OPFS across guest sessions
and page reloads. Missing sidecars preserve the legacy HTTP range path.
The browser still revalidates the sidecar when selecting an image; this is
**not** an offline app shell or an offline-start contract.

The current page-side default adds a 128 MiB session-local LRU of previously
verified bytes, and bounded overlapping reads of layer indexes and explicit
multi-block ranges. It does not guess a global startup workload. Use
`?imageIo=baseline` to compare the previous serial cache path, or
`?imageCacheRamMiB=8` for a smaller tier (0–1024 MiB).

- `?imageCache=preload` requests bounded parallel complete download of all
  referenced TAR blocks and index/metadata objects before guest creation.
  Progress and verified totals are logged to browser console. Completed
  blocks are reusable after cancellation or failure. The mode fails if
  the image cannot fit or OPFS is unavailable. Verification is point-in-time;
  it does not pin the cache against other tabs/browser eviction.
- `?imageCacheMiB=2048` controls the cache payload budget (1–16384 MiB;
  default 2048 MiB). Unneeded oldest-written entries are evicted first; actual
  OPFS quota exhaustion can cause additional eviction. This is **not** guest
  `/data` quota. No writable device storage is in this cache directory.
- `?imageCache=off` retains the original direct HTTP behavior.

Reads use fixed-size content-keyed chunks, in-flight deduplication per client,
and verify cached as well as downloaded bytes. Genuine range responses must
match the exact expected `Content-Range`, size and SHA-256. A server ignoring
Range for a multi-block blob fails rather than repeatedly consuming its whole
body. Caching uses asynchronous OPFS file publication, Web Locks for
cross-tab mutation and best-effort storage; cache objects can disappear at
any time. If storage is unavailable or a demand write fails, the guest can
still consume verified network blocks. OPFS budget scans and SHA verification
cost time; no optimal throughput or boot-time gain is claimed yet.

### Optional workload profiles and compressed transport

Capture a first-use block trace with `?imageCacheTrace=1`, using the
storage benchmark harness to save the cache stats. Install a named,
hash-bound profile into a **copy** of the sidecar:

```sh
python3 Podish.Browser/scripts/add_image_prefetch_profile.py \
  /path/to/store/image-cache.json /path/to/results.json gcc-full
```

Select `?imageCacheProfile=gcc-full` only for a matching workload.
The scheduler follows its first-use order with an eight-block rolling horizon
and at most three speculative operations; it does not fetch the full image.
Profiles can amplify traffic on unrelated programs, so selection is opt-in.

For a bandwidth-limited link, build immutable independently compressed
blocks (the original TAR and index are kept):

```sh
python3 Podish.Browser/scripts/build_image_cache_manifest.py \
  /path/to/store/image.json --gzip-pack
```

Alternatively set `PODISH_ROOTFS_GZIP_PACK=1` when running
`build-rootfs.sh` to generate the optional pack alongside a new rootfs.

This creates `packs/<sha256>.gzpack` objects and a matching sidecar.
Serve the pack as opaque bytes with exact Range responses and no HTTP
`Content-Encoding`; publish it before the sidecar. The cache verifies the
decompressed raw bytes and stores them under the original block hashes.
Raw fallback is retained; `?imageCacheCompression=off` explicitly disables
pack transport. Regenerating the sidecar removes its optional profiles, so
install profiles after generating packs.

The implementation is page-side HTTP RPC plumbing, independent of the
guest filesystem mount layout, and never caches mutable guest user data.
Contiguous multi-block range coalescing, pinning across active images, cache
management UI and service-worker/app-shell offline support remain future work.
See the [I/O experiments and tradeoffs](../docs/browser-image-io-optimization.md)
for actual guest measurements, limitations, and reproduction.
