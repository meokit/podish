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

Install the SDK pinned in `global.json`, Node.js 24, CMake, Ninja, and Python 3. The .NET workload
supplies the matching Emscripten compiler used to build and link `libfibercpu`.
Use the exact preview SDK version in `global.json` and its matching workload
packs (the preview NuGet source is configured in `NuGet.Config`). Publish into a
fresh output directory when changing SDK versions or R2R settings. The default
publish is R2R; pass `-p:PublishReadyToRun=false` for interpreter comparison.

```sh
dotnet workload install wasm-tools --skip-manifest-update
dotnet publish Podish.Browser -c Release
python3 scripts/serve_browserwasm.py
```

Open `http://127.0.0.1:8081/?import=1` to upload a rootfs archive. To serve the
default streamed rootfs, use `build-rootfs.sh` to prepare `image.json`,
`indexes/`, and `blobs/` under `frontend/public/rootfs/` before publishing.

## Android device library preview

Visit `?devices=android` to create and save a local Android 13 ARM64
profile, select a prepared same-origin `image.json`, adjust the guest
budget/display, and explicitly start a software-rendered session. Temporary
guest storage remains the default, sharing the guest memory budget. For large
APKs, enter a unique persistent data volume ID to use a read-only prepared
image, boot tmpfs and independent OPFS SilkFS /data. The default persistent
quota is 4 GiB (logical file lengths, independent of the RAM budget); profiles
can specify a different byte limit. Explicit zero retains unlimited mode,
in which available space is unknown to the guest. The quota does not reserve
browser disk capacity. Reopening that ID after a session stops reuses
its data; deleting a profile does not delete the volume. Profiles can be
exported as JSON for the native CLI (which requires an explicit host store).
The legacy `?android=...` and Linux console/import routes remain.
APK installation, pause and production hardware rendering are not exposed
in this preview. The external storage preference is a boot property honored
only by a compatible rebuilt vold; see [storage Phase C](../docs/silkfs-unification-phase-c.md). The guest's first
Wayland frame is not proof that Android has finished booting.

See the [product design](../docs/android-emulator-product.md) and
[smoke tests and known limitations](../docs/android-device-ui-verification.md).

## Boot an Android 13 image

Use the [Android 13 arm64 image](../android/README.md) with `hwcomposer.podish.so`
at `/vendor/lib64/hw/hwcomposer.podish.so`. The [HWC build instructions](../android/README.md#present-android-in-the-cli-window)
produce this library. Add it to the rootfs before importing the tar with
`Podish.Cli import rootfs.tar localhost/podish-android13:browser`.

For a smaller ReDroid 13 image for standalone games, run
`python3 android/trim-browser-rootfs.py rootfs.tar rootfs-browser-lite.tar`
from the Podish checkout and import the resulting tar. The profile enables
Android's low-RAM setting, reduces the ART heap limits, and removes WebView,
camera, Bluetooth and printing support along with bundled apps such as the
browser and gallery. Use the full image for apps that require those features.

```sh
dotnet publish Podish.Browser -c Release -p:FiberGuestI386=false -p:FibercpuBakingPreset=1.5m -p:WasmBlockJit=ON -o /tmp/podish-browser
ln -s "$PWD/.fiberpod/oci/images/localhost_podish-android13_browser" /tmp/podish-browser/wwwroot/android
python3 scripts/serve_browserwasm.py --dir /tmp/podish-browser/wwwroot
```

Open `http://127.0.0.1:8081/?android=/android/image.json`. The page streams the
image, starts `/init` with Binder enabled, and shows boot output below the default 960 × 540
display (540 × 960 in a portrait device profile). Android uses its guest software renderer and sends frames through the
Wayland HWC bridge over `wl_shm`. Browser pointer and touch input are pending.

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
Each Android address space has an 8 MiB decoded block cache budget.
The AArch64 Wasm build excludes the native direct-index TLB. The Wasm JIT
uses the tagged software TLB that the interpreter already maintains, saving
an additional 8 MiB allocation for each guest thread.

## Run in Node.js

Run a noninteractive i386 guest command from an uncompressed rootfs tar. The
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

The implementation is page-side HTTP RPC plumbing and is independent of the
guest filesystem mount layout. It does not cache mutable guest user data.
A VFS/provider-level working-set prefetch manifest, contiguous multi-block
range coalescing, pinning across active images, cache management UI and
service-worker/app-shell offline support are future work.
