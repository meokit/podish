#!/usr/bin/env python3
"""Actual Android GLSurfaceView producer/lifecycle, not a benchmark or game."""
import argparse
import csv
import os
from pathlib import Path
import re
import subprocess
import sys
import time

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "android/games"))
from native_launch import prepare, command, validate_framework_overlay
from run import stop, read, write_json, digest, native_window_capture, valid_png
from android_probe_apk import build_probe

PKG = "org.podish.tests.frameprobe"
ACTIVITY = PKG + ".AndroidFrameLifecycleProbe"
STAGES = ("phase1", "touch", "background", "phase3")
LIMITS = {1:60, 2:1, 3:60}
DISPLAY_SIZE = (540, 320)
VIEW_SIZE = (257, 193)
FRAME_RE = re.compile(r"^FRAME phase=(\d+) seq=(\d+) rgb=(\d+),(\d+),(\d+) expected=(\d+),(\d+),(\d+) ns=(\d+)$", re.M)
SYSTEMUI = "com.android.systemui"
HEALTH_CHECKPOINTS = ("boot", *STAGES, "final")


def native_guest():
    # The Browser runner uses the shared, unmodified guest script. These
    # additional observations are specific to the Native framework gate.
    script = (HERE/"guest-frame-lifecycle.sh").read_text()
    script = script.replace('fail() { emit "BLOCKED $*";',
                            'fail() { collect_anr; emit "BLOCKED $*";')
    script = script.replace("logs() {", r'''# Read-only evidence from the actual fresh guest.
systemui_pid() {
    # Android pidof depends on procfs cmdline support, which can be
    # incomplete in this guest. Use exact process names, then actual
    # ActivityManager ProcessRecords as a fallback (no inferred PID).
    pid="$(timeout 5 ps -A -o PID,NAME | awk '$2 == "com.android.systemui" {print $1}')"
    if [ -z "$pid" ]; then
        timeout 8 dumpsys activity processes com.android.systemui > "/podish-desktop/$1-systemui-processes.txt"
        pid="$(awk '
            /\*(APP|PERS)\*/ {
                for (i=1; i<=NF; i++) if ($i ~ /^[1-9][0-9]*:com\.android\.systemui\//) {
                    sub(/:.*/, "", $i); print $i
                }
            }' "/podish-desktop/$1-systemui-processes.txt" | sort -u)"
    fi
    emit "SYSTEMUI_PID $1 $(printf '%s' "$pid" | tr '\n' ' ')"
    emit "LOGCAT_STATE $1 $(getprop init.svc.podish_logcat)"
}
collect_anr() {
    mkdir -p /podish-desktop/anr
    for trace in $(ls -t /data/anr/anr_* 2>/dev/null | head -5); do
        timeout 5 cp "$trace" /podish-desktop/anr/ || emit "ANR_COPY_FAILED $trace"
    done
}
logs() {''')
    script = script.replace("    stage=\"$1\"\n", '    stage="$1"\n    systemui_pid "$stage"\n')
    script = script.replace("$ready || fail BOOT\n", "$ready || fail BOOT\nsystemui_pid boot\n")
    script = script.replace("emit COMPLETE\n", "systemui_pid final\ncollect_anr\nemit COMPLETE\n")
    return script


def systemui_health(runner, logcat):
    """Require positive PID continuity plus absence of actual failure events."""
    pids = {}
    logcat_states = {}
    for stage in HEALTH_CHECKPOINTS:
        observations = re.findall(rf"^FRAME_TRIAL SYSTEMUI_PID {stage} (.*)$", runner, re.M)
        pids[stage] = (int(observations[0]) if len(observations) == 1
                       and re.fullmatch(r"[1-9][0-9]*", observations[0]) else None)
        states = re.findall(rf"^FRAME_TRIAL LOGCAT_STATE {stage} (.*)$", runner, re.M)
        logcat_states[stage] = states[0] if len(states) == 1 else None
    failures = []
    starts = []
    for line in logcat.splitlines():
        if re.search(r"\bam_proc_start\(\s*\d+\): \[\d+,\d+,\d+,com\.android\.systemui,", line):
            starts.append(line)
        elif SYSTEMUI in line and (
            re.search(r"\bam_(?:anr|kill|proc_died|crash)\s*\(\s*\d+\): \[\d+,\d+,com\.android\.systemui,", line)
            or "Process com.android.systemui (pid " in line and "has died" in line
            or "binderDied" in line
        ):
            failures.append(line)
        elif ("KeyguardServiceDelegate" in line and "onServiceDisconnected" in line
              or "KeyguardServiceWrapper" in line and "DeadObjectException" in line):
            failures.append(line)
    # A missing or incomplete log isn't proof of health; establish an actual
    # system process start and nonempty checkpoint PIDs throughout the test.
    continuous = None not in pids.values() and len(set(pids.values())) == 1
    expected_start = any(re.search(rf"\[\d+,{pids['boot']},\d+,", line) for line in starts)
    return {"status": "PASS" if continuous and expected_start and not failures
            and all(state == "running" for state in logcat_states.values())
            and len(starts) == 1 else "FAIL_OR_UNESTABLISHED",
            "checkpoint_pids": pids, "logcat_states": logcat_states,
            "process_starts": starts, "failure_events": failures}


