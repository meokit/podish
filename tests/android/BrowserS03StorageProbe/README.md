# S03 synthetic APK

These are the unchanged Java and manifest sources of the StorageProbe used
in the Stage 2 Native verification. The activity exercises the real
`getExternalFilesDir(null)` API and writes/reads a marker as its assigned app
UID, then logs the directory, volume state, UID and byte count. The Browser
S03 runner accepts an already built/signed APK through `--apk`; it never
modifies the APK or storage permission policy.

To rebuild independently with API 33 and Android SDK build-tools 35.0.0,
compile the Java source against `platforms/android-33/android.jar`, run
`d8 --min-api 33` over the compiled classes, use `aapt2 link` with the
manifest and Android jar, add the generated `classes.dex` to the APK,
zipalign and sign with a **new test-only** key. Use the same signed APK for
all boots of a given trial. Record its SHA-256 before running.
