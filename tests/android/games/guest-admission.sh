#!/system/bin/sh
# Substitutions are validated by the host runner.
# Native: /podish-desktop is the per-run writable bind mount.
# Browser: diagnostic kmsg is relayed via the existing guest logger.
@OUTPUT@
PACKAGE=@PACKAGE@
ACTIVITY=@ACTIVITY@
emit() { echo "GAME_ADMISSION $*"; }
emit PROBE_STARTED
# Use exact service checks; "not found" is not the ready state.
while :; do
    if [ "$(getprop sys.boot_completed)" = 1 ] &&
        timeout 8 service check package | grep -qx 'Service package: found' &&
        timeout 8 service check activity | grep -qx 'Service activity: found' &&
        [ "$(timeout 8 am get-started-user-state 0)" = RUNNING_UNLOCKED ]; then
        break
    fi
    sleep 2
done
emit BOOT_READY
@TEST_INITIALIZATION@
getprop ro.hardware.egl
getprop ro.hardware.vulkan
@PROFILE_CHECK@
wm size
wm density
cat /proc/meminfo | head -5
# Real available storage, before package manager admission; never alter its gate.
timeout 8 df -k /data
# Fresh test device only: ordinary power/wake and dismissal of the non-secure
# keyguard. No setting DEVICE_PROVISIONED, changing credentials or bypassing
# setup. Do not claim this is a default-profile comparison.
timeout 8 dumpsys power | grep -E 'mWakefulness=|Display Power:'
timeout 8 input keyevent KEYCODE_WAKEUP
timeout 8 wm dismiss-keyguard
timeout 8 dumpsys power | grep -E 'mWakefulness=|Display Power:'
timeout 90 pm install --user 0 /system/etc/podish-game.apk
rc=$?
emit INSTALL_RC=$rc
[ "$rc" = 0 ] || exit "$rc"
timeout 180 am start -W --user 0 -n "$PACKAGE/$ACTIVITY"
rc=$?
emit START_RC=$rc
# Even a failed/timeout start may leave a Task; collect evidence, but
# the host will still deny admission if START_RC is nonzero.
# am start -W may return Status: ok even when only a Task/ActivityRecord
# was created. Bound the extra wait for actual resumed and focused state.
modal_requested=false
# Focus can arrive before the real first drawn layer (observed on Zink).
# Keep up to twelve bounded observations, require two consecutive focused
# and resumed snapshots before capture. Host still checks reportedDrawn.
focused_observations=0
for attempt in $(seq 1 12); do
    sleep 5
    emit ACTIVITY_EVIDENCE_BEGIN
    activities="$(timeout 8 dumpsys activity activities)"
    windows="$(timeout 8 dumpsys window)"
    printf '%s\n' "$activities" | grep -E 'ActivityRecord|topResumedActivity|mResumedActivity|mVisibleRequested|visible='
    printf '%s\n' "$windows" | grep -E 'mCurrentFocus|mFocusedApp|mKeyguardShowing|mShowingLockscreen'
    emit ACTIVITY_EVIDENCE_END
    @SYSTEM_MODAL@
    if printf '%s\n' "$activities" | grep -E 'topResumedActivity|mResumedActivity' | grep -F "$PACKAGE/" &&
       printf '%s\n' "$windows" | grep -F 'mCurrentFocus' | grep -F "$PACKAGE/"; then
        focused_observations=$((focused_observations + 1))
        [ "$focused_observations" -lt 2 ] || break
    else
        focused_observations=0
    fi
done
@POST_ADMISSION@
@QA_RETRY@
timeout 15 dumpsys SurfaceFlinger --list
# libGDX/GLSurfaceView apps report their actual GL renderer here. Framework
# renderer props alone are not a proof of the game's own GL context.
timeout 15 logcat -d -v brief -s AndroidGraphics:V GL2JNIView:V GLThread:V
@GAME_LOGS@
# Captures here are admission diagnostics, not validated gameplay checkpoints.
@CAPTURE@
emit DONE
