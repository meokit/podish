# Android 13 Binder smoke test

Build Podish with AArch64 guest support and the `--android-binder` launch option. A prepared Android 13 arm64 root filesystem must expose its runtime APEX at `/apex/com.android.runtime`.

```sh
python3 tests/android/boot-smoke.py --rootfs "$rootfs" -- \
    dotnet Podish.Cli/bin/Debug/net12.0/Podish.Cli.dll
```

The runner launches Android's shell, starts Android's `servicemanager`, and checks that Android's `service list` discovers the manager through Binder. It terminates and reaps the manager before exiting. Use `--strace /absolute/path/to/boot.log` to retain the syscall trace.

```text
Found 1 services:
0       manager: []
```

## Use the upstream ReDroid OCI image

Run this from a Bash shell with an available Docker daemon. Export a stopped container to put the pinned ReDroid ARM64 userspace in a scratch directory.

```sh
image=redroid/redroid@sha256:c815ac1b1d5bd0a099b74c3e3e0eeea3b32bed8d7ab1f788c20fb74e35891716
rootfs=$(mktemp -d)
docker pull --platform linux/arm64 "$image"
(
    set -eo pipefail
    container=$(docker create --platform linux/arm64 "$image")
    trap 'docker rm "$container" >/dev/null' EXIT
    docker export "$container" | tar --no-same-owner -xf - -C "$rootfs"
)
cp -a "$rootfs/system/apex/com.android.runtime" "$rootfs/apex/"

cli=Podish.Cli/bin/Debug/net12.0/Podish.Cli.dll
dotnet "$cli" run --rm --rootfs "$rootfs" \
    /apex/com.android.runtime/bin/linkerconfig --target /linkerconfig
python3 tests/android/boot-smoke.py --rootfs "$rootfs" -- dotnet "$cli"
```

The upstream export places the flattened runtime package in `/system/apex`, while its `/system/bin/linker64` symlink points into `/apex`. Staging the runtime package makes the interpreter available. The linker configuration step can report missing APEX metadata and still generate the configuration used by this smoke test. The [image build instructions](../../android/README.md) cover the patched image and its normal init path.

## Software Vorbis decoding

Use the patched Android 13 image and set `cc` to the NDK's `aarch64-linux-android33-clang`. Generate a tone and compile the probe on the host.

```sh
probe_dir=$(mktemp -d)
ffmpeg -f lavfi -i 'sine=frequency=440:sample_rate=48000:duration=1' \
    -ac 2 -c:a vorbis -strict experimental "$probe_dir/tone.ogg"
"$cc" -O2 -Wall -Wextra -Werror tests/android/vorbis-decode-probe.c -lmediandk -o "$probe_dir/vorbis-decode-probe"
```

Add these volumes before the image argument in the Android boot command.

```sh
--volume "$probe_dir/vorbis-decode-probe:/system/bin/vorbis-decode-probe:ro" \
--volume "$probe_dir/tone.ogg:/system/etc/podish-vorbis.ogg:ro"
```

After the guest boots, run `/system/bin/vorbis-decode-probe /system/etc/podish-vorbis.ogg` in its shell. The probe checks that Android can open the software decoder by name and by MIME type, then decodes at least 4096 bytes of PCM containing nonzero samples.

## Independent virtual fences and GPU presentation on macOS

Compile the actual Android libsync probe with the API 33 NDK. It tests
merge, signal rights and pollable readiness using the common
`/dev/podish-gpu` backing/fence device independently of any GPU protocol.

```sh
probe=$(mktemp -d)/virtual-fence-probe
"$cc" -O2 -Wall -Wextra -Werror tests/android/virtual-fence-probe.c -ldl -o "$probe"
PODISH_SHARED_GPU=1 dotnet "$cli" run --rm --rootfs "$rootfs" \
    --volume "$probe:/system/bin/virtual-fence-probe:ro" /system/bin/virtual-fence-probe
```

Actual pending Wayland acquire and GPU consumer retirement are exercised
by the stock Vulkan native-color presentation fixture documented in
[Direct Vulkan WSI](../../docs/direct-vulkan-android-wsi.md). A raw
unpublished allocation is not a valid GPU frame.

## Real Android game admission

See [the game admission runner](games/README.md) for pinned official APK
sources, Native ANGLE / Browser ANGLE full-framework admission, isolated
run artifacts, deferred screenshot QA, and explicit gameplay/performance
gates.

## Native Android private networking

Run [native-private-network.py](native-private-network.py) against a prepared
Native graphics/WebView fixture to assert Android's active Ethernet network
is validated and collect page screenshots. See the
[private networking regression instructions](../../docs/android13-native-private-network.md#native-end-to-end-regression-macos-arm64).
