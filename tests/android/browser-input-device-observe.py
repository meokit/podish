#!/usr/bin/env python3
"""Read-only normal Android input-device inventory on a fresh Browser fixture."""
import argparse
import json
from pathlib import Path
import sys

HERE=Path(__file__).resolve().parent
sys.path.insert(0,str(HERE/"games"))
from browser_launch import browser
from run import digest, write_json

GUEST='''#!/system/bin/sh
exec >/dev/kmsg 2>&1
emit() { echo "GAME_ADMISSION $*"; }
emit INPUT_PROBE_STARTED
while :; do
    if [ "$(getprop sys.boot_completed)" = 1 ] &&
        timeout 8 service check input | grep -qx 'Service input: found' &&
        timeout 8 service check activity | grep -qx 'Service activity: found'; then
        emit BOOT_READY
        break
    fi
    sleep 2
done
emit INPUT_NODES_BEGIN
timeout 8 ls -la /dev/input
emit INPUT_NODES_END
emit INPUT_GETEVENT_BEGIN
timeout 10 getevent -lp
emit INPUT_GETEVENT_RC=$?
emit INPUT_GETEVENT_END
emit INPUT_FRAMEWORK_BEGIN
timeout 15 dumpsys input | head -500
emit INPUT_FRAMEWORK_END
emit DONE
'''


def main():
    p=argparse.ArgumentParser(description=__doc__)
    for name in ("out","native-probe-out","wwwroot","base-image","chrome"):
        p.add_argument("--"+name,type=lambda s:Path(s).expanduser().resolve(),required=True)
    a=p.parse_args()
    if a.out.is_relative_to(HERE.parents[1]):
        p.error("Use an external artifact directory")
    a.out.mkdir(parents=True)
    # Reuse only the local signed synthetic fixture; this preflight never
    # installs it, never injects input and never changes device permissions.
    cfg0=json.loads((a.native_probe_out/"config.json").read_text())
    a.apk=a.native_probe_out/"frame-probe.apk"
    if digest(a.apk)!=cfg0["apk_sha256"]:
        p.error("Synthetic fixture hash mismatch")
    a.timeout=None; a.dismiss_system_dialog=False
    cfg={"backend":"browser-angle","trial":"input_inventory_only","apk_not_installed":True}
    log,images=browser(a,{"id":"input-inventory"},a.out,cfg,GUEST)
    write_json(a.out/"config.json",cfg)
    complete="GAME_ADMISSION INPUT_FRAMEWORK_END" in log and "GAME_ADMISSION DONE" in log
    write_json(a.out/"summary.json",{"inventory_collected":complete,
        "note":"Raw guest input-device inventory; not touch-delivery acceptance"})
    return 0 if complete else 1


if __name__=="__main__":
    sys.exit(main())
