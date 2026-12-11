#!/usr/bin/env python3
"""Run the same normal GLSurfaceView APK with actual Browser canvas input."""
import argparse
import csv
import importlib.util
import json
from pathlib import Path
import re
import subprocess
import sys
import time

HERE=Path(__file__).resolve().parent
sys.path.insert(0,str(HERE.parent/"android/games"))
from browser_launch import browser
from browser_geometry import BROWSER_WIDTH, BROWSER_HEIGHT, BROWSER_SIZE, browser_guest_geometry
from run import digest, write_json
spec=importlib.util.spec_from_file_location("frame_lifecycle", HERE/"run-android-frame-lifecycle.py")
evidence=importlib.util.module_from_spec(spec)
spec.loader.exec_module(evidence)


def browser_guest():
    script=(HERE/"guest-frame-lifecycle.sh").read_text()
    script=script.replace("exec >> /podish-desktop/runner.log 2>&1","exec >/dev/kmsg 2>&1")
    script=script.replace('echo "FRAME_TRIAL $*"','echo "GAME_ADMISSION $*"')
    script=script.replace('fail() { emit "BLOCKED $*"; echo 1 > /podish-desktop/probe.exit; exit 1; }',
                          'fail() { emit "BLOCKED $*"; dump_app final; [ "$1" != PAUSE ] || home_state failed; emit DONE; exit 1; }')
    a=script.index("snapshot() {")
    b=script.index("\nemit PROBE_STARTED",a)
    script=script[:a]+'''dump_app() {
    emit "APP_LOG_BEGIN=$1"
    logs | while IFS= read -r line; do emit "APP $line"; done
    emit "APP_LOG_END=$1"
}
home_state() {
    # Diagnostics only; no state change or gate decision. Report the
    # dumpsys return code even if no matching state was returned.
    state="$(timeout 4 dumpsys window windows)"
    emit "HOME_STATE $1 window_rc=$?"
    printf '%s\\n' "$state" | grep -E 'mCurrentFocus|mFocusedApp' |
        head -8 | while IFS= read -r line; do emit "HOME_STATE $1 $line"; done
    state="$(timeout 4 dumpsys activity activities)"
    emit "HOME_STATE $1 activity_rc=$?"
    printf '%s\\n' "$state" | grep -E 'topResumedActivity|mResumedActivity|mPausingActivity|Hist #.*(frameprobe|launcher3)' |
        head -16 | while IFS= read -r line; do emit "HOME_STATE $1 $line"; done
}
snapshot() {
    stage="$1"
    dump_app "$stage"
    # Actual full framework layer details, bounded and limited to the
    # fresh synthetic package. No untrusted/real-user process data.
    timeout 15 dumpsys SurfaceFlinger | grep -F -A 12 -B 3 "$PACKAGE" | head -100 |
        while IFS= read -r line; do emit "SF_STATE $stage $line"; done
    timeout 10 dumpsys input | grep -Ei 'FocusedApplication|FocusedWindow|TouchStates|podish|frameprobe' |
        head -80 | while IFS= read -r line; do emit "INPUT_STATE $stage $line"; done
    timeout 8 dumpsys SurfaceFlinger --list |
        grep -F "SurfaceView[$PACKAGE/" | grep -F '(BLAST)' | head -4 |
        while IFS= read -r layer; do
            emit "LAYER $stage $layer"
            timeout 8 dumpsys SurfaceFlinger --latency "$layer" |
                while read -r desired actual ready; do
                    case "$desired:$actual:$ready" in *[!0-9:]*) continue ;; esac
                    [ -n "$actual" ] && [ -n "$ready" ] &&
                        emit "LATENCY $stage $desired $actual $ready"
                done
        done
    emit "CAPTURE_REQUEST=$stage"
    # Let the actual Browser host capture the held frame.
    sleep 10
}'''+script[b:]
    script=script.replace('timeout 8 input tap "$x" "$y" || fail TOUCH_COMMAND',
                          '# The Browser host sends one real canvas pointer at this reported current view target.')
    script=script.replace('wait_marker TOUCH_DOWN && wait_marker TOUCH_UP && wait_marker "PHASE_READY phase=2 frames=1" || fail TOUCH_DELIVERY',
                          '''# First test the actual Browser pointer. A separately labeled
# normal Android input control is allowed only if no event reached this
# same focused synthetic Activity.
delivered=false
for tick in $(seq 1 10); do
    evidence="$(logs)"
    if printf '%s\\n' "$evidence" | grep -F TOUCH_DOWN >/dev/null &&
       printf '%s\\n' "$evidence" | grep -F TOUCH_UP >/dev/null; then
        delivered=true
        break
    fi
    sleep 2
done
if $delivered; then
    emit TOUCH_CANVAS_DELIVERED
else
    emit TOUCH_CANVAS_UNDELIVERED
    timeout 10 dumpsys input | grep -Ei 'FocusedApplication|FocusedWindow|TouchStates|podish|frameprobe' |
        head -80 | while IFS= read -r line; do emit "INPUT_STATE after_canvas $line"; done
    # Never send another action if the first pointer partially arrived.
    printf '%s\\n' "$evidence" | grep -E 'TOUCH_DOWN|TOUCH_UP' && fail PARTIAL_CANVAS_TOUCH
    focus || fail CONTROL_FOCUS
    [ "$(wm size)" = 'Physical size: 540x320' ] || fail CONTROL_GEOMETRY
    latest="$(logs | grep -F TOUCH_TARGET | tail -1)"
    case "$latest" in "TOUCH_TARGET x=$x y=$y "*) ;; *) fail CONTROL_TARGET_CHANGED ;; esac
    emit TOUCH_GUEST_CONTROL_BEGIN
    timeout 8 input tap "$x" "$y" || fail GUEST_TOUCH_COMMAND
    wait_marker TOUCH_DOWN && wait_marker TOUCH_UP || fail GUEST_TOUCH_DELIVERY
    emit TOUCH_GUEST_CONTROL_DELIVERED
fi
wait_marker "PHASE_READY phase=2 frames=1" || fail TOUCH_FRAME''')
    # Retain actual tagged callbacks continuously, independently of finite
    # logcat snapshots. The guest wait_marker/PAUSE/COMPLETE gates are unchanged.
    launch='timeout 180 am start -W --user 0 -n "$ACTIVITY"'
    script=script.replace(launch,'''emit APP_STREAM_BEGIN
timeout 740 logcat -b main -v brief -s PodishFrameProbe:V &
probe_logger_pid=$!
trap 'kill "$probe_logger_pid" 2>/dev/null || :' EXIT
'''+launch,1)
    script=script.replace('focus || fail PRE_HOME_FOCUS\ntimeout 8 input keyevent KEYCODE_HOME || fail HOME',
                          '''emit HOME_STATE_PRE_BEGIN
focus || fail PRE_HOME_FOCUS
emit HOME_STATE_PRE_END
emit HOME_COMMAND_BEGIN
timeout 8 input keyevent KEYCODE_HOME || fail HOME
emit HOME_COMMAND_RETURNED
home_state after &
home_state_pid=$!''')
    script=script.replace('|| fail PAUSE\nsleep 3','|| fail PAUSE\nwait "$home_state_pid"\nsleep 3')
    script=script.replace("logs > /podish-desktop/final-app.log\nemit COMPLETE\necho 0 > /podish-desktop/probe.exit",
                          "dump_app final\nemit COMPLETE\nemit DONE")
    return browser_guest_geometry(script)


