#!/usr/bin/env bash
set -euo pipefail
# All generated files and the disposable test signing key live outside the repository.
src="$(cd "$(dirname "$0")" && pwd)"
sdk="${ANDROID_HOME:?set ANDROID_HOME}"
bt="$sdk/build-tools/35.0.0"
jar="$sdk/platforms/android-33/android.jar"
out="${1:?provide a new output directory}"
mkdir -p "$out/classes" "$out/dex"
out="$(cd "$out" && pwd)"
javac --release 8 -classpath "$jar" -d "$out/classes" "$src/AudioProbe.java"
"$bt/d8" --lib "$jar" --output "$out/dex" "$out/classes/org/podish/tests/audioprobe/AudioProbe.class"
"$bt/aapt" package -f -M "$src/AndroidManifest.xml" -I "$jar" -F "$out/unsigned.apk"
(cd "$out/dex" && zip -q "$out/unsigned.apk" classes.dex)
"$bt/zipalign" -f 4 "$out/unsigned.apk" "$out/aligned.apk"
keytool -genkeypair -keystore "$out/probe.jks" -storepass android -keypass android -alias probe \
  -keyalg RSA -keysize 2048 -validity 365 -dname CN=PodishAudioProbe
"$bt/apksigner" sign --ks "$out/probe.jks" --ks-pass pass:android --key-pass pass:android \
  --out "$out/audio-probe.apk" "$out/aligned.apk"
"$bt/apksigner" verify "$out/audio-probe.apk"
