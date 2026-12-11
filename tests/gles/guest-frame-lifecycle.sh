#!/system/bin/sh
# Normal synthetic Activity; no direct writes to display settings or services.
exec >> /podish-desktop/runner.log 2>&1
PACKAGE=org.podish.tests.frameprobe
ACTIVITY="$PACKAGE/.AndroidFrameLifecycleProbe"
emit() { echo "FRAME_TRIAL $*"; }
fail() { emit "BLOCKED $*"; echo 1 > /podish-desktop/probe.exit; exit 1; }
logs() { timeout 8 logcat -d -v raw -s PodishFrameProbe:V; }
wait_marker() {
    for tick in $(seq 1 45); do
        output="$(logs)"
        printf '%s\n' "$output" | grep -F PROBE_FAIL && return 1
        printf '%s\n' "$output" | grep -F "$1" >/dev/null && return 0
        sleep 2
    done
    return 1
}
focus() {
    timeout 8 dumpsys window | grep -F mCurrentFocus | grep -F "$PACKAGE/" &&
    timeout 8 dumpsys activity activities | grep -E 'topResumedActivity|mResumedActivity' | grep -F "$PACKAGE/"
}
wait_focus() {
    for tick in $(seq 1 12); do focus && return 0; sleep 2; done
    return 1
}
snapshot() {
    stage="$1"
    logs > "/podish-desktop/$stage-app.log"
    timeout 8 dumpsys SurfaceFlinger --list > "/podish-desktop/$stage-layers.txt"
    grep -F "SurfaceView[$PACKAGE/" "/podish-desktop/$stage-layers.txt" |
        grep -F '(BLAST)' | head -4 |
        while IFS= read -r layer; do
            emit "LAYER $stage $layer"
            echo "LAYER $layer"
            timeout 8 dumpsys SurfaceFlinger --latency "$layer"
            echo "RC=$?"
        done > "/podish-desktop/$stage-surface-latency.txt"
    timeout 8 dumpsys activity activities > "/podish-desktop/$stage-activities.txt"
    timeout 8 dumpsys window > "/podish-desktop/$stage-windows.txt"
    emit "CAPTURE_REQUEST=$stage"
    for tick in $(seq 1 15); do
        [ -f "/podish-desktop/$stage-capture-ack" ] && return 0
        sleep 1
    done
    emit "CAPTURE_UNACKNOWLEDGED=$stage"
}
emit PROBE_STARTED
ready=false
for tick in $(seq 1 120); do
    if [ "$(getprop sys.boot_completed)" = 1 ] &&
        timeout 8 service check package | grep -qx 'Service package: found' &&
        timeout 8 service check activity | grep -qx 'Service activity: found' &&
        [ "$(timeout 8 am get-started-user-state 0)" = RUNNING_UNLOCKED ]; then
        emit BOOT_READY
        ready=true
        break
    fi
    sleep 2
done
$ready || fail BOOT
wm size
wm density
timeout 8 df -k /data
timeout 8 input keyevent KEYCODE_WAKEUP
timeout 8 wm dismiss-keyguard
timeout 90 pm install --user 0 /system/etc/podish-game.apk
rc=$?
emit "INSTALL_RC=$rc"
[ "$rc" = 0 ] || fail INSTALL
timeout 180 am start -W --user 0 -n "$ACTIVITY"
rc=$?
emit "START_RC=$rc"
[ "$rc" = 0 ] || fail START
wait_marker "PHASE_READY phase=1 frames=60" || fail PHASE1
wait_focus || fail PHASE1_FOCUS
sleep 2
snapshot phase1
[ "$(wm size)" = 'Physical size: 540x320' ] || fail GEOMETRY
target="$(logs | grep -F TOUCH_TARGET | tail -1)"
set -- $target
[ "$1" = TOUCH_TARGET ] || fail NO_TOUCH_TARGET
x=${2#x=}; y=${3#y=}
case "$x" in ''|*[!0-9]*) fail TARGET_X ;; esac
case "$y" in ''|*[!0-9]*) fail TARGET_Y ;; esac
[ "$x" -lt 540 ] && [ "$y" -lt 320 ] || fail TARGET_BOUNDS
focus || fail PRE_TOUCH_FOCUS
emit "TOUCH_BEGIN $x $y"
timeout 8 input tap "$x" "$y" || fail TOUCH_COMMAND
wait_marker TOUCH_DOWN && wait_marker TOUCH_UP && wait_marker "PHASE_READY phase=2 frames=1" || fail TOUCH_DELIVERY
sleep 2
snapshot touch
focus || fail PRE_HOME_FOCUS
timeout 8 input keyevent KEYCODE_HOME || fail HOME
wait_marker "LIFECYCLE PAUSED phase=2" && wait_marker "LIFECYCLE STOP phase=2" || fail PAUSE
sleep 3
snapshot background
# Re-enter through ordinary power/activity commands on the disposable
# unlocked device, not a global screen timeout or secure setting change.
timeout 8 input keyevent KEYCODE_WAKEUP || fail RESUME_WAKE
timeout 8 wm dismiss-keyguard
timeout 180 am start -W --user 0 -n "$ACTIVITY"
rc=$?
emit "RESUME_START_RC=$rc"
[ "$rc" = 0 ] || fail RESUME_START
wait_marker "LIFECYCLE RESUME phase=3" && wait_marker "PHASE_READY phase=3 frames=60" || fail RESUME_FRAMES
wait_focus || fail RESUME_FOCUS
sleep 2
snapshot phase3
focus || fail PRE_BACK_FOCUS
timeout 8 input keyevent KEYCODE_BACK || fail BACK
wait_marker BACK_EXIT && wait_marker "LIFECYCLE DESTROY phase=3" || fail EXIT
logs > /podish-desktop/final-app.log
emit COMPLETE
echo 0 > /podish-desktop/probe.exit
