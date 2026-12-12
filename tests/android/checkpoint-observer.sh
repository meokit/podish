#!/system/bin/sh
set -eu
exec 2>/dev/kmsg

report() {
    /system/bin/printf '%s' "<6>PODISH_ANDROID_CHECKPOINT $*" > /dev/kmsg
}

report_graphics_events() {
    event_phase=$1
    timeout 8 logcat -d -v brief -t 1200 -s PodishWaylandHwc |
        grep 'physical-present' | tail -n 8 |
        while IFS= read -r line; do report "$event_phase hwc $line"; done
    timeout 8 logcat -d -v brief -t 1200 |
        grep -iE 'EGL_CONTEXT_LOST|GL_CONTEXT_LOST|VK_ERROR_DEVICE_LOST|context[ _-]+lost|device[ _-]+lost|Encountered EGL error' |
        tail -n 16 | while IFS= read -r line; do report "$event_phase loss $line"; done
}

report_android_crashes() {
    timeout 8 logcat -b crash -d -v brief -t 200 |
        grep -iE 'FATAL EXCEPTION|Fatal signal|Abort message|Cmdline:|EGL error|EGL_CONTEXT_LOST|VK_ERROR_DEVICE_LOST' |
        tail -n 16 | while IFS= read -r line; do report "after crash $line"; done
}

observe() {
    phase=$1
    pid=$(pidof surfaceflinger) || return 1
    settings_pid=$(dumpsys -t 10 activity processes com.android.settings |
        sed -n 's/^[[:space:]]*PID #\([1-9][0-9]*\): ProcessRecord{[^ ]* [0-9]*:com\.android\.settings\/.*/\1/p' |
        head -n 1)
    if [ -z "$settings_pid" ] || [ ! -d "/proc/$settings_pid" ]; then
        report "$phase status settings-process-missing"
        return 1
    fi
    test "$(getprop init.svc.surfaceflinger)" = running || { report "$phase status surfaceflinger-stopped"; return 1; }
    service check SurfaceFlinger | grep -q 'Service SurfaceFlinger: found' ||
        { report "$phase status surfaceflinger-service-missing"; return 1; }
    resumed=$(dumpsys -t 10 activity activities | grep 'topResumedActivity')
    activity=$(echo "$resumed" | grep 'com.android.settings' | head -n 1)
    if [ -z "$activity" ]; then
        report "$phase status settings-not-resumed $(echo "$resumed" | head -n 1)"
        return 1
    fi
    case "$phase:$activity" in
        before:*SettingsHomepageActivity*) ;;
        before:*|after:*SettingsHomepageActivity*|after:*FallbackHome*)
            report "$phase status unexpected-activity"; return 1 ;;
        after:*) ;;
    esac
    layer_pattern=com.android.settings
    if [ "$phase" = before ]; then
        layer_pattern=SettingsHomepageActivity
    fi
    if ! dumpsys -t 10 SurfaceFlinger --list | grep -Fq "$layer_pattern"; then
        report "$phase status settings-layer-missing"
        return 1
    fi
    if [ "$(getprop ro.boot.podish_host_gl)" = 1 ]; then
        egl=$(getprop ro.hardware.egl)
        vulkan=$(getprop ro.hardware.vulkan)
        renderer=$(dumpsys -t 10 SurfaceFlinger | grep '^[[:space:]]*GLES:' | head -n 1)
        test "$egl" = podish_host && test -n "$renderer" ||
            { report "$phase status host-gles-renderer-missing"; return 1; }
        report "$phase graphics $egl $vulkan $renderer" || return 1
        report_graphics_events "$phase"
    fi
    report "$phase activity $activity" || return 1
    if [ "${PODISH_CHECKPOINT_ACTIVE_GRAPHICS_ONLY:-0}" != 1 ]; then
        focused=$(dumpsys -t 8 window displays | grep -m 1 'mCurrentFocus=' || true)
        case "$focused" in
            *mCurrentFocus=Window*com.android.settings/*) ;;
            *) report "$phase status waiting-for-settings-focus $focused"; return 1 ;;
        esac
        window_id=$(echo "$focused" | sed -n 's/.*mCurrentFocus=Window{\([^ ]*\) .*/\1/p')
        if [ -z "$window_id" ] || ! dumpsys -t 8 window windows | awk -v id="$window_id" '
            /Window #[0-9]+ Window/ { focused = index($0, "Window{" id " ") != 0 }
            focused && /mDrawState=HAS_DRAWN/ { drawn = 1 }
            END { exit !drawn }
        '; then
            report "$phase status waiting-for-focused-window-draw $window_id"
            return 1
        fi
        report "$phase status focused-window-drawn $window_id"
        screenshot=/data/local/tmp/podish-checkpoint-screen.png
        if ! screencap -p > "$screenshot" 2> "$screenshot.error"; then
            report "$phase status screencap-failed $(tail -n 1 "$screenshot.error")"
            rm -f "$screenshot" "$screenshot.error"
            return 1
        fi
        # Use numbered records and send each chunk twice because the host
        # log can drop an entry when the guest is writing concurrently.
        for pass in 1 2; do
            index=0
            base64 -w 512 "$screenshot" | while IFS= read -r line; do
                echo "<6>PODISH_ANDROID_CHECKPOINT $phase png-indexed $index $line" > /dev/kmsg
                index=$((index + 1))
            done
        done
        rm "$screenshot" "$screenshot.error" || return 1
    fi
    cpus=$(grep -c '^processor[[:space:]]*:' /proc/cpuinfo) || return 1
    report "$phase vcpus $cpus" || return 1
    report "$phase pids $pid $settings_pid"
}

until [ "$(getprop sys.boot_completed)" = 1 ]; do
    sleep 2
done
input keyevent 224 || true
wm dismiss-keyguard || true
am start -W -a android.settings.SETTINGS >/dev/kmsg
sleep 1
until observe before; do
    wm dismiss-keyguard || true
    am start -W -a android.settings.SETTINGS >/dev/kmsg || true
    sleep 2
done

# Capture may yield back to the source while the scheduler retries. The new
# host recreates the control inode in its idle state before resuming this shell.
attempt=1
printf 1 > /sys/podish/checkpoint
while :; do
    case "$(cat /sys/podish/checkpoint)" in
        idle) break ;;
        pending) sleep 0.2 ;;
        failed)
            [ "$attempt" -lt 3 ] || exit 1
            attempt=$((attempt + 1))
            sleep 1
            printf 1 > /sys/podish/checkpoint ;;
        *) exit 1 ;;
    esac
done

if [ "$(getprop ro.boot.podish_host_gl)" = 1 ]; then
    report "after status restored-surfaceflinger $(pidof surfaceflinger || true)"
fi
if ! am start -W -a android.settings.DEVICE_INFO_SETTINGS >/dev/kmsg; then
    report "after status settings-start-failed"
fi
sleep 1
if [ "$(getprop ro.boot.podish_host_gl)" = 1 ]; then
    report_graphics_events after
    report_android_crashes
fi
until observe after; do
    sleep 2
done
