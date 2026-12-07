"""Operator-reviewed Q03 interactions. No screenshot automatically proves gameplay."""
import hashlib
import json
import os
from pathlib import Path
import re
import time

from PIL import Image

HERE = Path(__file__).resolve().parent
SIZE = (540, 320)
ACTIONS = {
    "tap": {"tap", "target_box"},
    "swipe": {"swipe", "target_box", "duration_ms"},
    "text": {"text"}, "key": {"key"}, "home": set(), "reentry": set(),
    "sample": set(), "finish": set(), "refresh": set(),
}
KEYS = ("KEYCODE_ENTER", "KEYCODE_SPACE")
DIGITS = re.compile(r"[0-9]{1,19}")
STATE = re.compile(r"GAME_ADMISSION Q03_STATE (app|home|other) ([1-9][0-9]*)")
# A stalled mailbox must not silently retry an approved input. Reentry and
# sampling have much longer real guest work after the begin acknowledgement.
COMMAND_BEGIN_TIMEOUT_SECONDS=90
COMMAND_END_TIMEOUT_SECONDS={"sample":600,"reentry":300}
DEFAULT_COMMAND_END_TIMEOUT_SECONDS=120
HOME_MATCH = r'''
# Match exact normalized HOME component in dumpsys records (short or full).
q03_component_matches() {
    q03_match_pkg="${1%%/*}"
    q03_match_class="${1#*/}"
    case "$q03_match_class" in
        .*) q03_match_full="$q03_match_pkg$q03_match_class"; q03_match_short="$q03_match_class" ;;
        "$q03_match_pkg".*) q03_match_full="$q03_match_class"; q03_match_short=".${q03_match_class#"$q03_match_pkg."}" ;;
        *) q03_match_full="$q03_match_class"; q03_match_short="$q03_match_class" ;;
    esac
    q03_match_full="$q03_match_pkg/$q03_match_full"
    q03_match_short="$q03_match_pkg/$q03_match_short"
    case " $2 " in
        *" $q03_match_full}"*|*" $q03_match_full "*|*" $q03_match_short}"*|*" $q03_match_short "*) return 0 ;;
        *) return 1 ;;
    esac
}
'''


