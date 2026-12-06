#!/usr/bin/env python3
"""Opt-in normal game scene QA, using actual screenshots and real Browser touches."""
import argparse
import csv
import json
import re
from pathlib import Path
import subprocess
import sys
import time

from PIL import Image
from browser_launch import browser
from run import CATALOG, inspect_apk, digest, guest_script, classify, write_json, capture_manifest
from crash_evidence import analyze
from system_modal import immersive_ok_target

HERE=Path(__file__).resolve().parent
REPO=HERE.parents[2]
SCENE_WAIT=r'''
if [ "$rc" = 0 ] && [ "$focused_observations" -ge 2 ]; then
    emit SCENE_ARMED
    for step in $(seq 1 72); do
        windows="$(timeout 8 dumpsys window)"
        activities="$(timeout 8 dumpsys activity activities)"
        if printf '%s\n' "$windows" | grep -F mCurrentFocus | grep -F "$PACKAGE/" &&
           printf '%s\n' "$activities" | grep -E 'topResumedActivity|mResumedActivity' | grep -F "$PACKAGE/" &&
           [ "$(wm size)" = 'Physical size: 540x320' ]; then
            emit SCENE_READY "$step"
        else
            emit SCENE_NOT_FOCUSED "$step"
        fi
        sleep 4
    done
    emit SCENE_WINDOW_EXPIRED
fi
'''
MODAL_WAIT=r'''
    # Opt-in visual review only for this ordinary, named Android
    # immersive confirmation. Never treat another system window as it.
    if printf '%s\n' "$windows" | grep -F mCurrentFocus | grep -F ImmersiveModeConfirmation &&
       printf '%s\n' "$activities" | grep -E 'topResumedActivity|mResumedActivity' | grep -F "$PACKAGE/" &&
       [ "$(wm size)" = 'Physical size: 540x320' ]; then
        emit SCENE_MODAL_READY "$attempt"
    fi
'''


def approval(path,request):
    """Exact current request; operator reviews and specifies static target rectangle."""
    try:
        value=json.loads(path.read_text())
    except (OSError,ValueError):
        return None
    if not isinstance(value,dict): return None
    action=value.get("action")
    extra={"action","description"} if action=="finish" else {"action","description","tap","target_box"}
    if {k:v for k,v in value.items() if k not in extra}!=request or not isinstance(value.get("description"),str):
        return None
    if action=="finish":
        return value
    if action!="tap": return None
    tap=value.get("tap");box=value.get("target_box")
    if not (isinstance(tap,list) and len(tap)==2 and isinstance(box,list) and len(box)==4):
        return None
    if any(type(v)!=int for v in tap+box): return None
    w,h=request["guest_size"];x,y=tap;l,t,r,b=box
    if not (0<=l<=x<r<=w and 0<=t<=y<b<=h and r-l>=8 and b-t>=8):
        return None
    return value


