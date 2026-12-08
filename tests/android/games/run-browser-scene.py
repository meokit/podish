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
import q03_scene
from browser_geometry import BROWSER_WIDTH, BROWSER_HEIGHT, BROWSER_SIZE, browser_guest_geometry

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
    extra={"action","description"} if action in ("finish","refresh") else {"action","description","tap","target_box"}
    if {k:v for k,v in value.items() if k not in extra}!=request or not isinstance(value.get("description"),str):
        return None
    if action in ("finish","refresh"):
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
        if first.size!=second.size or first.size!=BROWSER_SIZE: return False
        return first.convert("RGB").crop(tuple(box)).tobytes()==second.convert("RGB").crop(tuple(box)).tobytes()


def scene_step_limit(q03,requested=None):
    """Bound review actions while allowing an explicit longer game scene."""
    if requested is None:
        return 64 if q03 else 16
    if type(requested)!=int or not 1<=requested<=64:
        raise ValueError("Scene step limit must be 1..64")
    return requested


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--game",choices=[g["id"] for g in CATALOG["games"] if g.get("sha256") and g.get("renderer_modes")==["gles"]],required=True)
    p.add_argument("--q03",action="store_true",help="Reviewed real game actions, observed HOME/reentry and per-app present sampling")
    p.add_argument("--q03-warmup-seconds",type=int,default=CATALOG["defaults"]["warmup_seconds"])
    p.add_argument("--q03-sample-seconds",type=int,default=CATALOG["defaults"]["sample_seconds"])
    p.add_argument("--q03-repeats",type=int,default=CATALOG["defaults"]["repeats"])
    p.add_argument("--q03-scheduled-home-heartbeat",type=int,
                   help="Explicit Browser diagnostic: real guest KEYCODE_HOME at this scene heartbeat (10..240), then guarded shell reentry; verify gameplay beforehand or finish")
    p.add_argument("--q03-scheduled-home-hold-seconds",type=int,
                   help="With scheduled HOME only: hold actual HOME screen for 10..90 guest seconds (default 30)")
    p.add_argument("--q03-sample-before-scheduled-home",action="store_true",
                   help="With scheduled HOME only: collect once on independently reviewed gameplay before real guest HOME/reentry, not after")
    p.add_argument("--cts-immersive-confirmed",action="store_true",
                   help="Disposable guest only: CTS pre-confirmation of one-time fullscreen tutorial")
    p.add_argument("--scene-max-steps",type=int,
                   help="Explicit bounded review action limit 1..64 (default 16, or 64 for Q03)")
    for n in ("out","apk","build-tools","wwwroot","base-image","chrome"):
        p.add_argument("--"+n,type=lambda s:Path(s).expanduser().resolve(),required=True)
    a=p.parse_args()
    if a.out.is_relative_to(REPO): p.error("Use new external artifacts")
    if a.q03 and a.game not in ("shattered","unciv"):
        p.error("--q03 supports only Shattered and Unciv")
    if not (1<=a.q03_warmup_seconds<=60 and 1<=a.q03_sample_seconds<=60 and 1<=a.q03_repeats<=3):
        p.error("Q03 bounds: warmup/sample 1..60 seconds and repeats 1..3")
    if a.q03_scheduled_home_heartbeat is not None and (not a.q03 or not 10<=a.q03_scheduled_home_heartbeat<=240):
        p.error("Scheduled HOME requires --q03 and heartbeat 10..240")
    if a.q03_scheduled_home_hold_seconds is not None and (a.q03_scheduled_home_heartbeat is None or not 10<=a.q03_scheduled_home_hold_seconds<=90):
        p.error("Scheduled HOME hold requires a scheduled heartbeat and 10..90 seconds")
    if a.q03_sample_before_scheduled_home and a.q03_scheduled_home_heartbeat is None:
        p.error("Pre-HOME sample requires --q03-scheduled-home-heartbeat")
    try:
        step_limit=scene_step_limit(a.q03,a.scene_max_steps)
    except ValueError as error:
        p.error(str(error))
    home_hold=a.q03_scheduled_home_hold_seconds or 30
    a.out.mkdir(parents=True)
    game=next(g for g in CATALOG["games"] if g["id"]==a.game)
    inspect_apk(a.apk,game,a.build_tools,a.out)
    a.timeout=None;a.dismiss_system_dialog=True
    cfg={"backend":"browser-angle","game":game,"apk_sha256":digest(a.apk),
         "git":subprocess.check_output(["git","rev-parse","HEAD"],text=True,cwd=REPO).strip(),
         "trial":"operator_reviewed_game_scene_smoke","performance":"N/A","scene_max_steps":step_limit,
         "cts_immersive_confirmed":a.cts_immersive_confirmed}
    if a.cts_immersive_confirmed:
        cfg["cts_immersive_reference"]="https://android.googlesource.com/platform/cts.git/+/0c55e5e18e604b0b890dc73e2d63a0cd6f2b1159%5E%21/"
        cfg["cts_immersive_scope"]="user 0 in disposable Browser guest, only immersive_mode_confirmations"
    guest=guest_script(game,"browser-angle",True,0,cts_immersive_confirmed=a.cts_immersive_confirmed)
    if a.q03:
        from surface_latency import q03_guest_script
        guest=q03_scene.inject_guest_scene(guest,"browser-angle",a.q03_warmup_seconds,a.q03_sample_seconds,a.q03_repeats,q03_guest_script(a.out),
               scheduled_home_heartbeat=a.q03_scheduled_home_heartbeat,scheduled_home_hold_seconds=home_hold,
               sample_before_scheduled_home=a.q03_sample_before_scheduled_home)
        cfg.update(trial="operator_reviewed_q03_gameplay",q03_requested={"warmup_seconds":a.q03_warmup_seconds,
                   "sample_seconds":a.q03_sample_seconds,"repeats":a.q03_repeats},
                   q03_sample_trigger="guest observed HOME->game reentry; capture and review actual state; never count unreviewed scene")
        cfg["q03_lifecycle_input"]={"mode":"canvas_navigation"} if a.q03_scheduled_home_heartbeat is None else {
            "mode":"predeclared_guest_shell_lifecycle","heartbeat":a.q03_scheduled_home_heartbeat,
            "hold_guest_seconds":home_hold,"operator_must_review_gameplay_before_trigger":True,
            "gui_gameplay_input_remains_canvas":True,
            "sample_order":"before_home" if a.q03_sample_before_scheduled_home else "after_reentry"}
        if a.q03_sample_before_scheduled_home:
            cfg["q03_sample_trigger"]="predeclared heartbeat on foreground app before scheduled HOME; independent gameplay/presample PNG review required"
    else:
        marker="echo 'GAME_ADMISSION CAPTURE_ON_HOST'"
        if guest.count(marker)!=1: raise ValueError("Guest admission source changed")
        guest=guest.replace(marker,SCENE_WAIT+marker)
    marker="    emit ACTIVITY_EVIDENCE_END"
    if guest.count(marker)!=1: raise ValueError("Guest activity observation changed")
    guest=guest.replace(marker,marker+"\n"+MODAL_WAIT)
    step=0;request=None;last_focus=None;focus_seen_at=0;actions=[];requests=[];finished=False;next_capture=0;modal_sent=False
    scheduled_transition_seen=False
    def hook(page,canvas,markers,images,captured_at,config,started):
        nonlocal step,request,last_focus,focus_seen_at,finished,next_capture,modal_sent,scheduled_transition_seen
        now=time.monotonic()
        q03_state=q03_scene.latest_state("\n".join(markers)) if a.q03 else None
        focus=str(q03_state) if q03_state else next((x for x in reversed(markers) if re.fullmatch(r"GAME_ADMISSION SCENE_(READY|NOT_FOCUSED|MODAL_READY) \d+",x)),None)
        if focus!=last_focus:
            last_focus=focus;focus_seen_at=now
        def picture(name):
            path=a.out/name;canvas.screenshot(path=str(path),timeout=10000)
            images.append(path);captured_at[path.name]=round(time.monotonic()-started,3)
            return path
        if a.q03_scheduled_home_heartbeat is not None:
            pre_sample_begin="GAME_ADMISSION Q03_SCHEDULED_PRE_HOME_SAMPLE_BEGIN" in markers
            pre_sample_end="GAME_ADMISSION Q03_SCHEDULED_PRE_HOME_SAMPLE_END" in markers
            scheduled_begin=pre_sample_begin or any(m.startswith("GAME_ADMISSION Q03_SCHEDULED_HOME_BEGIN ") for m in markers)
            scheduled_block=next((m for m in markers if m.startswith("GAME_ADMISSION Q03_SCHEDULED_BLOCKED ")),None)
            schedule_complete="GAME_ADMISSION Q03_SCHEDULED_COMPLETE" in markers
            if (scheduled_begin or scheduled_block) and not scheduled_transition_seen:
                scheduled_transition_seen=True
                if request:
                    # A request from before the autonomous scheduled transition
                    # cannot approve a touch on a post-transition screen.
                    actions.append({"request":request,"result":"scheduled_lifecycle_started_no_touch"})
                    write_json(a.out/"scene-actions.json",actions)
                    step+=1;request=None
            if scheduled_block:
                config["scene_stop_reason"]=scheduled_block
                if "GAME_ADMISSION Q03_SCHEDULED_REENTRY_BEGIN" in markers:
                    picture("q03-scheduled-reentry-failed.png")
                return True
            if scheduled_begin and not schedule_complete:
                # The predeclared lifecycle runs only on the guest shell.
                # No additional Browser pointer action may interfere.
                if (pre_sample_begin and not pre_sample_end and
                    not any(m.startswith("GAME_ADMISSION Q03_PRESENT_WINDOW ") for m in markers) and
                    not (a.out/"q03-pre-home-sample-warmup.png").exists()):
                    picture("q03-pre-home-sample-warmup.png")
                elif (q03_state and q03_state[0]=="home" and
                    any(m.startswith("GAME_ADMISSION Q03_SCHEDULED_HOME_HOLD_BEGIN ") for m in markers) and
                    "GAME_ADMISSION Q03_SCHEDULED_HOME_HOLD_END" not in markers and
                    not (a.out/"q03-scheduled-home.png").exists()):
                    picture("q03-scheduled-home.png")
                return False
            if (schedule_complete and a.q03_sample_before_scheduled_home and
                not (a.out/"q03-scheduled-reentry.png").exists()):
                # No post-reentry sample in pre-HOME mode, so this capture
                # cannot interfere with a timing window.
                picture("q03-scheduled-reentry.png")
            if (not scheduled_begin and q03_state==("app",a.q03_scheduled_home_heartbeat-1) and
                not (a.out/"q03-scheduled-pre-home.png").exists()):
                # Candidate pre-HOME screenshot; actual contents still need
                # review. This must not be treated as automatic gameplay QA.
                picture("q03-scheduled-pre-home.png")
        if a.q03 and "GAME_ADMISSION Q03_REENTRY_SAMPLE_BEGIN" in markers and "GAME_ADMISSION Q03_REENTRY_SAMPLE_END" not in markers:
            # The warmup is outside measurement; never deliberately take
            # a screenshot after observing a timed window begin.
            if not any(m.startswith("GAME_ADMISSION Q03_PRESENT_WINDOW ") for m in markers) and not (a.out/"q03-reentry-warmup.png").exists():
                picture("q03-reentry-warmup.png")
            return False
        if not focus or now-focus_seen_at>12 or now<next_capture:
            return False
        current_status=classify("\n".join(markers),game["package"])
        xml_path=a.out/"system-modal.xml"
        no_mechanical_target=("GAME_ADMISSION SYSTEM_MODAL_XML_UNAVAILABLE" in markers or
                              (xml_path.is_file() and immersive_ok_target(xml_path.read_text(),*BROWSER_SIZE) is None))
        modal=("SCENE_MODAL_READY" in focus and no_mechanical_target and
               current_status=="BLOCKED_AT_SYSTEM_DIALOG")
        normal=((q03_state is not None and q03_state[0] in ("app","home")) if a.q03 else "SCENE_READY" in focus) and current_status=="ADMISSION_ONLY"
        if not modal and not normal:
            if a.q03 and q03_state and q03_state[0]=="other" and request:
                actions.append({"request":request,"result":"focus_scene_changed_no_touch"})
                write_json(a.out/"scene-actions.json",actions)
                step+=1;request=None
            return False
        if modal and modal_sent:
            return False
        scene_id="immersive_confirmation" if modal else game["scene"]["id"]
        if request is not None and (request["scene_id"]!=scene_id or
            (a.q03 and not modal and request.get("state")!=q03_state[0])):
            actions.append({"request":request,"result":"focus_scene_changed_no_touch"})
            step+=1;request=None
        if request is None:
            if step>=step_limit:
                config["scene_stop_reason"]="bounded step limit";return True
            path=picture(f"scene-{step:02d}.png")
            with Image.open(path) as image:
                if image.size!=BROWSER_SIZE:
                    config["scene_stop_reason"]="observed screenshot geometry differs";return True
            request={"game":game["id"],"scene_id":scene_id,"step":step,
                     "image":path.name,"sha256":digest(path),"guest_size":list(BROWSER_SIZE)}
            if a.q03 and not modal:
                request["state"]=q03_state[0]
            requests.append(request)
            write_json(a.out/"scene-qa.json",{"status":"needs_review","requests":requests,
                       "expected_checks":game["scene"].get("expected_checks",[])})
            write_json(a.out/f"scene-{step:02d}.request.json",request)
            print(f"QA_REQUEST scene-{step:02d}.request.json",flush=True)
            return False
        accepted=(q03_scene.approval(a.out/f"scene-{step:02d}.approval.json",request,"browser-angle")
                  if a.q03 and not modal else approval(a.out/f"scene-{step:02d}.approval.json",request))
        if accepted is None or not q03_scene.reviewed_image(a.out,request): return False
        if accepted["action"]=="refresh":
            actions.append({"request":request,"approval":accepted,"result":"operator_refresh_no_input"})
            step+=1;request=None;return False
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
        if accepted["action"]=="tap":
            x,y=accepted["tap"]
            canvas.click(position={"x":x*box["width"]/BROWSER_WIDTH,"y":y*box["height"]/BROWSER_HEIGHT},timeout=10000)
        else:
            x,y,ex,ey=accepted["swipe"]
            def point(px,py):
                return (box["x"]+px*box["width"]/BROWSER_WIDTH,box["y"]+py*box["height"]/BROWSER_HEIGHT)
            page.mouse.move(*point(x,y))
            page.mouse.down()
            try:
                for i in range(1,11):
                    page.mouse.move(*point(x+(ex-x)*i/10,y+(ey-y)*i/10))
                    page.wait_for_timeout(accepted["duration_ms"]/10)
            finally:
                page.mouse.up()
        if modal:
            modal_sent=True
        actions.append({"request":request,"approval":accepted,"result":"real_canvas_"+("swipe" if accepted["action"]=="swipe" else "touch")+"_sent",
                        "before":before.name,"before_sha256":digest(before),
                        "host_elapsed_seconds":round(time.monotonic()-started,3)})
        write_json(a.out/"scene-actions.json",actions)
        step+=1;request=None;next_capture=time.monotonic()+3
        return False
    log,images=browser(a,game,a.out,cfg,browser_guest_geometry(guest),probe_hook=hook,app_seconds=1800 if a.q03 else 720)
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
    if a.q03:
        from surface_latency import save_q03
        result["q03_lifecycle"]=q03_scene.lifecycle(log,game["package"])
        result["q03_lifecycle_input"]=cfg["q03_lifecycle_input"]
        if a.q03_scheduled_home_heartbeat is not None:
            result["q03_scheduled_lifecycle_markers"]=[line for line in log.splitlines()
                if line.startswith("GAME_ADMISSION Q03_SCHEDULED_")]
        result["performance"]=save_q03(a.out/"guest-markers.log",a.out,game["package"],game["activity"],30)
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
