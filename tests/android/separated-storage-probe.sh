#!/system/bin/sh
# Early boot diagnostic in a copied prepared image. No framework permissions
# or app directories are altered. Use a fresh diagnostic /data volume only.
set -eu
exec >/data/phase-c-storage-current.log 2>&1
finish() {
    rc=$?
    trap - EXIT
    if [ "$rc" = 0 ]; then echo PHASE_C_VALIDATION_PASS; else echo "PHASE_C_VALIDATION_FAIL rc=$rc"; fi
    sync
    while IFS= read -r line; do echo "$line" >/dev/kmsg || :; done </data/phase-c-storage-current.log
    exit "$rc"
}
trap finish EXIT
export PATH=/system/bin:/system/xbin:/vendor/bin
umask 022
cat /proc/mounts
if [ -f /data/phase-c-marker ]; then
    test "$(cat /data/phase-c-marker)" = persistent
    test "$(cat /data/media/0/phase-c-marker)" = media
    test "$(cat /data/data/podish.phasec.probe/marker)" = app-private
    test "$(cat /data/user/0/podish.phasec.probe/marker)" = app-private
    test "$(stat -c '%u:%g:%a' /data/data/podish.phasec.probe/marker)" = '10001:10001:600'
    test ! -e /cache/phase-c-ephemeral
    echo PHASE_C_REOPEN_OK
else
    echo persistent >/data/phase-c-marker
    mkdir -p /data/media/0
    echo media >/data/media/0/phase-c-marker
    # An isolated app-private diagnostic directory, not an installed APK.
    mkdir -m 0700 /data/data/podish.phasec.probe
    echo app-private >/data/data/podish.phasec.probe/marker
    chmod 0600 /data/data/podish.phasec.probe/marker
    chown 10001:10001 /data/data/podish.phasec.probe /data/data/podish.phasec.probe/marker
    test "$(cat /data/user/0/podish.phasec.probe/marker)" = app-private
    echo PHASE_C_FIRST_BOOT_OK
fi
touch /cache/phase-c-ephemeral
for path in / /system /vendor; do
    if touch "$path/phase-c-no-write"; then
        echo "Unexpected writable image path $path"
        exit 1
    fi
done
for path in /linkerconfig /metadata /mnt /storage /tmp /run /ipc; do
    touch "$path/phase-c-ephemeral"
    rm "$path/phase-c-ephemeral"
done
# Android creates /mnt/user/0/emulated/0 in init.rc. Keep the diagnostic
# alias isolated from real app data, and undo mounts before normal services run.
mkdir -p /storage/emulated/0 /mnt/user/0/emulated/0 /data/media/0/phase-c-probe
# Make only the diagnostic backing directory traversable for the DAC test.
chmod 0755 /data/media/0/phase-c-probe
mount -o bind /data/media/0 /storage/emulated/0
mount -o bind /data/media/0 /mnt/user/0/emulated/0
test "$(cat /storage/emulated/0/phase-c-marker)" = media
test "$(cat /mnt/user/0/emulated/0/phase-c-marker)" = media
/system/bin/podish-storage-client /storage/emulated/0/phase-c-probe stress
/system/bin/podish-storage-client /storage/emulated/0/phase-c-probe metadata_hot
/system/bin/podish-storage-client /storage/emulated/0/phase-c-probe large_io
/system/bin/podish-storage-client /storage/emulated/0/phase-c-probe open_unlink
echo shared > /storage/emulated/0/phase-c-probe/alias
test "$(cat /mnt/user/0/emulated/0/phase-c-probe/alias)" = shared
rm /storage/emulated/0/phase-c-probe/alias
# The independent /data mount can have active init/logd references.
# Lazy detach removes only these diagnostic aliases, not the underlying volume.
umount -l /mnt/user/0/emulated/0
umount -l /storage/emulated/0
for ttl in 0 1; do
    /system/bin/podish-storage-fuse /data/media/0/phase-c-probe /storage/emulated/0 "$ttl" &
    daemon=$!
    mounted() { grep -q ' /storage/emulated/0 fuse' /proc/mounts; }
    for retry in $(seq 1 80); do
        mounted && break
        kill -0 "$daemon" || exit 1
        sleep 0.1
    done
    mounted
    /system/bin/podish-storage-client /storage/emulated/0 stress
    /system/bin/podish-storage-client /storage/emulated/0 metadata_hot
    /system/bin/podish-storage-client /storage/emulated/0 large_io
    /system/bin/podish-storage-client /storage/emulated/0 open_unlink
    /system/bin/podish-storage-client /storage/emulated/0 mapped_read
    /system/bin/podish-storage-client /storage/emulated/0 permissions
    /system/bin/podish-storage-client /storage/emulated/0 locks
    umount /storage/emulated/0
    wait "$daemon"
done
rmdir /data/media/0/phase-c-probe