def colors(phase, seq):
    return ((64 + 3 * seq + 11 * phase) % 256,
            (19 + 7 * seq + 37 * phase) % 256,
            (83 + 5 * seq + 53 * phase) % 256)


def decoded_frames(log):
    rows = [tuple(map(int, m.groups())) for m in FRAME_RE.finditer(log)]
    valid = []
    for phase, seq, r, g, b, er, eg, eb, ns in rows:
        expected = colors(phase, seq)
        if expected != (er, eg, eb) or any(abs(a-b)>1 for a,b in zip((r,g,b),expected)):
            raise ValueError("Wrong actual frame readback")
        valid.append((phase,seq,ns,r,g,b))
    return valid


def evaluate_frames(rows):
    phase_counts = {}
    for phase, count in LIMITS.items():
        selected = [r for r in rows if r[0] == phase]
        phase_counts[str(phase)] = {
            "count": len(selected),
            "consecutive": [r[1] for r in selected] == list(range(1,count+1)),
            "strict_monotonic": all(b[2] > a[2] for a,b in zip(selected, selected[1:])),
        }
    return phase_counts


def valid_view(view, display_size=DISPLAY_SIZE):
    """The probe uses a fixed-size, fully on-screen GLSurfaceView."""
    if view is None or len(view) != 4:
        return False
    x,y,w,h = view
    return ((w,h) == VIEW_SIZE and x >= 0 and y >= 0
            and x+w <= display_size[0] and y+h <= display_size[1])


def check_picture(path, view, phase, seq, *, display_size=DISPLAY_SIZE, exact_canvas=False):
    """Deterministic own-test pixel oracle, not AI/game image QA."""
    if not valid_view(view, display_size):
        return {"status":"GEOMETRY_UNAVAILABLE", "view":view,
                "reason":"Invalid or missing probe view bounds"}
    try:
        from PIL import Image
        im = Image.open(path).convert("RGB")
        width,height = im.size
        scale = width / display_size[0]
        titlebar = height - display_size[1] * scale
        if exact_canvas and (width,height) != display_size:
            return {"status":"GEOMETRY_UNAVAILABLE", "size":[width,height]}
        if scale < 1 or titlebar < 0 or titlebar > 100:
            return {"status":"GEOMETRY_UNAVAILABLE", "size":[width,height]}
        x,y,w,h = view
        def sample(gx,gy):
            return im.getpixel((round(gx*scale),round(titlebar+gy*scale)))
        actual = sample(x+w/2, y+h/2)
        expected = colors(phase, seq)
        center_ok = all(abs(a-b)<=8 for a,b in zip(actual,expected))
        strip = [sample(x+8+bit*18+7,y+h-18) for bit in range(6)]
        bits_ok = all(all(abs(c-(255 if seq & (1<<bit) else 0))<=8 for c in pix)
                      for bit,pix in enumerate(strip))
        return {"status":"PASS" if center_ok and bits_ok else "FAIL",
                "size":[width,height],"view":view,"center_rgb":actual,
                "expected_rgb":expected,"barcode_rgb":strip,
                "center_match":center_ok,"barcode_match":bits_ok}
    except (ImportError,OSError,ValueError,IndexError) as exc:
        return {"status":"UNAVAILABLE","reason":str(exc)}


