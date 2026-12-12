#!/system/bin/sh
set -eu
cd /checkpoint-probe
exec > observer.log 2>&1

observe() {
    phase=$1
    pidof surfaceflinger > "$phase.pid" &&
    getprop init.svc.surfaceflinger > "$phase.state" &&
    service check SurfaceFlinger > "$phase.binder" &&
    dumpsys -t 10 SurfaceFlinger --list > "$phase.layers" &&
    test -s "$phase.layers" &&
    screencap -p > "$phase.png" &&
    logcat -d -s SurfaceFlinger > "$phase.logcat"
}

# Sample after Android finishes booting so the layer list includes framework windows.
until [ "$(getprop sys.boot_completed)" = 1 ]; do
    sleep 2
done
{
    input keyevent 224
    wm dismiss-keyguard
    am start -W -a android.settings.SETTINGS
    dumpsys activity activities
} > foreground.log 2>&1 || true
getprop ro.hardware.egl > egl
getprop ro.hardware.hwcomposer > hwcomposer
if [ -e /sys/podish/checkpoint ]; then
    printf 'present\n' > checkpoint-control
else
    printf 'absent\n' > checkpoint-control
fi
until observe before; do
    sleep 2
done
touch before.ready
until test -f capture.rejected; do
    sleep 1
done
observe after
touch after.ready
