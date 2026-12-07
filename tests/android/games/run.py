#!/usr/bin/env python3
"""Real Android game admission. Never treat boot or synthetic frames as game FPS."""
import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import signal
import subprocess
import sys
import time

from native_launch import prepare, command, memory_mib, MEMORY_CHOICES
from crash_evidence import analyze
from qa_retry import GUEST_RETRY, approval_matches
from browser_geometry import BROWSER_WIDTH, BROWSER_HEIGHT
from system_modal import GUEST_NATIVE_MODAL, GUEST_UNCIV_LANGUAGE, reviewed_native_tap, write_native_tap
from q03_scene import NativeScene, inject_guest_scene, lifecycle

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
CATALOG = json.loads((HERE / "games.json").read_text())
LOCAL_EXPORT_SLUGS = {"godot-squash":"squash", "godot-tps":"tps"}
# Exact previously audited Squash recipe, retained for its existing local APKs.
LEGACY_SQUASH_EXPORT_SHA256 = "be30434f7532205524daf76c94d6e35de586ffb88baba09d0d71cae46b8e101f"

def digest(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()

def write_json(path, obj):
    path.write_text(json.dumps(obj, indent=2) + "\n")

def read(path):
    return path.read_text(errors="replace") if path.exists() else ""

def inspect_apk(apk, game, tools, out):
    if digest(apk) != game["sha256"]:
        raise ValueError("APK SHA-256 does not match the pinned artifact")
    for tool, args, name in [
        ("apksigner", ["verify", "--min-sdk-version", "33", "--max-sdk-version", "33", "--print-certs"], "signature"),
        ("aapt2" if game.get("local_export") else "aapt", ["dump", "badging"], "badging"),
    ]:
        proc = subprocess.run([str(tools/tool), *args, str(apk)], stdout=subprocess.PIPE,
                              stderr=subprocess.STDOUT, text=True, timeout=60)
        (out/f"{name}.txt").write_text(proc.stdout)
        proc.check_returncode()
    sig, badging = read(out/"signature.txt"), read(out/"badging.txt")
    if f"certificate SHA-256 digest: {game['signer_sha256']}" not in sig:
        raise ValueError("Unexpected signer")
    for expect in (f"name='{game['package']}'", f"versionName='{game['version']}'",
                   f"launchable-activity: name='{game['activity']}'", "'arm64-v8a'"):
        if expect not in badging:
            raise ValueError(f"APK metadata missing {expect}")
    min_sdk = re.search(r"^(?:sdkVersion|minSdkVersion):'(\d+)'", badging, re.M)
    if not min_sdk or int(min_sdk[1]) > 33:
        raise ValueError("Unsupported min SDK")

def local_export(game, backend, manifest_path, apk):
    """Accept only an explicit local demo export matching pinned source provenance.

    The manifest is not a third-party trust attestation: the operator must
    have built the APK with export_godot.py. Verify its actual bytes and
    local signer before executing; never use an arbitrary downloaded APK.
    """
    if game["id"] not in LOCAL_EXPORT_SLUGS or backend not in ("native-angle", "browser-angle", "native-zink", "native-vulkan"):
        raise ValueError("Unsupported local export target")
    slug = LOCAL_EXPORT_SLUGS[game["id"]]
    data = json.loads(manifest_path.read_text())
    expected = {
        "schema": 1, "game": game["id"], "engine": "4.3.stable.official.77dcf97d8",
        "engine_sha512": game["engine_macos_asset"]["sha512"],
        "templates_sha512": game["export_templates"]["sha512"],
        "demo_commit": game["demo_commit"], "demo_archive_sha256": game["demo_archive_sha256"],
        "seed": 49301,
    }
    recipes = {digest(HERE / "export_godot.py")}
    if slug == "squash":
        recipes.add(LEGACY_SQUASH_EXPORT_SHA256)
    if any(data.get(k) != v for k, v in expected.items()) or data.get("export_script_sha256") not in recipes:
        raise ValueError("Local export provenance does not match pinned recipe")
    variant = "vulkan" if backend == "native-vulkan" else "gles"
    entries = [e for e in data["variants"] if e.get("variant") == variant]
    if len(entries) != 1:
        raise ValueError("Expected one local APK renderer variant")
    entry = entries[0]
    fields = {"package": f"org.podish.tests.{slug}.{variant}", "activity": "com.godot.game.GodotApp",
              "version": "4.3-stable", "asset": f"{slug}-{variant}.apk",
              "status": "APK_PREFLIGHT_PASS_NOT_RUNTIME"}
    if any(entry.get(k) != v for k, v in fields.items()):
        raise ValueError("Local artifact identity does not match recipe")
    if apk is None or apk != (manifest_path.parent / entry["asset"]).resolve():
        raise ValueError("Use the explicit APK from the local export directory")
    digests = ("sha256", "signer_sha256", "project_sha256", "main_script_sha256")
    if slug == "tps":
        digests += ("settings_script_sha256",)
    if any(not re.fullmatch(r"[0-9a-f]{64}", entry.get(k, "")) for k in digests):
        raise ValueError("Missing local export artifact digest")
    return {**game, **fields, "asset": entry["asset"], "sha256": entry["sha256"],
            "signer_sha256": entry["signer_sha256"], "local_export": str(manifest_path),
            "local_export_variant": variant}


def guest_script(game, backend, dismiss_modal=False, observe_seconds=0, qa_retry=False, qa_native_modal=False,
                 qa_unciv_language=False, cts_immersive_confirmed=False):
    script = (HERE/"guest-admission.sh").read_text()
    for key in ("package", "activity"):
        if not re.fullmatch(r"[a-zA-Z0-9_.]+", game[key]):
            raise ValueError("Invalid APK component")
    native = backend.startswith("native-")
    initialization = ":"
    if cts_immersive_confirmed:
        if backend!="browser-angle":
            raise ValueError("CTS immersive tutorial initialization is for disposable Browser scenes only")
        # Android CTS DisableImmersiveModeConfirmationRule pre-confirms only
        # the one-time full-screen navigation education. It is not a
        # credential, permission or arbitrary system-dialog bypass.
        initialization = """cts_immersive_fail() {
    emit CTS_IMMERSIVE_INIT_FAILED
    emit DONE
    exit 1
}
original="$(timeout 12 settings --user 0 get secure immersive_mode_confirmations)"
[ "$?" = 0 ] || cts_immersive_fail
emit "CTS_IMMERSIVE_ORIGINAL=$original"
emit CTS_IMMERSIVE_TEST_VALUE=confirmed
timeout 12 settings --user 0 put secure immersive_mode_confirmations confirmed || cts_immersive_fail
observed="$(timeout 12 settings --user 0 get secure immersive_mode_confirmations)"
[ "$?" = 0 ] || cts_immersive_fail
emit "CTS_IMMERSIVE_READBACK=$observed"
[ "$observed" = confirmed ] || cts_immersive_fail
emit CTS_IMMERSIVE_INIT_READY
# Browser trial closes/discards its disposable isolated guest /data.
emit CTS_IMMERSIVE_RESTORE_POLICY=discard_disposable_trial"""
    # The normal Android confirmation is not a game UI or a visual QA step.
    # Browser can tap the one recognized system button through its real canvas
    # input path. Do not touch secure settings or guess coordinates.
    modal=""":"""
    if dismiss_modal and not native:
        modal="""if [ "$modal_requested" = false ] &&
        printf '%s\n' "$windows" | grep -F mCurrentFocus | grep -F ImmersiveModeConfirmation; then
        modal_requested=true
        if timeout 20 uiautomator dump /data/local/tmp/podish-immersive.xml &&
           timeout 5 dumpsys window | grep -F mCurrentFocus | grep -F ImmersiveModeConfirmation; then
            emit SYSTEM_MODAL_XML_BEGIN
            # Send only exact resource-id nodes, not unrelated hierarchy text.
            grep -o '<node[^>]*>' /data/local/tmp/podish-immersive.xml |
                grep -F 'resource-id="android:id/ok"' |
                while IFS= read -r node; do emit "SYSTEM_MODAL_NODE $node"; done
            emit SYSTEM_MODAL_XML_END
            sleep 8
        else
            emit SYSTEM_MODAL_XML_UNAVAILABLE
        fi
    fi"""
    if qa_native_modal and native:
        modal=GUEST_NATIVE_MODAL
    profile_check = ":"
    if backend == "native-vulkan":
        profile_check = """if [ "$(getprop ro.hardware.vulkan)" != podish-direct ] ||
    [ "$(getprop ro.hardware.egl)" != podish_host ] ||
    [ ! -c /dev/podish-vulkan-direct ]; then
    emit RENDERER_PROFILE_REJECTED
    emit DONE
    exit 1
fi"""
    game_logs = "timeout 15 logcat -d -v brief -s godot:V Godot:V" if game.get("local_export") else ":"
    if not 0 <= observe_seconds <= 90:
        raise ValueError("Post-admission observation must be 0..90 seconds")
    observe = ":"
    if observe_seconds:
        observe = f"""if [ "$focused_observations" -ge 2 ]; then
    thread_snapshot() {{
        emit "THREAD_SNAPSHOT_$1"
        # Android pidof can fail to discover a process on a guest with
        # incomplete procfs cmdline enumeration. Retain real ps evidence.
        pids="$(timeout 8 ps -A -o PID,NAME | awk -v name="$PACKAGE" '$2 == name {{print $1}}')"
        if [ -z "$pids" ]; then
            pids="$(timeout 8 dumpsys activity top | awk -v name="$PACKAGE" '$1 == "ACTIVITY" && index($2, name "/") == 1 {{for (i=3; i<=NF; i++) if ($i ~ /^pid=[0-9]+$/) {{sub(/^pid=/, "", $i); print $i}}}}')"
        fi
        [ -n "$pids" ] || emit "THREAD_SNAPSHOT_NO_APP_PID_$1"
        for pid in $pids; do
            case "$pid" in *[!0-9]*|"") continue ;; esac
            emit "THREAD_PROCESS_PID=$pid"
            timeout 8 ps -T -p "$pid" -o PID,TID,NAME,STAT,TIME
            for thread in /proc/"$pid"/task/*; do
                [ -r "$thread/stat" ] || continue
                printf 'THREAD %s ' "${{thread##*/}}"
                cat "$thread/stat"
                printf '\\n'
            done
        done
    }}
    surface_snapshot() {{
        emit "SURFACE_LATENCY_SNAPSHOT_$1"
        # Exact app SurfaceView / BLAST layers only; never count display
        # refresh or wallpaper as produced gameplay frames.
        timeout 8 dumpsys SurfaceFlinger --list |
            grep -F "SurfaceView[$PACKAGE/" | grep -F '(BLAST)' |
            head -4 | while IFS= read -r layer; do
                emit "SURFACE_LATENCY_BEGIN $layer"
                timeout 8 dumpsys SurfaceFlinger --latency "$layer"
                emit "SURFACE_LATENCY_RC=$?"
                emit SURFACE_LATENCY_END
            done
    }}
    thread_snapshot BEFORE
    surface_snapshot BEFORE
    emit OBSERVE_BEGIN
    sleep {observe_seconds}
    emit OBSERVE_END
    thread_snapshot AFTER
    surface_snapshot AFTER
fi"""
    return (script.replace("@PACKAGE@", game["package"]).replace("@ACTIVITY@", game["activity"])
            .replace("@TEST_INITIALIZATION@",initialization)
            .replace("@PROFILE_CHECK@",profile_check).replace("@GAME_LOGS@",game_logs)
            .replace("@POST_ADMISSION@",observe).replace("@QA_RETRY@",GUEST_RETRY if qa_retry else GUEST_UNCIV_LANGUAGE if qa_unciv_language else ":")
            .replace("@OUTPUT@", "exec >> /podish-desktop/runner.log 2>&1" if native else "exec >/dev/kmsg 2>&1")
            .replace("@SYSTEM_MODAL@",modal)
            .replace("@CAPTURE@", "timeout 20 screencap -p /podish-desktop/admission.png" if native else "echo 'GAME_ADMISSION CAPTURE_ON_HOST'"))

def classify(log, package):
    # Stage evidence must be ordered and tied to this launch, not an unrelated
    # app's "Success" or Android's boot/refresh notification.
    lines=[re.sub(r"^<\d+>", "", line.strip()) for line in log.splitlines()]
    def find(line, start=0):
        return next((i for i in range(start,len(lines)) if lines[i]==line),None)
    boot=find("GAME_ADMISSION BOOT_READY")
    if boot is None:
        return "BLOCKED_AT_BOOT"
    if find("GAME_ADMISSION CTS_IMMERSIVE_INIT_FAILED",boot+1) is not None:
        return "BLOCKED_AT_TEST_INIT"
    if find("GAME_ADMISSION RENDERER_PROFILE_REJECTED",boot+1) is not None:
        return "BLOCKED_AT_RENDERER"
    install=find("GAME_ADMISSION INSTALL_RC=0",boot+1)
    if install is None or "Success" not in lines[boot+1:install]:
        return "BLOCKED_AT_INSTALL"
    start=find("GAME_ADMISSION START_RC=0",install+1)
    if start is None or "Status: ok" not in lines[install+1:start]:
        return "BLOCKED_AT_LAUNCH"
    # The three observations must belong to a single completed snapshot.
    # A task marked visible=true does not prove its Activity drew a buffer.
    snapshot=None
    modal=False
    for line in lines[start+1:]:
        if line=="GAME_ADMISSION ACTIVITY_EVIDENCE_BEGIN":
            snapshot=[]
        elif line=="GAME_ADMISSION ACTIVITY_EVIDENCE_END" and snapshot is not None:
            resumed=any(package + "/" in x and re.search(r"topResumedActivity|mResumedActivity",x) for x in snapshot)
            focus=any(package + "/" in x and "mCurrentFocus" in x for x in snapshot)
            visible=False
            app_record=False
            for x in snapshot:
                if "ActivityRecord{" in x:
                    app_record=package + "/" in x
                elif x.startswith("* Task"):
                    app_record=False
                elif app_record and re.search(r"\bmVisible=true\b",x) and re.search(r"\breportedDrawn=true\b",x):
                    visible=True
            if resumed and focus and visible:
                return "ADMISSION_ONLY"
            if resumed and visible and any("mCurrentFocus" in x and "ImmersiveModeConfirmation" in x for x in snapshot):
                modal=True
            snapshot=None
        elif snapshot is not None:
            snapshot.append(line)
    return "BLOCKED_AT_SYSTEM_DIALOG" if modal else "BLOCKED_AT_LAUNCH"

def host_runtime_failure(out, cfg, log):
    """Classify an observed spontaneous host crash, not cleanup or a guest fault."""
    code = cfg.get("process_exit_before_cleanup")
    if code is None or code == 0 or "GAME_ADMISSION DONE" in log:
        return None
    boot_log = read(out / "boot.log")
    match = re.search(r"\[CRASH\] Signal (\d+) caught", boot_log)
    reports = sorted(p.name for p in out.glob("host-crash*.crashreport.json"))
    # .NET 12 in-process crash-report mode on macOS prints named managed
    # frames to stderr; no createdump JSON is necessarily produced.
    managed = re.search(r"\.NET Crash Report v[^\n]+\n.*?^signal (\d+) \([^\n]+\)\n.*?^--- thread [^\n]+ \(crashed\) ---\n",
                        boot_log, re.MULTILINE | re.DOTALL)
    if managed:
        reports.append("boot.log")
    frame = re.match(r"\s+#00 \[\d+\] (.+?) \+", boot_log[managed.end():]) if managed else None
    fatal_signals = (signal.SIGILL, signal.SIGABRT, signal.SIGBUS, signal.SIGFPE, signal.SIGSEGV)
    if match or -code in fatal_signals or reports:
        return {"exit_code": code, "signal": int(match[1]) if match else int(managed[1]) if managed else -code if -code in fatal_signals else None,
                "log": "boot.log", "managed_reports": reports,
                "managed_top_frame": frame[1] if frame else None}
    return None


def valid_png(img):
    with img.open("rb") as stream:
        header=stream.read(24)
    return len(header)==24 and header[:8]==b"\x89PNG\r\n\x1a\n"

def stop(proc):
    if proc.poll() is None:
        os.killpg(proc.pid, signal.SIGTERM)
        try:
            proc.wait(10)
        except subprocess.TimeoutExpired:
            os.killpg(proc.pid, signal.SIGKILL)
            proc.wait()

def capture_manifest(out, game, backend, images, status, capture_times=None):
    import struct
    captures = []
    failures=[]
    for img in images:
        if not valid_png(img):
            failures.append({"path":str(img.relative_to(out)), "size_bytes":img.stat().st_size,
                             "reason":"Not a valid PNG header; capture failed"})
            continue
        with img.open("rb") as stream:
            header=stream.read(24)
        w,h = struct.unpack(">II",header[16:24])
        captures.append({"path": str(img.relative_to(out)), "sha256": digest(img), "width": w, "height": h,
                         "mtime_utc_epoch": img.stat().st_mtime,
                         "host_observed_capture_seconds":(capture_times or {}).get(str(img.relative_to(out))),
                         "capture_source":"host_window" if (backend.startswith("native-") and img.name.startswith("scene-")) or img.name in ("native-window.png","qa-retry-before.png","qa-retry-after.png","native-modal-before.png","native-modal-after.png","unciv-language-before.png","unciv-language-after.png") else
                            "browser_canvas" if backend=="browser-angle" else "guest_screencap",
                         "expected_framebuffer":{"width":BROWSER_WIDTH if backend=="browser-angle" else 540,
                                                 "height":BROWSER_HEIGHT if backend=="browser-angle" else 320},
                         "input_step":"before_system_confirmation_touch" if img.name in ("system-modal-before.png","native-modal-before.png") else
                             "after_system_confirmation_touch" if img.name in ("system-modal-after.png","native-modal-after.png") else
                             "before_retry_enter" if img.name=="qa-retry-before.png" else
                             "after_retry_enter" if img.name=="qa-retry-after.png" else
                             "before_english_flag_touch" if img.name=="unciv-language-before.png" else
                             "after_english_flag_touch" if img.name=="unciv-language-after.png" else None,
                         "scene_id":"unciv_language_selector" if img.name.startswith("unciv-language-") else "system_modal" if img.name.startswith(("system-modal-","native-modal-")) else "boot" if img.name=="boot-frame.png" else "retry_prompt" if img.name=="qa-retry-before.png" else "retry_after" if img.name=="qa-retry-after.png" else "admission_attempt", "status": "needs_review",
                         "expected_checks": (["Actual upright retry prompt and visible arena; approve only if this is the current game retry screen"] if img.name=="qa-retry-before.png" else ["Verify actual change after the Enter action; do not infer input success from exit code"] if img.name=="qa-retry-after.png" else ["Actual Android immersive confirmation; locate visible ordinary confirmation button in current guest framebuffer"] if img.name=="native-modal-before.png" else ["Check whether the actual confirmation disappeared after touch"] if img.name=="native-modal-after.png" else ["Actual Unciv language selector with recognizable UK flag; approve only the visible English option"] if img.name=="unciv-language-before.png" else ["Check actual language selection or visible state change; no unlabeled subsequent button input"] if img.name=="unciv-language-after.png" else ["Identify whether this is actual game UI, not Android boot or another activity"])})
    write_json(out/"qa.json", {"game":game["id"],"backend":backend,"captures":captures,
                               "status":"needs_review" if captures else "not_captured","failed_captures":failures,
                               "reason":status, "scenario_id":(game.get("scene") or {}).get("id"),"scenario_executed":False})

def native_window_capture(pid, out, finder, filename="native-window.png"):
    # Reuse the real SurfaceFlinger/HWC smoke test helper and target only
    # the PID we launched. Never capture the entire host desktop.
    output=out/filename
    capture_log="capture.log" if filename=="native-window.png" else f"capture-{output.stem}.log"
    with (out/capture_log).open("w") as log:
        if finder is None:
            log.write("Optional host window capture not requested\n")
            return None
        try:
            proc=subprocess.run([str(finder),str(pid)],capture_output=True,text=True,timeout=10,check=True)
            window=proc.stdout.strip()
            if not window.isdecimal():
                raise ValueError("No matching Podish window")
            subprocess.run(["screencapture","-x","-o","-l",window,str(output)],stdout=log,stderr=log,timeout=10,check=True)
            log.write(f"PID={pid} window={window}\n")
        except (ValueError,OSError,subprocess.SubprocessError) as exc:
            log.write(str(exc)+"\n")
    return output if output.exists() else None

def native(args, game, out, cfg):
    direct = args.backend == "native-vulkan"
    options=("fixture","cli","dotnet","compositor")+(
        ("angle_dir","vulkan_driver","vulkan_hal") if direct else
        ("angle_dir",) if args.backend=="native-angle" else ("zink_library","zink_driver"))
    for option in options:
        if not getattr(args, option):
            raise ValueError(f"--{option.replace('_','-')} required")
    guest=guest_script(game,args.backend,observe_seconds=args.observe_after_admission,qa_retry=args.qa_retry,qa_native_modal=args.qa_native_modal,qa_unciv_language=args.qa_unciv_language)
    if args.q03:
        from surface_latency import q03_guest_script
        guest=inject_guest_scene(guest,args.backend,args.q03_warmup_seconds,args.q03_sample_seconds,args.q03_repeats,q03_guest_script(out))
    state, trial, volumes = prepare(args.fixture, out, args.apk, guest,
                                   vulkan_hal=args.vulkan_hal if direct else None)
    scene=NativeScene(out,game,args.backend,trial/"output/q03-scene-command.txt") if args.q03 else None
    env = os.environ.copy()
    for key in list(env):
        if key.startswith("PODISH_"):
            env.pop(key)
    env.update(DOTNET_ROOT=str(args.dotnet.parent), PODISH_SHARED_GPU="1", PODISH_HOST_GL_ANDROID_READER="1")
    if args.backend in ("native-angle", "native-vulkan"):
        env.update(PODISH_HOST_GL_BACKEND="angle", PODISH_ANGLE_DIR=str(args.angle_dir))
        if direct:
            env.update(PODISH_DIRECT_VULKAN_HAL="1", PODISH_DIRECT_VULKAN_NATIVE_BUFFER="1",
                       PODISH_KOSMICKRISP_LIBRARY=str(args.vulkan_driver))
            cfg["vulkan_hal_sha256"] = digest(args.vulkan_hal)
            cfg["vulkan_driver_sha256"] = digest(args.vulkan_driver)
    else:
        env.update(PODISH_HOST_GL_BACKEND="zink",PODISH_HOST_ZINK_LIBRARY=str(args.zink_library),
                   PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY=str(args.zink_driver))
    if args.host_crash_report:
        env.update(FIBERCPU_DISABLE_FATAL_SIGNAL_HANDLER="1", DOTNET_EnableCrashReportOnly="1",
                   DOTNET_DbgMiniDumpName=str(out/"host-crash.%p"))
        cfg["host_crash_report_env"] = {k:env[k] for k in
            ("FIBERCPU_DISABLE_FATAL_SIGNAL_HANDLER","DOTNET_EnableCrashReportOnly","DOTNET_DbgMiniDumpName")}
    env["PATH"] = str(args.dotnet.parent)+os.pathsep+env["PATH"]
    quota = memory_mib(args.fs_backend, args.native_memory_mib)
    cmd = [str(args.dotnet), *command(args.cli, trial, volumes, args.compositor, direct_vulkan=direct, fs_backend=args.fs_backend, memory_override=args.native_memory_mib)]
    cfg.update(command=cmd, cwd=str(state), source_fixture=str(args.fixture), guest_script_sha256=digest(trial/"output/home-probe.sh"),
               cli_sha256=digest(args.cli), compositor_sha256=digest(args.compositor),
               native_config={"width":540,"height":320,"dpi":120,"fps":60,"vcpu":1,
                              "memory_quota":f"{quota}M" if quota is not None else "unset","filesystem_backend":args.fs_backend,"jit_mode":"exact","block_cache_size":"native default"},
               comparable_to_browser=False, env={k:v for k,v in env.items() if k.startswith(("PODISH_","DOTNET_ROOT"))})
    write_json(out/"config.json", cfg)
    log = trial/"output/runner.log"
    started = time.monotonic()
    deadline = started+(args.timeout or CATALOG["defaults"]["native_boot_seconds"])
    phase = "boot"
    milestones={}
    with (out/"boot.log").open("w") as f, (out/"host.csv").open("w") as sample:
        p = subprocess.Popen(cmd, env=env, cwd=state, stdout=f, stderr=subprocess.STDOUT, start_new_session=True)
        writer = csv.writer(sample)
        writer.writerow(["elapsed_seconds","pid","cpu_percent_ps","rss_kib"])
        window_image=None
        qa_before=qa_after=None
        requested=approved=False
        modal_before=modal_after=None
        modal_requested=modal_approved=False
        modal_request=None
        language_before=language_after=None
        language_requested=language_approved=False
        language_request=None
        capture_times={}
        try:
            while time.monotonic() < deadline and p.poll() is None:
                observed = read(log)
                for line in observed.splitlines():
                    if line.startswith("GAME_ADMISSION ") and line not in milestones:
                        milestones[line]=round(time.monotonic()-started,3)
                if phase == "boot" and "GAME_ADMISSION BOOT_READY" in observed:
                    phase = "app"
                    deadline = time.monotonic()+(1800 if args.q03 else 420)
                if args.qa_native_modal and "GAME_ADMISSION QA_MODAL_WAIT" in observed and not modal_requested:
                    modal_requested=True
                    modal_before=native_window_capture(p.pid,out,args.window_finder,"native-modal-before.png")
                    if modal_before and valid_png(modal_before):
                        capture_times[modal_before.name]=round(time.monotonic()-started,3)
                        modal_request={"game":game["id"],"backend":args.backend,"scene":"immersive_confirmation",
                                       "png_sha256":digest(modal_before),"guest_size":[540,320],"input":"tap"}
                        write_json(out/"qa-modal-request.json",modal_request)
                if modal_request and not modal_approved and "GAME_ADMISSION QA_MODAL_NOT_APPROVED" not in observed:
                    tap=reviewed_native_tap(out/"qa-modal-approval.json",modal_request)
                    if tap is not None and valid_png(modal_before) and digest(modal_before)==modal_request["png_sha256"]:
                        modal_approved=True
                        write_native_tap(trial/"output/qa-modal-command.txt",tap)
                        cfg["operator_reviewed_modal_input"]={**modal_request,"tap":list(tap),
                            "host_approval_seconds":round(time.monotonic()-started,3)}
                if args.qa_native_modal and "GAME_ADMISSION QA_MODAL_AFTER" in observed and modal_after is None:
                    modal_after=native_window_capture(p.pid,out,args.window_finder,"native-modal-after.png")
                    if modal_after:
                        capture_times[modal_after.name]=round(time.monotonic()-started,3)
                if args.qa_unciv_language and "GAME_ADMISSION QA_LANGUAGE_WAIT" in observed and not language_requested:
                    language_requested=True
                    language_before=native_window_capture(p.pid,out,args.window_finder,"unciv-language-before.png")
                    if language_before and valid_png(language_before):
                        capture_times[language_before.name]=round(time.monotonic()-started,3)
                        language_request={"game":game["id"],"backend":args.backend,"scene":"unciv_language_selector",
                                          "png_sha256":digest(language_before),"guest_size":[540,320],"input":"tap_english_flag"}
                        write_json(out/"qa-language-request.json",language_request)
                if language_request and not language_approved and "GAME_ADMISSION QA_LANGUAGE_NOT_APPROVED" not in observed:
                    tap=reviewed_native_tap(out/"qa-language-approval.json",language_request)
                    if tap is not None and valid_png(language_before) and digest(language_before)==language_request["png_sha256"]:
                        language_approved=True
                        write_native_tap(trial/"output/qa-language-command.txt",tap)
                        cfg["operator_reviewed_language_input"]={**language_request,"tap":list(tap),
                            "host_approval_seconds":round(time.monotonic()-started,3)}
                if args.qa_unciv_language and "GAME_ADMISSION QA_LANGUAGE_AFTER" in observed and language_after is None:
                    language_after=native_window_capture(p.pid,out,args.window_finder,"unciv-language-after.png")
                    if language_after:
                        capture_times[language_after.name]=round(time.monotonic()-started,3)
                if args.qa_retry and "GAME_ADMISSION QA_RETRY_WAIT" in observed and not requested:
                    requested=True
                    if classify(observed,game["package"])=="ADMISSION_ONLY":
                        qa_before=native_window_capture(p.pid,out,args.window_finder,"qa-retry-before.png")
                        if qa_before and valid_png(qa_before):
                            capture_times[qa_before.name]=round(time.monotonic()-started,3)
                            request={"game":game["id"],"backend":args.backend,"scene":"retry_prompt",
                                     "png_sha256":digest(qa_before),"input":"KEYCODE_ENTER"}
                            write_json(out/"qa-retry-request.json",request)
                if qa_before and valid_png(qa_before) and not approved and approval_matches(out/"qa-retry-approval.json",request):
                    approved=True
                    (trial/"output/qa-retry-command.txt").write_text("KEYCODE_ENTER\n")
                    cfg["operator_reviewed_retry_input"]={**request,"host_approval_seconds":round(time.monotonic()-started,3)}
                if args.qa_retry and "GAME_ADMISSION QA_RETRY_AFTER" in observed and qa_after is None:
                    qa_after=native_window_capture(p.pid,out,args.window_finder,"qa-retry-after.png")
                    if qa_after:
                        capture_times[qa_after.name]=round(time.monotonic()-started,3)
                if scene:
                    def scene_picture(name):
                        captured=native_window_capture(p.pid,out,args.window_finder,name)
                        if captured:
                            capture_times[captured.name]=round(time.monotonic()-started,3)
                        return captured
                    scene.hook(observed,scene_picture)
                    if scene.transport_failure:
                        # No duplicate/replayed input on an unconfirmed command.
                        # Preserve pending slot and end this isolated trial.
                        break
                if "GAME_ADMISSION DONE" in observed:
                    break
                if re.search(r"GAME_ADMISSION INSTALL_RC=[1-9]", observed):
                    break
                ps = subprocess.run(["ps","-p",str(p.pid),"-o","pid=,pcpu=,rss="],capture_output=True,text=True)
                fields = ps.stdout.split()
                if len(fields)==3:
                    writer.writerow([round(time.monotonic()-started,3),*fields]); sample.flush()
                time.sleep(2)
            if scene:
                cfg["q03_scene"]={"requests":len(scene.requests),"actions":len(scene.actions),
                                  "operator_finished":scene.finished,"lifecycle":lifecycle(read(log),game["package"]),
                                  "transport_failure":scene.transport_failure}
            cfg["host_observed_milestone_seconds"]=milestones
            cfg["process_exit_before_cleanup"] = p.poll()
            if p.poll() is None:
                window_image=native_window_capture(p.pid,out,args.window_finder)
            cfg["capture_times_seconds"]=capture_times
            if window_image:
                cfg["capture_times_seconds"][str(window_image.relative_to(out))]=round(time.monotonic()-started,3)
            for guest_image in (trial/"output").glob("*.png"):
                cfg["capture_times_seconds"][str(guest_image.relative_to(out))]=round(time.monotonic()-started,3)
        finally:
            stop(p)
            cfg["cleanup_exit_code"] = p.returncode
    return read(log), list((trial/"output").glob("*.png"))+[img for img in (window_image,qa_before,qa_after,modal_before,modal_after,language_before,language_after) if img]

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--list",action="store_true")
    parser.add_argument("--dry-run",action="store_true")
    parser.add_argument("--preflight-only",action="store_true")
    parser.add_argument("--dismiss-system-dialog",action="store_true",help="Browser only: tap exact Android immersive confirmation button via real canvas using UI hierarchy")
    parser.add_argument("--game",choices=[g["id"] for g in CATALOG["games"]])
    parser.add_argument("--backend",choices=CATALOG["backends"])
    parser.add_argument("--timeout",type=int)
    parser.add_argument("--q03",action="store_true",help="Native reviewed multi-step gameplay, lifecycle and per-app present capture")
    parser.add_argument("--q03-warmup-seconds",type=int,default=CATALOG["defaults"]["warmup_seconds"])
    parser.add_argument("--q03-sample-seconds",type=int,default=CATALOG["defaults"]["sample_seconds"])
    parser.add_argument("--q03-repeats",type=int,default=CATALOG["defaults"]["repeats"])
    parser.add_argument("--qa-retry",action="store_true",help="Native ANGLE Squash only: wait for reviewed retry-prompt PNG and exact operator approval")
    parser.add_argument("--qa-native-modal",action="store_true",help="Native only: wait for reviewed immersive-confirmation PNG and bounded operator-approved guest tap")
    parser.add_argument("--qa-unciv-language",action="store_true",help="Native Unciv only: wait for reviewed actual English-language flag and one approved tap")
    parser.add_argument("--fs-backend",choices=("overlay-tmpfs","overlay-silkfs"),default="overlay-tmpfs",
                        help="Native disposable filesystem backend; record distinct storage configuration")
    parser.add_argument("--native-memory-mib",type=int,choices=MEMORY_CHOICES,
                        help="Native enforced device memory budget; temporary storage defaults to Android device profile")
    parser.add_argument("--host-crash-report",action="store_true",
                        help="Native diagnostic only: use managed runtime crash report instead of native fatal handler")
    parser.add_argument("--observe-after-admission",type=int,default=0,
                        help="Optional bounded diagnostic settle/guest thread snapshots, not a benchmark (0..90s)")
    for name in ("apk","build-tools","out","fixture","cli","dotnet","angle-dir","compositor","wwwroot","base-image","chrome","window-finder","zink-library","zink-driver","vulkan-driver","vulkan-hal","local-export-manifest"):
        parser.add_argument("--"+name,type=lambda s:Path(s).expanduser().resolve())
    args=parser.parse_args()
    if not 0 <= args.observe_after_admission <= 90:
        parser.error("--observe-after-admission must be 0..90")
    if args.timeout is not None and not 1 <= args.timeout <= 1200:
        parser.error("--timeout must be 1..1200 seconds")
    if args.list:
        print(json.dumps(CATALOG,indent=2));return 0
    if not args.game or not args.backend:
        parser.error("--game and --backend required")
    if args.q03 and (args.game not in ("shattered","unciv","godot-squash") or not args.backend.startswith("native-")
                     or not args.window_finder or args.preflight_only or args.qa_retry or args.qa_unciv_language):
        parser.error("--q03 requires Native Shattered/Unciv/Squash with --window-finder; use run-browser-scene.py for Browser")
    if not (1<=args.q03_warmup_seconds<=60 and 1<=args.q03_sample_seconds<=60 and 1<=args.q03_repeats<=3):
        parser.error("Q03 bounds: warmup/sample 1..60 seconds and repeats 1..3")
    if args.qa_retry and (args.game != "godot-squash" or args.backend != "native-angle" or not args.window_finder or args.preflight_only):
        parser.error("--qa-retry requires a Native ANGLE Squash trial with --window-finder")
    if args.qa_native_modal and (args.backend not in ("native-angle","native-zink") or not args.window_finder or args.preflight_only):
        parser.error("--qa-native-modal requires a Native GLES trial with --window-finder")
    if args.qa_unciv_language and (args.game!="unciv" or args.backend not in ("native-angle","native-zink") or not args.window_finder or args.preflight_only):
        parser.error("--qa-unciv-language requires a Native Unciv trial with --window-finder")
    if args.fs_backend != "overlay-tmpfs" and not args.backend.startswith("native-"):
        parser.error("--fs-backend is native only")
    if args.native_memory_mib is not None and not args.backend.startswith("native-"):
        parser.error("--native-memory-mib is native only")
    if args.host_crash_report and not args.backend.startswith("native-"):
        parser.error("--host-crash-report is native only")
    game=next(g for g in CATALOG["games"] if g["id"]==args.game)
    backend=CATALOG["backends"][args.backend]
    if args.dry_run:
        print(json.dumps({"game":game,"backend":backend,"defaults":CATALOG["defaults"]},indent=2));return 0
    if not args.out:
        parser.error("--out required (new external artifact directory)")
    if args.out.is_relative_to(REPO):
        parser.error("--out must be outside the repository")
    args.out.mkdir(parents=True,exist_ok=False)
    cfg={"game":game,"backend":args.backend,"defaults":CATALOG["defaults"],"timeout_override":args.timeout,"post_admission_observation_seconds":args.observe_after_admission,"operator_retry_qa":args.qa_retry,"operator_native_modal_qa":args.qa_native_modal,"operator_unciv_language_qa":args.qa_unciv_language,
         "git":subprocess.check_output(["git","rev-parse","HEAD"],cwd=REPO,text=True).strip(),
         "host":platform.platform(),"host_cpu_count":os.cpu_count(),"trial":"admission_only",
         "runner_sha256":{p.name:digest(p) for p in sorted(HERE.iterdir()) if p.suffix in (".py",".sh",".json")}}
    if args.q03:
        cfg.update(trial="operator_reviewed_q03_gameplay",q03_requested={"warmup_seconds":args.q03_warmup_seconds,
           "sample_seconds":args.q03_sample_seconds,"repeats":args.q03_repeats})
    status="NOT_RUN"
    error=None
    images=[]
    crash={"related_fatal_events":[],"shared_platform_faults":[],"status":None}
    host_failure=None
    admission_status=None
    q03_performance=None
    try:
        if backend.get("status")=="NOT_SUPPORTED":
            status="NOT_SUPPORTED"
        elif args.backend == "native-vulkan" and not (
                game["id"] == "godot-squash" and args.local_export_manifest):
            error="Trusted direct Vulkan admission needs the pinned local Vulkan export; no other game renderer has been selected and verified"
        elif not backend["adapter"] or (not game.get("sha256") and not args.local_export_manifest):
            error=game.get("status","Adapter or pinned official source not prepared")
        else:
            if args.local_export_manifest:
                game = local_export(game,args.backend,args.local_export_manifest,args.apk)
                cfg["game"] = game
                cfg["local_export_manifest_sha256"] = digest(args.local_export_manifest)
            if not args.apk or not args.build_tools:
                raise ValueError("--apk and --build-tools required")
            inspect_apk(args.apk,game,args.build_tools,args.out)
            cfg["apk_sha256"]=digest(args.apk)
            cfg["apk_path"]=str(args.apk)
            if args.preflight_only:
                status="APK_PREFLIGHT_PASS"
            else:
                if backend["adapter"]=="native":
                    log,images=native(args,game,args.out,cfg)
                else:
                    from browser_launch import browser
                    log,images=browser(args,game,args.out,cfg,guest_script(game,args.backend,args.dismiss_system_dialog,args.observe_after_admission))
                status=classify(log,game["package"])
                if args.q03:
                    from surface_latency import save_q03
                    q03_performance=save_q03(args.out/"android-trial/output/runner.log",args.out,
                                              game["package"],game["activity"],CATALOG["defaults"]["fps"])
                if cfg.get("guest_observability_missing"):
                    status="OBSERVABILITY_BLOCKED"; error="No guest kmsg evidence; use the existing PodishBootProfile diagnostic build"
                if status not in ("BLOCKED_AT_BOOT","BLOCKED_AT_INSTALL","BLOCKED_AT_RENDERER","OBSERVABILITY_BLOCKED"):
                    if backend["adapter"]=="native":
                        trial=args.out/"android-trial"
                        with (trial/"engine.log").open(errors="replace") as lines:
                            crash=analyze(read(trial/"output/logcat.txt"),game["package"],lines)
                    else:
                        crash=analyze(log,game["package"])
                    if crash["status"]:
                        status=crash["status"]
                        error="Actual tested app fatal signal/ANR in guest logs"
                if backend["adapter"]=="native":
                    host_failure=host_runtime_failure(args.out,cfg,log)
                    if host_failure:
                        admission_status=status
                        status="BLOCKED_AT_HOST_RUNTIME"
                if status=="ADMISSION_ONLY" and any(valid_png(img) for img in images):
                    status="CAPTURES_PENDING_QA"
                if status.startswith("BLOCKED_"):
                    error={"BLOCKED_AT_BOOT":"No observed framework boot ready marker before deadline/exit",
                           "BLOCKED_AT_INSTALL":"No ordered pm install Success and zero return code",
                           "BLOCKED_AT_RENDERER":"Explicit native Vulkan/host GL profile was not actually selected",
                           "BLOCKED_AT_HOST_RUNTIME":"Spontaneous observed host runtime crash, not a guest app crash",
                           "BLOCKED_AT_SYSTEM_DIALOG":"Real resumed/drawn game Activity but Android immersive confirmation owns focus",
                           "BLOCKED_AT_LAUNCH":"No ordered am start ok and same-snapshot resumed/focused/visible game activity evidence"}[status]
    except KeyboardInterrupt:
        status="INTERRUPTED"
        error="Interrupted by operator"
    except Exception as exc:
        status="RUNNER_ERROR"
        error=str(exc)
    finally:
        write_json(args.out/"config.json",cfg)
        # A partial capture may still be useful if the run throws after it.
        images=list(dict.fromkeys(images+list(args.out.glob("*.png"))))
        capture_manifest(args.out,game,args.backend,images,status,cfg.get("capture_times_seconds"))
        gate_status=admission_status or status
        resolved=gate_status in ("BLOCKED_AT_BOOT","BLOCKED_AT_INSTALL","BLOCKED_AT_RENDERER","BLOCKED_AT_LAUNCH","BLOCKED_AT_SYSTEM_DIALOG","ADMISSION_ONLY","CAPTURES_PENDING_QA","FAIL_APP_CRASH","FAIL_APP_ANR")
        gate_result={
            "framework_ready":None if not resolved else gate_status!="BLOCKED_AT_BOOT",
            "package_installed":None if not resolved or gate_status in ("BLOCKED_AT_BOOT","BLOCKED_AT_RENDERER") else gate_status!="BLOCKED_AT_INSTALL",
            "focused_resumed_drawn_activity":None if not resolved or gate_status in ("BLOCKED_AT_BOOT","BLOCKED_AT_INSTALL","BLOCKED_AT_RENDERER") else gate_status in ("ADMISSION_ONLY","CAPTURES_PENDING_QA"),
            "visual_game_frame":"NOT_ESTABLISHED",
            "capture_review":"NEEDS_REVIEW" if any(valid_png(img) for img in images) else "NOT_CAPTURED",
            "fixed_scene_input":"NOT_RUN","game_frame_sequence":"NOT_RUN","pause_resume":"NOT_RUN",
            "exit_save_reentry":"NOT_RUN","game_crash_anr_free":False if crash["status"] else "NOT_ESTABLISHED","actual_game_renderer":"REVIEW_RAW_LOGS"
        }
        result={"game":args.game,"backend":args.backend,"status":status,"error":error,
                "crash_evidence":crash, "host_runtime_failure":host_failure, "shared_platform_fault":bool(crash["shared_platform_faults"]),
                "gates":gate_result,
                "compatibility_pass":False,"performance":{"status":"N/A","reason":"No validated fixed gameplay scene or real game-frame sample"},"sound":"NOT_TESTED", "runner_exit_code":0 if status in ("APK_PREFLIGHT_PASS","CAPTURES_PENDING_QA","ADMISSION_ONLY","NOT_SUPPORTED","NOT_RUN") else 1}
        if args.q03:
            result["q03_scene"]=cfg.get("q03_scene")
            result["performance"]=q03_performance or {"status":"N/A","reason":"No completed per-app sample"}
        write_json(args.out/"summary.json",result)
        with (args.out/"summary.csv").open("w") as stream:
            writer=csv.DictWriter(stream,fieldnames=["game","backend","status","compatibility_pass","sound"])
            writer.writeheader()
            writer.writerow({k:result[k] for k in writer.fieldnames})
        write_json(args.out/"manifest.json", {"schema":1,"game":game["id"],"backend":args.backend,
                 "status":status,"config":"config.json","summary":"summary.json","qa":"qa.json",
                 "artifacts":[str(p.relative_to(args.out)) for p in sorted(
                     list(args.out.glob("*"))+list((args.out/"android-trial/output").glob("*"))+
                     list((args.out/"android-trial").glob("engine.log"))) if p.is_file()]})
        print(json.dumps(result,indent=2))
    return 0 if status in ("APK_PREFLIGHT_PASS","CAPTURES_PENDING_QA","ADMISSION_ONLY","NOT_SUPPORTED","NOT_RUN") else 1

if __name__=="__main__":
    sys.exit(main())
