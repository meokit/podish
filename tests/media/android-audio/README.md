# Android AudioTrack lifecycle probe (API 33)

Build a small, independently signed test APK with the Android SDK, JDK 17,
and build-tools 35.0.0:

```sh
export ANDROID_HOME=/path/to/android-sdk
tests/media/android-audio/build.sh /tmp/audio-probe-build
```

Use a clean Android 13 hardware-display fixture. The existing
`tests/android/games/native_launch.py` and `browser_launch.py` adapters can
mount the probe APK at `/system/etc/podish-game.apk` and supply
`guest.sh` as the boot-ready observation script. Replace `@OUTPUT@` with
`exec >/podish-desktop/runner.log 2>&1` on Native, or
`exec >/dev/kmsg 2>&1` on the diagnostic Browser build. The probes
exercise both the stock audio service and the regular Activity lifecycle;
they do not require any game or replacement framework.

The guest script verifies the actual audio service, installs the test APK,
waits for successful PCM playback, sends HOME, requires the Activity's
pause and stop callbacks, starts it again, then requires a second successful
playback run. Each playback run opens three streaming AudioTracks, performs
blocking PCM writes, checks playback head advancement, pauses, flushes,
restarts, stops and releases the tracks. Failure is reported as
`GAME_ADMISSION AUDIO_FAIL`; only `GAME_ADMISSION AUDIO_PASS` followed
by `GAME_ADMISSION DONE` is a pass. Retain logcat and check for fatal
signals and audio-service restarts in addition to the marker. This tests
functional playback progress, not actual acoustic output or latency.