def region_matches(before,after,box):
    with Image.open(before) as first,Image.open(after) as second:
        if first.size!=second.size or first.size!=(540,320): return False
        return first.convert("RGB").crop(tuple(box)).tobytes()==second.convert("RGB").crop(tuple(box)).tobytes()


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--game",choices=[g["id"] for g in CATALOG["games"] if g.get("sha256") and g.get("renderer_modes")==["gles"]],required=True)
    p.add_argument("--cts-immersive-confirmed",action="store_true",
                   help="Disposable guest only: CTS pre-confirmation of one-time fullscreen tutorial")
    for n in ("out","apk","build-tools","wwwroot","base-image","chrome"):
        p.add_argument("--"+n,type=lambda s:Path(s).expanduser().resolve(),required=True)
    a=p.parse_args()
    if a.out.is_relative_to(REPO): p.error("Use new external artifacts")
    a.out.mkdir(parents=True)
    game=next(g for g in CATALOG["games"] if g["id"]==a.game)
    inspect_apk(a.apk,game,a.build_tools,a.out)
    a.timeout=None;a.dismiss_system_dialog=True
    cfg={"backend":"browser-angle","game":game,"apk_sha256":digest(a.apk),
         "git":subprocess.check_output(["git","rev-parse","HEAD"],text=True,cwd=REPO).strip(),
         "trial":"operator_reviewed_game_scene_smoke","performance":"N/A",
         "cts_immersive_confirmed":a.cts_immersive_confirmed}
    if a.cts_immersive_confirmed:
        cfg["cts_immersive_reference"]="https://android.googlesource.com/platform/cts.git/+/0c55e5e18e604b0b890dc73e2d63a0cd6f2b1159%5E%21/"
        cfg["cts_immersive_scope"]="user 0 in disposable Browser guest, only immersive_mode_confirmations"
    guest=guest_script(game,"browser-angle",True,0,cts_immersive_confirmed=a.cts_immersive_confirmed)
    marker="echo 'GAME_ADMISSION CAPTURE_ON_HOST'"
    if guest.count(marker)!=1: raise ValueError("Guest admission source changed")
    guest=guest.replace(marker,SCENE_WAIT+marker)
    marker="    emit ACTIVITY_EVIDENCE_END"
    if guest.count(marker)!=1: raise ValueError("Guest activity observation changed")
    guest=guest.replace(marker,marker+"\n"+MODAL_WAIT)
    step=0;request=None;last_focus=None;focus_seen_at=0;actions=[];requests=[];finished=False;next_capture=0;modal_sent=False
    def hook(page,canvas,markers,images,captured_at,config,started):
        nonlocal step,request,last_focus,focus_seen_at,finished,next_capture,modal_sent
        now=time.monotonic()
        focus=next((x for x in reversed(markers) if re.fullmatch(r"GAME_ADMISSION SCENE_(READY|NOT_FOCUSED|MODAL_READY) \d+",x)),None)
        if focus!=last_focus:
            last_focus=focus;focus_seen_at=now
        def picture(name):
            path=a.out/name;canvas.screenshot(path=str(path),timeout=10000)
            images.append(path);captured_at[path.name]=round(time.monotonic()-started,3)
            return path
        if not focus or now-focus_seen_at>12 or now<next_capture:
            return False
        current_status=classify("\n".join(markers),game["package"])
        xml_path=a.out/"system-modal.xml"
        no_mechanical_target=("GAME_ADMISSION SYSTEM_MODAL_XML_UNAVAILABLE" in markers or
                              (xml_path.is_file() and immersive_ok_target(xml_path.read_text(),540,320) is None))
        modal=("SCENE_MODAL_READY" in focus and no_mechanical_target and
               current_status=="BLOCKED_AT_SYSTEM_DIALOG")
        normal=("SCENE_READY" in focus and current_status=="ADMISSION_ONLY")
        if not modal and not normal:
            return False
        if modal and modal_sent:
            return False
        scene_id="immersive_confirmation" if modal else game["scene"]["id"]
        if request is not None and request["scene_id"]!=scene_id:
            actions.append({"request":request,"result":"focus_scene_changed_no_touch"})
            step+=1;request=None
        if request is None:
            if step>=16:
                config["scene_stop_reason"]="bounded step limit";return True
            path=picture(f"scene-{step:02d}.png")
            with Image.open(path) as image:
                if image.size!=(540,320):
                    config["scene_stop_reason"]="observed screenshot geometry differs";return True
            request={"game":game["id"],"scene_id":scene_id,"step":step,
                     "image":path.name,"sha256":digest(path),"guest_size":[540,320]}
            requests.append(request)
            write_json(a.out/"scene-qa.json",{"status":"needs_review","requests":requests,
                       "expected_checks":game["scene"].get("expected_checks",[])})
            write_json(a.out/f"scene-{step:02d}.request.json",request)
            print(f"QA_REQUEST {a.out}/scene-{step:02d}.request.json",flush=True)
            return False
        accepted=approval(a.out/f"scene-{step:02d}.approval.json",request)
        if accepted is None: return False
        if accepted["action"]=="finish":
            actions.append({"request":request,"approval":accepted,"result":"operator_finished"})
            finished=True;return True
        before=picture(f"scene-{step:02d}-before-action.png")
        if not region_matches(a.out/request["image"],before,accepted["target_box"]):
            actions.append({"request":request,"approval":accepted,"result":"target_changed_no_touch",
                            "before":before.name,"before_sha256":digest(before)})
            step+=1;request=None;return False
        box=canvas.bounding_box()
        if not box: return False
        x,y=accepted["tap"]
        canvas.click(position={"x":x*box["width"]/540,"y":y*box["height"]/320},timeout=10000)
        if modal:
            modal_sent=True
        actions.append({"request":request,"approval":accepted,"result":"real_canvas_touch_sent",
                        "before":before.name,"before_sha256":digest(before),
                        "host_elapsed_seconds":round(time.monotonic()-started,3)})
        write_json(a.out/"scene-actions.json",actions)
        step+=1;request=None;next_capture=time.monotonic()+3
        return False
    log,images=browser(a,game,a.out,cfg,guest,probe_hook=hook,app_seconds=720)
    if a.cts_immersive_confirmed:
        init={}
        for line in log.splitlines():
            match=re.fullmatch(r"GAME_ADMISSION CTS_IMMERSIVE_(ORIGINAL|TEST_VALUE|READBACK|RESTORE_POLICY)=(.*)",line)
            if match: init[match[1].lower()]=match[2]
        init["ready"]="GAME_ADMISSION CTS_IMMERSIVE_INIT_READY" in log.splitlines()
        cfg["cts_immersive_evidence"]=init
    status=classify(log,game["package"]);crash=analyze(log,game["package"])
    if crash["status"]: status=crash["status"]
    result={"game":a.game,"status":status,"operator_finished":finished,"scene_actions":actions,
            "scene_status":"CAPTURES_PENDING_QA" if requests else "NOT_RUN","compatibility_pass":False,
            "crash_evidence":crash,"performance":"N/A"}
    if a.cts_immersive_confirmed:
        result["cts_immersive_evidence"]=cfg["cts_immersive_evidence"]
    write_json(a.out/"scene-actions.json",actions);write_json(a.out/"config.json",cfg)
    write_json(a.out/"summary.json",result)
    capture_manifest(a.out,game,"browser-angle",images,status,cfg.get("capture_times_seconds"))
    with (a.out/"summary.csv").open("w") as stream:
        columns=["game","status","scene_status","operator_finished","compatibility_pass","performance"]
        writer=csv.DictWriter(stream,fieldnames=columns)
        writer.writeheader()
        writer.writerow({k:result[k] for k in columns})
    write_json(a.out/"manifest.json",{"schema":1,"game":a.game,"backend":"browser-angle","status":status,
               "config":"config.json","summary":"summary.json","qa":"qa.json",
               "artifacts":[p.name for p in sorted(a.out.iterdir()) if p.is_file()]})
    print(json.dumps(result,indent=2))
    return 0 if finished and not crash["status"] else 1


if __name__=="__main__":
    sys.exit(main())