def instrument_display(root,cfg):
    # Test-only copy, never production assets. Log actual queue submit and
    # completion without altering the normal guest fence retirement.
    path=root/"angle-webgpu-display.mjs"
    original=digest(path)
    source=path.read_text()
    marker="    let hasPresented = false;"
    submit="            device.queue.submit([commands.finish()]);"
    if source.count(marker)!=1 or source.count(submit)!=1:
        raise ValueError("Display source changed; review the diagnostic hook")
    source=source.replace(marker,marker+"\n    let probeDisplaySequence = 0;")
    source=source.replace(submit,submit+'''
            const probeSequence = ++probeDisplaySequence;
            console.info(`FRAME_DISPLAY_SUBMIT ${probeSequence} ${id} ${buffer.width} ${buffer.height} ${performance.now()}`);
            device.queue.onSubmittedWorkDone().then(
                () => console.info(`FRAME_DISPLAY_COMPLETE ${probeSequence} ${performance.now()}`),
                () => console.warn(`FRAME_DISPLAY_ERROR ${probeSequence}`));''')
    path.write_text(source)
    for suffix in (".br",".gz"):
        path.with_name(path.name+suffix).unlink(missing_ok=True)
    cfg["test_display_instrumentation"]={"before_sha256":original,"after_sha256":digest(path),
        "clock":"WebGPU worker performance.now milliseconds",
        "scope":"whole display client target submissions/completions, not unique app frames"}