def sha(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def write_json(path, obj):
    temp = path.with_suffix(".tmp")
    temp.write_text(json.dumps(obj,indent=2)+"\n")
    temp.replace(path)


def approval(path, request, backend):
    """Bind every action to this exact screenshot, game, step and foreground."""
    try:
        value = json.loads(path.read_text())
    except (OSError, ValueError):
        return None
    if not isinstance(value,dict) or not isinstance(value.get("action"),str):
        return None
    action=value["action"]
    extras=ACTIONS.get(action)
    if extras is None or set(value)!=set(request)|extras|{"action","description"}:
        return None
    if any(value[k]!=v or type(value[k]) is not type(v) for k,v in request.items()):
        return None
    if not isinstance(value["description"],str) or not value["description"].strip():
        return None
    state=request["state"]
    browser=backend=="browser-angle"
    if action in ("finish","refresh"):
        return value
    if action in ("home","reentry","sample","text","key"):
        if browser or state!=("home" if action=="reentry" else "app"):
            return None
        if action=="text" and not (isinstance(value["text"],str) and DIGITS.fullmatch(value["text"])):
            return None
        if action=="key" and value["key"] not in KEYS:
            return None
        return value
    if state!="app" and not (browser and state=="home"):
        return None
    points=value[action]
    box=value["target_box"]
    n=2 if action=="tap" else 4
    if not (isinstance(points,list) and len(points)==n and isinstance(box,list) and len(box)==4):
        return None
    if any(type(v)!=int for v in points+box):
        return None
    w,h=request["guest_size"]
    x,y=points[:2];l,t,r,b=box
    if not (0<=l<=x<r<=w and 0<=t<=y<b<=h and r-l>=8 and b-t>=8):
        return None
    if action=="swipe":
        ex,ey=points[2:];duration=value["duration_ms"]
        if not (0<=ex<w and 0<=ey<h and (ex,ey)!=(x,y) and type(duration)==int and 100<=duration<=2000):
            return None
    return value


def command_line(step, action):
    """Serialize only recognized commands. Guest independently checks bounds/focus."""
    if type(step)!=int or not 0<=step<64:
        raise ValueError("Invalid scene step")
    kind=action.get("action")
    if kind in ("home","reentry","finish","sample"):
        payload=[]
    elif kind=="tap":
        payload=action["tap"]
    elif kind=="swipe":
        payload=action["swipe"]+[action["duration_ms"]]
    elif kind=="text" and DIGITS.fullmatch(str(action.get("text",""))):
        payload=[action["text"]]
    elif kind=="key" and action.get("key") in KEYS:
        payload=[action["key"]]
    else:
        raise ValueError("Unsupported native scene action")
    if kind in ("tap","swipe") and any(type(v)!=int for v in payload):
        raise ValueError("Invalid native scene coordinates")
    return " ".join(map(str,[step,kind,*payload]))+"\n"


def publish_command(mailbox,step,action):
    """Atomically publish one immutable slot; never replace a previously seen path.

    A live Native trial observed the repeated single-file rename mailbox stop
    delivering commands while the guest remained responsive. Avoid relying on
    hostfs cache revalidation across external inode replacements.
    """
    command=command_line(step,action)
    slot=mailbox.with_name(f"{mailbox.stem}.{step:02d}{mailbox.suffix}")
    pending=slot.with_suffix(".pending")
    with pending.open("x") as stream:
        stream.write(command)
        stream.flush()
        os.fsync(stream.fileno())
    try:
        # link fails if target already exists, unlike replace(). The complete
        # file is visible under its unique final name in one filesystem action.
        os.link(pending,slot)
    finally:
        pending.unlink()
    return slot


def reviewed_image(root,request):
    path=root/request["image"]
    try:
        with Image.open(path) as frame:
            frame.load()
            return frame.size==tuple(request["guest_size"]) and sha(path)==request["sha256"]
    except (OSError, ValueError):
        return False


def normalize_native_frame(raw,out):
    """Keep the original raw capture; accept only known exact window geometries.

    macOS Podish's native 540x320 window has a 32pt title bar in full window
    captures and may be captured at 2x Retina scale. Do not guess any geometry.
    """
    try:
        with Image.open(raw) as image:
            if image.size in (SIZE,(1080,640)):
                content=image
            elif image.size in ((540,352),(1080,704)):
                scale=image.width//540
                content=image.crop((0,32*scale,540*scale,352*scale))
            else:
                return False
            content.convert("RGB").resize(SIZE,Image.Resampling.NEAREST).save(out)
            return True
    except (OSError, ValueError):
        return False


def region_matches(before,after,box):
    with Image.open(before) as a, Image.open(after) as b:
        return a.size==b.size==SIZE and a.convert("RGB").crop(tuple(box)).tobytes()==b.convert("RGB").crop(tuple(box)).tobytes()


def latest_state(log):
    result=None
    for line in log.splitlines():
        match=STATE.fullmatch(line.strip())
        if match:
            result=(match[1],int(match[2]))
    return result


def lifecycle(log,package):
    """Require ordered, complete app callback evidence; no stale initial resume."""
    groups={"BASELINE":None,"BACKGROUND":None,"REENTRY":None}
    phase=None
    sequence=[]
    complete=[]
    events=re.compile(r"\bwm_on_(paused|stop|resume)_called\b")
    app=re.compile(r"(?<![\w.])"+re.escape(package)+r"[/.]")
    for line in log.splitlines():
        line=line.strip()
        match=STATE.fullmatch(line)
        if match:
            sequence.append(match[1])
            continue
        match=re.fullmatch(r"GAME_ADMISSION Q03_LIFECYCLE_(BASELINE|BACKGROUND|REENTRY)_(BEGIN|END)",line)
        if match:
            name,boundary=match.groups()
            if boundary=="BEGIN":
                phase=name
                groups[name]=set()
            elif phase==name:
                complete.append(name)
                phase=None
            continue
        if phase and events.search(line) and app.search(line):
            groups[phase].add(line)
    baseline=groups["BASELINE"] or set()
    background=(groups["BACKGROUND"] or set())-baseline
    reentry=(groups["REENTRY"] or set())-baseline-(groups["BACKGROUND"] or set())
    paused=any("wm_on_paused_called" in line for line in background)
    stopped=any("wm_on_stop_called" in line for line in background)
    resumed=any("wm_on_resume_called" in line for line in reentry)
    ordered=False
    if "app" in sequence:
        after=sequence[sequence.index("app")+1:]
        if "home" in after:
            ordered="app" in after[after.index("home")+1:]
    return {"foreground_home_foreground_observed":ordered,"pause_callback":paused,
            "stop_callback":stopped,"new_resume_callback":resumed,
            "pause_stop_and_reentry_evidenced":ordered and paused and stopped and resumed and complete==["BASELINE","BACKGROUND","REENTRY"]}


def guest_scene(backend,warmup,seconds,repeats,sampler,*,scheduled_home_heartbeat=None,
                scheduled_home_hold_seconds=30,sample_before_scheduled_home=False):
    if any(type(n)!=int for n in (warmup,seconds,repeats)) or not (1<=warmup<=60 and 1<=seconds<=60 and 1<=repeats<=3):
        raise ValueError("Q03 sampling bounds: warmup/sample 1..60 s, repeats 1..3")
    native=backend.startswith("native-")
    scheduled=scheduled_home_heartbeat is not None
    if type(sample_before_scheduled_home)!=bool or (sample_before_scheduled_home and not scheduled):
        raise ValueError("Pre-HOME sample requires an explicit scheduled Browser lifecycle")
    if scheduled and (backend!="browser-angle" or type(scheduled_home_heartbeat)!=int or
                      not 10<=scheduled_home_heartbeat<=240 or type(scheduled_home_hold_seconds)!=int or
                      not 10<=scheduled_home_hold_seconds<=90):
        raise ValueError("Scheduled HOME is Browser-only; heartbeat 10..240, hold 10..90 seconds")
    common=(HERE/"q03-scene.sh").read_text()
    native_commands=(HERE/"q03-native-command.sh").read_text() if native else ":"
    pre_home_sample=f"""q03_sampled=true
            emit Q03_SCHEDULED_PRE_HOME_SAMPLE_BEGIN
            q03_sample {warmup} {seconds} {repeats}
            q03_schedule_sample_rc=$?
            emit "Q03_SCHEDULED_PRE_HOME_SAMPLE_RC $q03_schedule_sample_rc"
            emit Q03_SCHEDULED_PRE_HOME_SAMPLE_END
            q03_activity_snapshot
            if [ "$q03_state" != app ]; then
                q03_scheduled_block pre_home_sample_focus_lost
                return
            fi""" if sample_before_scheduled_home else ":"
    schedule_helpers=(HERE/"q03-browser-scheduled-home.sh").read_text().replace(
        "@SCHEDULED_HEARTBEAT@",str(scheduled_home_heartbeat)).replace(
        "@SCHEDULED_HOLD@",str(scheduled_home_hold_seconds)).replace(
        "@SCHEDULED_PRE_HOME_SAMPLE@",pre_home_sample) if scheduled else ":"
    sample_gate=' && [ "$q03_schedule_status" = complete ]' if scheduled else ""
    auto_sample=":" if native or sample_before_scheduled_home else f"""if [ "$q03_reentered" = true ] && [ "$q03_lifecycle_valid" = true ] && [ "$q03_sampled" = false ]{sample_gate}; then
            q03_sampled=true
            emit Q03_REENTRY_SAMPLE_BEGIN
            q03_sample {warmup} {seconds} {repeats}
            emit Q03_REENTRY_SAMPLE_END
        fi"""
    return (sampler+"\n"+HOME_MATCH+"\n"+common.replace("@NATIVE_COMMANDS@",native_commands)
            .replace("@AUTO_SAMPLE@",auto_sample).replace("@SAMPLE@",f"q03_sample {warmup} {seconds} {repeats}")
            .replace("@SCHEDULED_LIFECYCLE_HELPERS@",schedule_helpers)
            .replace("@SCHEDULED_HOME_HOLD@","q03_scheduled_hold" if scheduled else "sleep 3")
            .replace("@SCHEDULED_LIFECYCLE_STEP@","q03_scheduled_step" if scheduled else ":"))


def inject_guest_scene(guest,backend,warmup,seconds,repeats,sampler,**kwargs):
    marker="timeout 15 dumpsys SurfaceFlinger --list"
    if guest.count(marker)!=1:
        raise ValueError("Guest admission source changed")
    return guest.replace(marker,guest_scene(backend,warmup,seconds,repeats,sampler,**kwargs)+"\n"+marker)


class NativeScene:
    """Live Native mailbox with current-frame reviews and real guest input."""
    def __init__(self,out,game,backend,mailbox):
        self.out=out
        self.game=game
        self.backend=backend
        self.mailbox=mailbox
        self.step=0
        self.request=None
        self.state=None
        self.actions=[]
        self.requests=[]
        self.pending=None
        self.pending_since=None
        self.pending_started=None
        self.transport_failure=None
        self.last_serial=0
        self.finished=False

    def record(self,action,result,**kwargs):
        self.actions.append({"request":self.request,"approval":action,"result":result,**kwargs})
        write_json(self.out/"scene-actions.json",self.actions)

    def hook(self,log,picture):
        # picture(name) returns the retained unmodified host window capture.
        if self.transport_failure:
            return
        state=latest_state(log)
        if self.pending is not None:
            step=self.pending
            kind=self.actions[-1]["approval"]["action"]
            begin=list(re.finditer(rf"^GAME_ADMISSION Q03_ACTION_BEGIN {step} {kind}$",log,re.M))
            end=list(re.finditer(rf"^GAME_ADMISSION Q03_ACTION_END {step} ([0-9]+)$",log,re.M))
            now=time.monotonic()
            if len(begin)>1 or len(end)>1 or (end and (not begin or end[0].start()<begin[0].end())):
                self.fail_transport("invalid_guest_ack_order",step,now)
                return
            if not begin:
                if now-self.pending_since>=COMMAND_BEGIN_TIMEOUT_SECONDS:
                    self.fail_transport("no_guest_begin",step,now)
                return
            if self.pending_started is None:
                self.pending_started=now
                self.actions[-1]["guest_begin_observed"]=True
                write_json(self.out/"scene-actions.json",self.actions)
            if not end:
                if now-self.pending_started>=COMMAND_END_TIMEOUT_SECONDS.get(kind,DEFAULT_COMMAND_END_TIMEOUT_SECONDS):
                    self.fail_transport("guest_begin_without_end",step,now)
                return
            rc=int(end[0][1])
            self.actions[-1]["guest_rc"]=rc
            write_json(self.out/"scene-actions.json",self.actions)
            self.pending=None
            self.pending_started=None
            self.pending_since=None
            if self.actions[-1]["approval"]["action"]=="finish" and rc==0:
                self.finished=True
        if not state or state[1]<=self.last_serial or self.finished:
            return
        if self.request and self.request["state"]!=state[0]:
            self.record(None,"focus_changed_no_action")
            self.step+=1
            self.request=None
        if self.step>=64 or state[0]=="other":
            return
        if self.request is None:
            raw=picture(f"scene-{self.step:02d}-raw.png")
            png=self.out/f"scene-{self.step:02d}.png"
            if not raw or not normalize_native_frame(raw,png):
                return
            self.request={"game":self.game["id"],"scene_id":self.game["scene"]["id"],
                          "step":self.step,"state":state[0],"image":png.name,
                          "sha256":sha(png),"guest_size":list(SIZE)}
            self.requests.append(self.request)
            write_json(self.out/"scene-qa.json",{"status":"needs_review","requests":self.requests,
                         "expected_checks":self.game["scene"].get("expected_checks",[])})
            write_json(self.out/f"scene-{self.step:02d}.request.json",self.request)
            print(f"QA_REQUEST scene-{self.step:02d}.request.json",flush=True)
            # Leave request active across fresh heartbeat serials in same state.
            return
        accepted=approval(self.out/f"scene-{self.step:02d}.approval.json",self.request,self.backend)
        if accepted is None or not reviewed_image(self.out,self.request):
            return
        kind=accepted["action"]
        if kind=="refresh":
            self.record(accepted,"operator_refresh_no_input")
        else:
            review_evidence={}
            if kind in ("tap","swipe"):
                raw=picture(f"scene-{self.step:02d}-before-action-raw.png")
                before=self.out/f"scene-{self.step:02d}-before-action.png"
                if not raw or not normalize_native_frame(raw,before):
                    return
                if not region_matches(self.out/self.request["image"],before,accepted["target_box"]):
                    self.record(accepted,"target_changed_no_touch",before=before.name,before_sha256=sha(before))
                    self.last_serial=state[1];self.step+=1;self.request=None
                    return
                review_evidence={"before":before.name,"before_sha256":sha(before)}
            slot=publish_command(self.mailbox,self.step,accepted)
            now=time.monotonic()
            self.record(accepted,"real_guest_command_sent",**review_evidence,
                        host_monotonic_seconds=round(now,3),
                        command_slot=slot.name,command_sha256=sha(slot))
            self.pending=self.step
            self.pending_since=now
        self.last_serial=state[1]
        self.step+=1
        self.request=None

    def fail_transport(self,stage,step,now):
        self.transport_failure={"stage":stage,"step":step,
                                "host_wait_seconds":round(now-self.pending_since,3),
                                "action_outcome":"UNCONFIRMED_NO_RETRY"}
        self.actions[-1]["transport_failure"]=self.transport_failure
        write_json(self.out/"scene-actions.json",self.actions)
