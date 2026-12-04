# Host ANGLE over WebGPU experiment

The native build pins ANGLE `3a08fe158c95b95504fc913b3f499951adf1f92a`, Dawn `0fcc604ef839dc3681bc7e6d49c97856b739d99b`, and depot_tools `6b4124cfaa6b07ec7c2669ea7280ff554468aec8`. ANGLE's pinned `DEPS` supplies the remaining source and toolchain revisions. The private patch supplies a default platform for builds with WebGPU as their only ANGLE backend. Keep the external sources and libraries in `build_root` outside the Podish checkout. [ANGLE WebGPU backend](https://chromium.googlesource.com/angle/angle/+/main/doc/WebGLOnWebGPU.md) · [Dawn revision](https://dawn.googlesource.com/dawn/+/0fcc604ef839dc3681bc7e6d49c97856b739d99b)

```sh
bash android/build-angle-webgpu.sh "$build_root"
```

The script builds `libEGL` and `libGLESv2`, then runs a GLES2 shader and triangle in a 16 × 16 offscreen framebuffer. The macOS arm64 build uses Dawn's Metal backend with SwiftShader disabled. It reported `GL_RENDERER=ANGLE (WebGPU, WebGPU, )`, read back red at the center and blue at the corner, and reported zero GL errors. ANGLE's current WebGPU EGL config reports a maximum pbuffer width of zero, so the probe uses a surfaceless context with a texture-backed framebuffer.

## Build standalone browser ANGLE

On a build host with Python, Git, CMake, and Ninja, build the browser module and standalone probe page.

```sh
bash android/build-angle-webgpu-wasm.sh "$build_root" "$build_root/browser-angle"
python3 scripts/serve_browserwasm.py --dir "$build_root/browser-angle" --port 8081
```

Open `http://127.0.0.1:8081/probe.html` in a browser with WebGPU and Wasm JSPI. The module includes pinned ANGLE and uses Dawn's Emdawnwebgpu bindings built with Emscripten `5.0.6`. The Emscripten build reuses GN's offscreen ANGLE source graph and generated headers. The browser patch routes ANGLE's WebGPU backend to Emdawnwebgpu and excludes native handle imports. JSPI suspends the ANGLE call for adapter creation, device creation, and readback. Chrome 158 reported the Apple `metal-3` adapter and `ANGLE (WebGPU, WebGPU, )`, returned the expected red and blue pixels, and exited with status zero. [Dawn Emscripten bindings](https://dawn.googlesource.com/dawn/+/0fcc604ef839dc3681bc7e6d49c97856b739d99b/src/emdawnwebgpu/README.md)

## Browser Android ioctl

Add `angleWebGpuProbe=1` to the browser Android boot URL to expose `/dev/podish-angle-webgpu` to guest root. The probe ioctl is `_IOWR('P', 0x48, struct draw_triangle)`. Its six little-endian 32-bit words carry the ABI version (`1`), a reserved word (`0`), foreground RGBA, background RGBA, center RGBA output, and corner RGBA output. The low byte of each color is red. The worker uses its own WebGL context, requires the renderer string to identify ANGLE WebGPU, and returns `EOPNOTSUPP` when that backend cannot be verified. This ioctl submits a fixed triangle for testing the host path.

To run the ARM64 guest probe with the Android API 33 NDK and a published browser build, package it as `/init` and import it into an OCI store. Copy the image directory from `.fiberpod/oci/images` into the browser server's document root.

```sh
mkdir -p "$build_root/probe-rootfs"
"$ndk_clang" -static -O2 tests/android/angle-webgpu-ioctl-probe.c -o "$build_root/probe-rootfs/init"
tar -C "$build_root/probe-rootfs" --format ustar -cf "$build_root/probe-rootfs.tar" init
dotnet "$podish_cli" import "$build_root/probe-rootfs.tar" localhost/angle-webgpu-probe:dev
cp -R .fiberpod/oci/images/localhost_angle-webgpu-probe_dev "$wwwroot/angle-probe"
python3 scripts/serve_browserwasm.py --dir "$wwwroot" --port 8081
```

Open `http://127.0.0.1:8081/?android=/angle-probe/image.json&angleWebGpuProbe=1`. The guest verifies `ENOTTY`, `EFAULT`, and `EINVAL` before submitting the triangle. In Chrome `158.0.8127.108` on macOS, the regular WebGL renderer reported ANGLE Metal and the guest received `EOPNOTSUPP`. Opening the same image without `angleWebGpuProbe=1` returned `ENOENT` when the guest tried to open the device.

The experimental Chromium `WebGLOnWebGPU` path timed out in Chrome 158, whose implementation lacks the runtime renderer query used for verification. The standalone browser module uses WebGPU through Emdawnwebgpu. Android EGL/GLES dispatch and HWC presentation remain open. [Chromium 158 WebGPU WebGL implementation](https://chromium.googlesource.com/chromium/src/+/refs/tags/158.0.8127.108/third_party/blink/renderer/modules/webgl/webgl_rendering_context_webgpu_base.cc)