def stage_app_logs(markers):
    logs={}
    stage=None
    for line in markers:
        match=re.fullmatch(r"GAME_ADMISSION APP_LOG_BEGIN=(\w+)",line)
        if match:
            stage=match[1]; logs[stage]=[]
        elif line.startswith("GAME_ADMISSION APP_LOG_END="):
            stage=None
        elif stage and line.startswith("GAME_ADMISSION APP "):
            logs[stage].append(line.removeprefix("GAME_ADMISSION APP "))
    return {key:"\n".join(value)+"\n" for key,value in logs.items()}


def combine_app_logs(app_logs, actual_tagged):
    # logcat is a finite buffer. A later empty snapshot must not erase
    # earlier real stage evidence. Deduplicate exact timestamped messages,
    # retaining different attempts/frames that have distinct timestamps.
    events={}
    for text in [actual_tagged,*app_logs.values()]:
        for line in text.splitlines():
            match=re.search(r" ns=(\d+)$",line)
            if match:
                events[line]=int(match[1])
    return "\n".join(sorted(events,key=events.get))+"\n"


def phase3_view(markers):
    """Read the current resumed SurfaceView from pre-capture input diagnostics.

    The APK reports TOUCH_TARGET only on layout changes, and the finite
    logcat snapshot may lose that event. Even the continuous app stream
    cannot prove that an earlier screen location still holds after HOME.
    Use the actual phase3 BLAST input frame, not a cached layout or pixels
    searched for the expected color.
    """
    start="GAME_ADMISSION APP_LOG_END=phase3"
    end="GAME_ADMISSION CAPTURE_REQUEST=phase3"
    if markers.count(start)!=1 or markers.count(end)!=1:
        return None, {"reason":"Missing or ambiguous phase3 capture diagnostics"}
    begin,finish=markers.index(start),markers.index(end)
    prefix="GAME_ADMISSION INPUT_STATE phase3 "
    layer=f"SurfaceView[{evidence.PKG}/{evidence.ACTIVITY}](BLAST)#"
    candidates=[line for line in markers[begin+1:finish]
                if line.startswith(prefix) and f"name='{layer}" in line]
    source={"source":"phase3 dumpsys input BLAST frame","observations":candidates}
    if len(candidates)!=1:
        return None, {**source,"reason":"Expected exactly one current probe SurfaceView"}
    match=re.fullmatch(
        re.escape(prefix)+r"\s*\d+: name='"+re.escape(layer)+r"(\d+)', id=(\d+), "
        r"displayId=0, inputConfig=NO_INPUT_CHANNEL, alpha=1\.0+, "
        r"frame=\[(-?\d+),(-?\d+)\]\[(-?\d+),(-?\d+)\], globalScale=1\.0+(?:,.*)?",
        candidates[0])
    if not match or match[1]!=match[2]:
        return None, {**source,"reason":"Invalid current SurfaceView input metadata"}
    left,top,right,bottom=map(int,match.groups()[2:])
    view=(left,top,right-left,bottom-top)
    if not evidence.valid_view(view, BROWSER_SIZE):
        return None, {**source,"reason":"Invalid current SurfaceView bounds","view":view}
    return view, source


