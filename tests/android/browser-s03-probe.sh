#!/system/bin/sh
# Real framework/app checks; no manual mounts, chmod, or directory creation.
exec >/dev/kmsg 2>&1
set -u
fail() { echo "S03_FAIL $*"; exit 1; }
mode=@MODE@
tag=@TAG@
pkg=org.podish.tests.stage2storage
rel=Android/data/$pkg
marker=files/podish-stage2-test.txt
root=/storage/emulated/0
data=/data/media/0
for i in $(seq 1 120); do
    if [ "$(getprop sys.boot_completed)" = 1 ] && [ "$(timeout 60 am get-started-user-state 0)" = RUNNING_UNLOCKED ]; then break; fi
    sleep 2
done
[ "$(getprop sys.boot_completed)" = 1 ] && [ "$(timeout 60 am get-started-user-state 0)" = RUNNING_UNLOCKED ] || fail boot
echo S03_BOOT_READY
# Browser Java CLI startup can exceed the native 10-second timeout.
# Never mistake a failed/expired command for an unmounted volume.
volume_state() {
    state="$(timeout 90 sm list-volumes all)" || { echo S03_SM_LIST_FAILED; return 1; }
    printf '%s\n' "$state"
    printf '%s\n' "$state" | grep -iE "^emulated;0[[:space:]]+$1([[:space:]]|$)"
}
timeout 60 dumpsys mount
volume_state mounted || fail volume-not-mounted
echo S03_MOUNTED
timeout 30 df -k /data || fail data-capacity-observation
verify() {
    uid="$(stat -c %u "$root/$rel")" || return 1
    [ "$uid" -ge 10000 ] || return 1
    [ "$(stat -c '%u' "$root/$rel/$marker")" = "$uid" ] || return 1
    # Compare inode/device and ownership/mode for both the app directory and file.
    for suffix in "$rel" "$rel/$marker"; do
        expected="$(stat -c '%d:%i %u:%g:%a' "$data/$suffix")" || return 1
        for prefix in "$root" /mnt/user/0/emulated/0 "$data"; do
            actual="$(stat -c '%d:%i %u:%g:%a' "$prefix/$suffix")" || return 1
            echo "S03_STAT $actual $prefix/$suffix"
            [ "$actual" = "$expected" ] || return 1
        done
    done
    for prefix in "$root" /mnt/user/0/emulated/0 "$data"; do
        [ "$(stat -c '%u:%g:%a' "$prefix/$rel")" = "$uid:$uid:700" ] || return 1
        [ "$(stat -c %a "$prefix/Android/data")" = 711 ] || return 1
        [ "$(cat "$prefix/$rel/$marker")" = stage2-storage-test ] || return 1
        echo "S03_MARKER $prefix $(cat "$prefix/$rel/$marker")"
    done
    echo "S03_ALIAS_PASS uid=$uid"
}
if [ "$mode" = cold ]; then
    echo S03_COLD_BEFORE_APP
    verify || fail cold-marker
    [ "$(cat "$data/$rel/files/device-tag")" = "$tag" ] || fail cold-tag
    echo "S03_COLD_TAG $tag"
else
    [ ! -e "$data/$rel/$marker" ] && [ ! -e "$data/$rel/files/device-tag" ] || fail unexpected-existing-marker
    echo S03_FRESH_DEVICE
    timeout 180 pm install --user 0 /system/etc/podish-game.apk || fail install
    timeout 180 am start -W --user 0 -n "$pkg/.StorageProbe" || fail start
    pass=false
    for i in $(seq 1 30); do
        lines="$(timeout 30 logcat -d -v raw -s Stage2Storage:V)"
        if printf '%s\n' "$lines" | grep -E 'PASS uid=[0-9]+ dir=/storage/emulated/0/Android/data/org.podish.tests.stage2storage/files state=mounted bytes=19'; then pass=true; break; fi
        if printf '%s\n' "$lines" | grep -F FAIL; then fail app-api; fi
        sleep 2
    done
    $pass || fail no-app-pass
    app_uid="$(printf '%s\n' "$lines" | sed -n 's/^PASS uid=\([0-9]*\) .*/\1/p' | tail -1)"
    echo S03_APP_PASS
    verify || fail marker-ownership
    [ "$app_uid" = "$uid" ] || fail app-uid-mismatch
    su "$uid" sh -c "printf '%s' '$tag' > '$root/$rel/files/device-tag'" || fail tag-write
    echo "S03_WRITTEN_TAG $tag"
fi
idline="$(su 2000 id)" || fail ordinary-uid-switch
echo "$idline"
printf '%s\n' "$idline" | grep -E '^uid=2000\(' || fail ordinary-uid-identity
for prefix in "$root" /mnt/user/0/emulated/0 "$data"; do
    if result="$(su 2000 cat "$prefix/$rel/$marker" 2>&1)"; then fail ordinary-uid-read; fi
    echo "$result"
    printf '%s\n' "$result" | grep -i 'permission denied' || fail ordinary-uid-read-reason
    if result="$(su 2000 sh -c "printf forbidden > '$prefix/$rel/files/negative-test'" 2>&1)"; then fail ordinary-uid-write; fi
    echo "$result"
    printf '%s\n' "$result" | grep -i 'permission denied' || fail ordinary-uid-write-reason
    [ ! -e "$data/$rel/files/negative-test" ] || fail unexpected-negative-file
done
echo S03_UID_ISOLATION_PASS
if [ "$mode" = temporary ]; then
    timeout 90 sm unmount 'emulated;0' || fail unmount
    volume_state unmounted || fail still-mounted-or-observation-failed
    echo S03_UNMOUNTED
    timeout 90 sm mount 'emulated;0' || fail remount
    for i in $(seq 1 3); do if volume_state mounted; then break; fi; sleep 2; done
    volume_state mounted || fail remount-state
    verify || fail remount-marker
    echo S03_REMOUNT_PASS
fi
# Snapshot explicitly covers the tags absent from the P03 lifecycle filter.
timeout 60 logcat -d -b all -v brief -s vold:V StorageManagerService:V StorageSessionController:V Stage2Storage:V || fail logcat
sync || fail sync
echo S03_SYNC_COMPLETE
echo S03_PASS
