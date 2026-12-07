#!/system/bin/sh
# Native /podish-desktop log or Browser kmsg selected by the invoking runner.
@OUTPUT@
set -u
emit() { echo "GAME_ADMISSION $*"; }
fail() { emit "AUDIO_FAIL $*"; emit DONE; exit 1; }
emit PROBE_STARTED
for i in $(seq 1 180); do
    if [ "$(getprop sys.boot_completed)" = 1 ] &&
       [ "$(timeout 8 am get-started-user-state 0)" = RUNNING_UNLOCKED ]; then
        emit BOOT_READY
        break
    fi
    [ "$i" != 180 ] || fail boot
    sleep 2
done
timeout 8 service check media.audio_flinger | grep -qx 'Service media.audio_flinger: found' || fail audio-flinger
timeout 8 input keyevent KEYCODE_WAKEUP
timeout 8 wm dismiss-keyguard
timeout 90 pm install --user 0 /system/etc/podish-game.apk || fail install
pkg=org.podish.tests.audioprobe/.AudioProbe
wait_marker() {
    for i in $(seq 1 60); do
        lines="$(timeout 8 logcat -d -v raw -s PodishAudioProbe:V)"
        printf '%s\n' "$lines" | grep -F FAIL && fail app
        if printf '%s\n' "$lines" | grep -Fx "$1"; then return 0; fi
        sleep 2
    done
    fail "missing $1"
}
timeout 120 am start -W -n "$pkg" || fail start
wait_marker "PASS 1"
timeout 8 input keyevent KEYCODE_HOME || fail home
wait_marker "PAUSE 1"
wait_marker "STOP 1"
timeout 120 am start -W -n "$pkg" || fail restart
wait_marker "PASS 2"
timeout 15 dumpsys media.audio_flinger | head -100
emit AUDIO_PASS
emit DONE
