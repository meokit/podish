# Android public graphics checkpoint probe

This client uses Android's `libEGL.so` and `libvulkan.so` loaders on the
Podish Host GL and direct Vulkan profiles. It creates a GLES pbuffer/context
and Vulkan device/queue, requests a checkpoint, checks old resources for
`EGL_CONTEXT_LOST` and `VK_ERROR_DEVICE_LOST` in the restored host, destroys
them, and opens fresh resources. `--baseline` checks only initial creation.
The test does not claim that SurfaceFlinger or applications recover from loss.

Use a source-built native-0005 image with the host GLES adapter, generated
thunks, `gralloc.podish.so`, `hwcomposer.podish.so`, and the direct Vulkan HAL.
Provide a Host Zink build, KosmicKrisp driver and Podish Vulkan compositor.
The harness adds a disposable init service and never changes the input image.
The restored process must be started by a separate CLI invocation, which the
harness does automatically.

```sh
source scripts/podish-env.sh
ndk="$PODISH_TOOLCHAIN/android-ndk-r27c"
"$ndk/toolchains/llvm/prebuilt/darwin-x86_64/bin/aarch64-linux-android33-clang" \
  -O2 -Wall -Wextra -Werror tests/android/graphics-checkpoint-probe/probe.c \
  -lEGL -lGLESv2 -lvulkan -o artifacts/android-graphics-checkpoint-probe
python3 tests/android/graphics-checkpoint-probe/run.py --baseline \
  --image artifacts/android-checkpoint-hardware-fixture/base-image \
  --probe artifacts/android-graphics-checkpoint-probe \
  --output artifacts/android-public-graphics-baseline-new \
  --compositor artifacts/live-checkpoint-vulkan/macosx/PodishCompositor.framework/PodishCompositor \
  --zink artifacts/android-checkpoint-host-zink/macosx/PodishHostZink.framework/PodishHostZink \
  --vulkan artifacts/live-checkpoint-vulkan/macosx/PodishKosmicKrisp.framework/PodishKosmicKrisp \
  -- "$DOTNET_ROOT/dotnet" Podish.Cli/bin/Debug/net12.0/Podish.Cli.dll
```

Remove `--baseline` and select a new output directory to run checkpoint and
restore. The CLI must include AArch64 support and the current checkpoint work.
The native Host Zink and compositor profile requires macOS; guest cross-compiler
host paths vary on Linux.

For the focused one-process test, create a disposable minimal OCI image from
the same stock Android image. This uses the actual Bionic EGL and Vulkan
loaders and the generated Podish HAL, but does not start Android services or a
Wayland compositor. It initializes a private Bionic property area for driver
selection and writes probe markers to stdout.

```sh
source scripts/podish-env.sh
python3 tests/android/graphics-checkpoint-probe/prepare-isolated.py \
  --rootfs artifacts/android-acceptance-fixture/image/blobs/rootfs.tar \
  --out artifacts/android-public-graphics-repro \
  --ndk "$PODISH_TOOLCHAIN/android-ndk-r27c" \
  --vendor artifacts/android-checkpoint-hardware-fixture/vendor/lib64 \
  --readelf /opt/homebrew/opt/llvm/bin/llvm-readelf
python3 tests/android/graphics-checkpoint-probe/run-isolated.py \
  --image artifacts/android-public-graphics-repro/image \
  --output artifacts/android-public-graphics-repro-result \
  --zink artifacts/android-checkpoint-host-zink/macosx/PodishHostZink.framework/PodishHostZink \
  --vulkan artifacts/live-checkpoint-vulkan/macosx/PodishKosmicKrisp.framework/PodishKosmicKrisp \
  -- "$DOTNET_ROOT/dotnet" Podish.Cli/bin/Debug/net12.0/Podish.Cli.dll
```

On macOS arm64, this isolated path passed with `egl=0x300e`,
`device=-4`, and `queue=-4`, followed by successful recreation. This does not
establish Android system or SurfaceFlinger recovery.

The stock Android Vulkan loader also has a separate native-buffer Wayland
presentation test. It renders into a private Vulkan image, releases into a
real gralloc PGR1 buffer, presents it through the Podish compositor, and checks
pixels and physical presentation. This uses the Android private native-buffer
release calls and does not create an Android swapchain.

```sh
python3 tests/vulkan/run-android-vulkan-wayland-checkpoint.py \
  --prepared artifacts/android-public-graphics-repro \
  --out artifacts/android-vulkan-wayland-physical \
  --ndk "$PODISH_TOOLCHAIN/android-ndk-r27c" \
  --mesa artifacts/live-checkpoint-vulkan/_cache/.mesa-26.2.7.WUDWcZ/mesa-26.2.7 \
  --headers artifacts/live-checkpoint-vulkan/_cache/Vulkan-Headers/include \
  --gralloc artifacts/android-public-graphics-minimal/source/vendor/lib64/hw/gralloc.podish.so \
  --vulkan artifacts/live-checkpoint-vulkan/macosx/PodishKosmicKrisp.framework/PodishKosmicKrisp \
  --compositor artifacts/live-checkpoint-vulkan/macosx/PodishCompositor.framework/PodishCompositor \
  -- "$DOTNET_ROOT/dotnet" Podish.Cli/bin/Debug/net12.0/Podish.Cli.dll
```

The cleaned case passed: source PGR1 buffers and the Wayland connection were
closed before capture, while the Vulkan device and instance remained live. The
restored old device returned `VK_ERROR_DEVICE_LOST`, then a fresh device and
PGR1 buffers produced physically presented frames. `--active` also passed with
the final attachment, Wayland connection, and guest-owned explicit release
fence live. The source fence was pending at capture. After restore it
reported `POLLIN` and its status ioctl returned `-EIO`. The old PRIME fd
reported `POLLERR`, a PRIME sync ioctl returned `EIO`, and the old Vulkan
device reported loss. The old attachment was released without another
physical presentation; a fresh device and buffer were then physically presented.
This is not an HWC presentation-fence or Android swapchain test.