def main():
    p = argparse.ArgumentParser(description=__doc__)
    for name in ("out","sdk","fixture","cli","dotnet","compositor","window-finder","angle-dir","zink-library","zink-driver"):
        p.add_argument("--"+name, type=lambda s:Path(s).expanduser().resolve(),
                       required=name not in ("angle-dir","zink-library","zink-driver"))
    p.add_argument("--backend", choices=("native-angle","native-zink"), required=True)
    p.add_argument("--framework-overlay", type=lambda s:Path(s).expanduser().resolve(),
                   help="Trusted source-built services overlay from android/build-framework-lmkd-overlay.sh")
    p.add_argument("--framework-overlay-sha256", help="SHA256 from the trusted build's manifest")
    a = p.parse_args()
    if a.backend == "native-angle" and not a.angle_dir or a.backend == "native-zink" and not (a.zink_library and a.zink_driver):
        p.error("Backend libraries required")
    if a.out.is_relative_to(HERE.parents[1]):
        p.error("Use a new external artifact directory")
    if bool(a.framework_overlay) != bool(a.framework_overlay_sha256):
        p.error("A framework overlay and its trusted SHA256 are required together")
    if a.framework_overlay:
        validate_framework_overlay(a.framework_overlay, a.framework_overlay_sha256)
    a.out.mkdir(parents=True)
    apk = build_probe(a.out, a.sdk, PKG, ACTIVITY, HERE/"AndroidFrameLifecycleProbe.java", "frame-probe.apk", landscape=True)
    script = native_guest()
    state, trial, volumes = prepare(a.fixture, a.out/"trial", apk, script,
                                    framework_overlay=a.framework_overlay)
    output = trial/"output"
    cmd = [str(a.dotnet), *command(a.cli, trial, volumes, a.compositor)]
    cmd[cmd.index("--log-level")+1] = "debug"
    env = {k:v for k,v in os.environ.items() if not k.startswith("PODISH_")}
    env.update(DOTNET_ROOT=str(a.dotnet.parent), PODISH_SHARED_GPU="1", PODISH_HOST_GL_ANDROID_READER="1")
    if a.backend == "native-angle":
        env.update(PODISH_HOST_GL_BACKEND="angle", PODISH_ANGLE_DIR=str(a.angle_dir))
    else:
        env.update(PODISH_HOST_GL_BACKEND="zink", PODISH_HOST_ZINK_LIBRARY=str(a.zink_library),
                   PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY=str(a.zink_driver))
    cfg = {"backend":a.backend,"command":cmd,"apk_sha256":digest(apk),
           "guest_script_sha256":digest(output/"home-probe.sh"),
           "framework_overlay": {"path":str(a.framework_overlay), "sha256":a.framework_overlay_sha256}
               if a.framework_overlay else None,
           "view":[257,193],"expected_frames":LIMITS,"diagnostic_only":True}
    write_json(a.out/"config.json",cfg)
    captures={}
    start=time.monotonic()
    with (a.out/"boot.log").open("w") as f, (a.out/"host.csv").open("w") as host:
        writer=csv.writer(host); writer.writerow(["elapsed_seconds","pid","cpu_percent_ps","rss_kib"])
        proc=subprocess.Popen(cmd,cwd=state,env=env,stdout=f,stderr=subprocess.STDOUT,start_new_session=True)
        try:
            deadline=start+240
            ready=False
            while proc.poll() is None and time.monotonic()<deadline:
                log=read(output/"runner.log")
                if not ready and "FRAME_TRIAL BOOT_READY" in log:
                    ready=True; deadline=time.monotonic()+720
                for stage in STAGES:
                    if stage not in captures and f"FRAME_TRIAL CAPTURE_REQUEST={stage}" in log:
                        image=native_window_capture(proc.pid,a.out,a.window_finder,stage+".png")
                        captures[stage]={"path":image.name if image else None,
                            "sha256":digest(image) if image and valid_png(image) else None,
                            "host_elapsed_seconds":round(time.monotonic()-start,3)}
                        (output/f"{stage}-capture-ack").write_text("captured or unavailable\n")
                if (output/"probe.exit").exists():
                    break
                ps=subprocess.run(["ps","-p",str(proc.pid),"-o","pid=,pcpu=,rss="],capture_output=True,text=True)
                if len(ps.stdout.split())==3:
                    writer.writerow([round(time.monotonic()-start,3),*ps.stdout.split()]); host.flush()
                time.sleep(1)
            early=proc.poll()
            if early is None:
                image=native_window_capture(proc.pid,a.out,a.window_finder,"end.png")
                captures["end"]={"path":image.name if image else None,
                    "sha256":digest(image) if image and valid_png(image) else None,
                    "host_elapsed_seconds":round(time.monotonic()-start,3)}
        finally:
            stop(proc)
    # Always retain actual application messages, including an interrupted trial.
    log=read(output/"runner.log")
    app=read(output/"final-app.log")
    if not app:
        # The live logcat includes events after the last screenshot, e.g.
        # a resume that was followed by a real Activity pause.
        raw=read(output/"logcat.txt")
        extracted="\n".join(m.group(1) for m in re.finditer(r"^I/PodishFrameProbe\(\s*\d+\): (.*)$",raw,re.M))
        alternatives=[extracted]+[read(output/f"{stage}-app.log") for stage in STAGES]
        app=max(alternatives,key=len)
    (a.out/"app-extracted.log").write_text(app)
    rows=decoded_frames(app)
    with (a.out/"app-frame-readback.csv").open("w") as f:
        writer=csv.writer(f); writer.writerow(["phase","seq","monotonic_ns","r","g","b"])
        writer.writerows(rows)
    counts=evaluate_frames(rows)
    for stage,phase,seq in (("phase1",1,60),("touch",2,1),("phase3",3,60)):
        view_match=re.findall(r"TOUCH_TARGET x=\d+ y=\d+ view=(\d+),(\d+),(\d+),(\d+)",read(output/f"{stage}-app.log"))
        view=tuple(map(int,view_match[-1])) if view_match else None
        if stage in captures and captures[stage]["path"] and view:
            captures[stage]["pixel_qa"]=check_picture(a.out/captures[stage]["path"],view,phase,seq)
    engine=read(trial/"engine.log")
    # Engine timestamps are the logger's wall clock, not the guest
    # monotonic clock. Preserve event ordering and clock domain explicitly.
    event_labels={
        "Host GL submitted asynchronous shared GPU transfer 257x193":"probe_transfer_submit",
        "Host GL shared GPU transfer 257x193":"probe_transfer_publish",
        "Composited a Wayland GPU buffer 540x320":"display_gpu_composition",
    }
    with (a.out/"host-gpu-events.csv").open("w",newline="") as f:
        writer=csv.writer(f); writer.writerow(["host_log_clock","event","detail"])
        for line in engine.splitlines():
            for label,event in event_labels.items():
                if label in line:
                    writer.writerow([line.partition("]")[0].lstrip("["),event,line.split(label,1)[1].strip()])
    gpu={"unique_size_shared_transfers":engine.count("Host GL shared GPU transfer 257x193"),
         "unique_size_async_transfer_submits":engine.count("Host GL submitted asynchronous shared GPU transfer 257x193"),
         "final_display_gpu_compositions":engine.count("Composited a Wayland GPU buffer 540x320"),
         "scope":"unique probe surface transfer logs plus all final-display compositions; not per-app presents"}
    histories={}
    for stage in STAGES:
        h=read(output/f"{stage}-surface-latency.txt")
        vals=[tuple(map(int,r.split())) for r in h.splitlines() if re.fullmatch(r"\d+\s+\d+\s+\d+",r)]
        histories[stage]={"rows":len(vals),"desired_rows":sum(0<r[0]<9223372036854775807 for r in vals),"actual_present_rows":sum(0<r[1]<9223372036854775807 for r in vals),
                          "ready_rows":sum(0<r[2]<9223372036854775807 for r in vals)}
    lifecycle_markers=("TOUCH_DOWN","TOUCH_UP","LIFECYCLE PAUSED phase=2",
             "LIFECYCLE STOP phase=2","LIFECYCLE RESUME phase=3","BACK_EXIT","LIFECYCLE DESTROY phase=3")
    lifecycle_details={m:m in app for m in lifecycle_markers}
    lifecycle=all(lifecycle_details.values())
    complete=early is None and read(output/"probe.exit").strip()=="0" and "FRAME_TRIAL COMPLETE" in log
    producer=all(v["consecutive"] and v["strict_monotonic"] for v in counts.values())
    pixels=all(captures.get(s,{}).get("pixel_qa",{}).get("status")=="PASS" for s in ("phase1","touch","phase3"))
    health=systemui_health(log, read(output/"logcat.txt"))
    status="PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS" if complete and producer and lifecycle and pixels and health["status"]=="PASS" else "BLOCKED_OR_FAILED"
    blockers=re.findall(r"FRAME_TRIAL BLOCKED (.*)",log)
    if health["status"] != "PASS":
        blockers.append("SYSTEMUI_HEALTH")
    report={"status":status,"blockers":blockers,"guest_complete":complete,"producer":counts,"lifecycle":lifecycle,"lifecycle_details":lifecycle_details,"captures":captures,
            "systemui_health":health,
            "gpu":gpu,"surface_history":histories,"frame_source":"actual app GL readback completion, not presentation",
            "continuous_presented_frames":"NOT_ESTABLISHED","gameplay":False,"performance":"N/A","process_exit_before_cleanup":early}
    write_json(a.out/"summary.json",report)
    print(report)
    return 0 if status.endswith("_PASS") else 1


if __name__=="__main__":
    sys.exit(main())