def check_captures(out,captures,app_logs,markers):
    for stage,phase,seq in (("phase1",1,60),("touch",2,1),("phase3",3,60)):
        if stage not in captures:
            continue
        if stage=="phase3":
            view,source=phase3_view(markers)
        else:
            targets=re.findall(r"^TOUCH_TARGET x=\d+ y=\d+ view=(-?\d+),(-?\d+),(-?\d+),(-?\d+)(?: ns=\d+)?$",
                               app_logs.get(stage,""),re.M)
            view=tuple(map(int,targets[-1])) if targets else None
            source={"source":f"{stage} app log TOUCH_TARGET"}
        captures[stage]["geometry"]=source
        captures[stage]["pixel_qa"]=evidence.check_picture(out/captures[stage]["path"],view,phase,seq, display_size=BROWSER_SIZE, exact_canvas=True)


def main():
    p=argparse.ArgumentParser(description=__doc__)
    for name in ("out","native-probe-out","wwwroot","base-image","chrome"):
        p.add_argument("--"+name,type=lambda s:Path(s).expanduser().resolve(),required=True)
    a=p.parse_args()
    if a.out.is_relative_to(HERE.parents[1]):
        p.error("Use an external artifact directory")
    a.out.mkdir(parents=True)
    # Use the exact locally generated signed APK from the Native trial.
    config=json.loads((a.native_probe_out/"config.json").read_text())
    a.apk=a.native_probe_out/"frame-probe.apk"
    if digest(a.apk)!=config["apk_sha256"]:
        p.error("Native probe APK hash changed")
    a.timeout=None; a.dismiss_system_dialog=False
    captures={}; clicked=False
    def hook(page,canvas,markers,images,captured_at,cfg,started):
        nonlocal clicked
        for stage in evidence.STAGES:
            if stage not in captures and f"GAME_ADMISSION CAPTURE_REQUEST={stage}" in markers:
                filename=stage+".png"; target=a.out/filename
                canvas.screenshot(path=str(target),timeout=10000)
                images.append(target); captured_at[filename]=round(time.monotonic()-started,3)
                captures[stage]={"path":filename,"sha256":digest(target),"host_elapsed_seconds":captured_at[filename]}
        if not clicked:
            for line in markers:
                m=re.fullmatch(r"GAME_ADMISSION TOUCH_BEGIN (\d+) (\d+)",line)
                if not m: continue
                clicked=True
                x,y=map(int,m.groups())
                box=canvas.bounding_box()
                if not box or not (0<=x<BROWSER_WIDTH and 0<=y<BROWSER_HEIGHT):
                    cfg["touch_rejected"]="Missing actual canvas bounds or invalid guest target"
                    break
                canvas.click(position={"x":x*box["width"]/BROWSER_WIDTH,"y":y*box["height"]/BROWSER_HEIGHT},timeout=10000)
                cfg["touch"]={"guest":[x,y],"source":"actual Browser canvas single pointer",
                    "host_elapsed_seconds":round(time.monotonic()-started,3)}
                break
    cfg={"backend":"browser-angle","apk_sha256":digest(a.apk),"same_apk_as":str(a.native_probe_out),
         "diagnostic_only":True,
         "guest_lifecycle_observation":"continuous tagged app log and bounded HOME state diagnostics; guest lifecycle gates unchanged"}
    log,images=browser(a,{"id":"frame-lifecycle"},a.out,cfg,browser_guest(),
                       probe_prepare=instrument_display,probe_hook=hook,app_seconds=720)
    markers=log.splitlines()
    app_logs=stage_app_logs(markers)
    for stage,value in app_logs.items():
        (a.out/(stage+"-app.log")).write_text(value)
    actual_tagged="\n".join(m.group(1) for m in re.finditer(r"^I/PodishFrameProbe\(\s*\d+\): (.*)$",log,re.M))
    (a.out/"live-app.log").write_text(actual_tagged+"\n")
    app=combine_app_logs(app_logs,actual_tagged)
    (a.out/"app-extracted.log").write_text(app)
    rows=evidence.decoded_frames(app)
    with (a.out/"app-frame-readback.csv").open("w") as f:
        w=csv.writer(f); w.writerow(["phase","seq","monotonic_ns","r","g","b"]); w.writerows(rows)
    counts=evidence.evaluate_frames(rows)
    check_captures(a.out,captures,app_logs,markers)
    histories={}
    with (a.out/"surface-latency.csv").open("w") as f:
        w=csv.writer(f);w.writerow(["stage","desired_ns","actual_present_ns","ready_ns"])
        for line in markers:
            m=re.fullmatch(r"GAME_ADMISSION LATENCY (\w+) (\d+) (\d+) (\d+)",line)
            if not m: continue
            stage,d,a1,r=m.groups();w.writerow([stage,d,a1,r])
            h=histories.setdefault(stage,{"rows":0,"desired_rows":0,"actual_present_rows":0,"ready_rows":0})
            h["rows"]+=1
            for key,val in (("desired_rows",d),("actual_present_rows",a1),("ready_rows",r)):
                h[key]+=0<int(val)<9223372036854775807
    submits=set();completes=set()
    with (a.out/"display-gpu-events.csv").open("w") as f:
        w=csv.writer(f);w.writerow(["event","sequence","buffer_id","width","height","worker_ms"])
        for line in (a.out/"console.log").read_text(errors="replace").splitlines():
            m=re.search(r"FRAME_DISPLAY_SUBMIT (\d+) (\d+) (\d+) (\d+) ([\d.]+)",line)
            if m:
                submits.add(m[1]);w.writerow(["submit",*m.groups()])
            m=re.search(r"FRAME_DISPLAY_COMPLETE (\d+) ([\d.]+)",line)
            if m:
                completes.add(m[1]);w.writerow(["complete",m[1],"","","",m[2]])
    lifecycle=all(m in app for m in ("TOUCH_DOWN","TOUCH_UP","LIFECYCLE PAUSED phase=2","LIFECYCLE STOP phase=2",
                 "LIFECYCLE RESUME phase=3","BACK_EXIT","LIFECYCLE DESTROY phase=3"))
    complete="GAME_ADMISSION COMPLETE" in markers and "GAME_ADMISSION DONE" in markers
    producer=all(v["consecutive"] and v["strict_monotonic"] for v in counts.values())
    pixels=all(captures.get(s,{}).get("pixel_qa",{}).get("status")=="PASS" for s in ("phase1","touch","phase3"))
    canvas_delivered="GAME_ADMISSION TOUCH_CANVAS_DELIVERED" in markers
    guest_control="GAME_ADMISSION TOUCH_GUEST_CONTROL_DELIVERED" in markers
    status="PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS" if complete and producer and lifecycle and pixels and canvas_delivered else "BLOCKED_OR_FAILED"
    report={"status":status,"guest_complete":complete,"producer":counts,"lifecycle":lifecycle,"captures":captures,
            "input":{"canvas_delivered":canvas_delivered,"guest_control_delivered":guest_control},
            "display":{"submitted":len(submits),"completed":len(completes&submits),"scope":"whole-display queue, not distinct app frames"},
            "surface_history":histories,"continuous_presented_frames":"NOT_ESTABLISHED","gameplay":False,"performance":"N/A"}
    write_json(a.out/"config.json",cfg);write_json(a.out/"summary.json",report);print(report)
    return 0 if status.endswith("_PASS") else 1


if __name__=="__main__":
    sys.exit(main())
