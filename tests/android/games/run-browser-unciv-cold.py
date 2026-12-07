#!/usr/bin/env python3
"""Reviewed Unciv save/load with one OPFS volume and two independent workers."""
import argparse
import functools
import http.server
import importlib.util
import io
import json
from pathlib import Path
import re
import subprocess
import sys
import tarfile
import threading
import time
from urllib.parse import urlsplit

from run import CATALOG, digest, guest_script, inspect_apk
from PIL import Image
import q03_scene
from browser_geometry import BROWSER_WIDTH, BROWSER_HEIGHT, BROWSER_SIZE

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(REPO / "scripts"))
from serve_browserwasm import CoopCoepHandler

spec = importlib.util.spec_from_file_location("browser_scene", HERE / "run-browser-scene.py")
scene = importlib.util.module_from_spec(spec)
spec.loader.exec_module(scene)

QUOTA = 2 * 1024 ** 3
VOLUME = "unciv-round6-cold"
PAGE = """<!doctype html><meta charset="utf-8">
<canvas width="__DISPLAY_WIDTH__" height="__DISPLAY_HEIGHT__" style="touch-action:none"></canvas>
<script type="module">
import {createPodishWorkerClient} from '/src/worker-client.js';
import {desktopTouchHandlers} from '/src/desktop-touch.js';
const client = createPodishWorkerClient(), canvas = document.querySelector('canvas');
const handlers = desktopTouchHandlers({current:null}, client.writeTouch);
for (const [name, handler] of Object.entries(handlers))
    canvas.addEventListener(name.slice(2).toLowerCase(), handler);
client.onLog(() => {});
client.onError(error => {window.bootError=String(error);});
client.onControl(data => {
    if (data[0] === 2 && data.length >= 5)
        window.exitCode = new DataView(data.buffer, data.byteOffset).getInt32(1,true);
});
window.run = async (imagePath, volume, quota) => {
    try {
        const config = {version:1,name:'Unciv cold save QA',imagePath,
            memoryMiB:1536,orientation:'landscape',fps:30,
            dataVolumeId:volume,dataQuotaBytes:quota};
        await client.ready;
        client.attachDesktop(canvas,true);
        const result = JSON.parse(await client.invoke('StartAndroidDeviceWithWebGpu',
            [new URL(imagePath,location.href).href,JSON.stringify(config),24,80]));
        if (!result.ok) throw Error(result.error);
        client.startRunLoop();
    } catch(error) {window.bootError=String(error);}
};
window.stop = () => client.stopSession();
window.terminate = () => client.terminate();
</script>"""
PAGE = PAGE.replace("__DISPLAY_WIDTH__", str(BROWSER_WIDTH)).replace("__DISPLAY_HEIGHT__", str(BROWSER_HEIGHT))

SAVE_FILES = r'''
save_files() {
    find /data/user/0/com.unciv.app/files /data/media/0/Android/data/com.unciv.app/files -type f 2>/dev/null |
        grep -i '/SaveFiles/' | grep -vi 'autosave' | sort |
        while IFS= read -r path; do sha256sum "$path"; done
}
'''
OBSERVER = SAVE_FILES + r'''
emit COLD_OBSERVE_BEGIN
previous=''
for step in $(seq 1 240); do
    windows="$(timeout 8 dumpsys window)"
    activities="$(timeout 8 dumpsys activity activities)"
    if printf '%s\n' "$windows" | grep -F mCurrentFocus | grep -F "$PACKAGE/" &&
       printf '%s\n' "$activities" | grep -E 'topResumedActivity|mResumedActivity' | grep -F "$PACKAGE/"; then
        emit COLD_SCENE_READY "$step"
    else
        emit COLD_NOT_FOCUSED "$step"
    fi
    first="$(save_files)"
    if [ -n "$first" ] && [ "$first" != "$previous" ]; then
        timeout 30 sync
        rc=$?
        second="$(save_files)"
        if [ "$rc" = 0 ] && [ "$first" = "$second" ]; then
            emit COLD_SAVE_SYNC_BEGIN
            printf '%s\n' "$second"
            emit COLD_SAVE_SYNC_END
            previous="$second"
        fi
    fi
    sleep 5
done
emit COLD_OBSERVE_EXPIRED
'''
INSTALL = '''timeout 90 pm install --user 0 /system/etc/podish-game.apk
rc=$?
emit INSTALL_RC=$rc
[ "$rc" = 0 ] || exit "$rc"'''
FIRST = '''if timeout 20 pm path "$PACKAGE" | grep -q '^package:'; then
    emit COLD_FIRST_ALREADY_INSTALLED
    exit 1
fi
emit COLD_FIRST_NOT_INSTALLED
''' + INSTALL
COLD = SAVE_FILES + r'''
if ! timeout 20 pm path "$PACKAGE" | grep '^package:'; then
    emit COLD_PACKAGE_MISSING
    exit 1
fi
emit COLD_PACKAGE_PRESENT
emit COLD_PRELAUNCH_SAVE_BEGIN
save_files
emit COLD_PRELAUNCH_SAVE_END
'''

def prepare(args, game, mode):
    script = guest_script(game, "browser-angle", True, 0, cts_immersive_confirmed=(mode == "first"))
    assert script.count(INSTALL) == 1
    script = script.replace(INSTALL, FIRST if mode == "first" else COLD)
    marker = "echo 'GAME_ADMISSION CAPTURE_ON_HOST'"
    assert script.count(marker) == 1
    script = script.replace(marker, OBSERVER)
    (args.out / f"{mode}.sh").write_text(script)
    overlay = args.out / f"{mode}.tar"
    with tarfile.open(overlay, "w") as tar:
        info = tarfile.TarInfo("podish-desktop/home-probe.sh")
        data = script.encode()
        info.size, info.mode = len(data), 0o755
        tar.addfile(info, io.BytesIO(data))
        if mode == "first":
            info = tar.gettarinfo(str(args.apk), arcname="system/etc/podish-game.apk")
            info.uid = info.gid = 0
            info.uname = info.gname = "root"
            info.mode = 0o644
            with args.apk.open("rb") as f:
                tar.addfile(info, f)
    subprocess.run([sys.executable, str(REPO / "android/append-framework-overlay.py"),
                    str(args.base_image), str(overlay), str(args.out / mode)], check=True)

def snapshot(lines, label):
    """Only complete, guest-reported hash groups count; discard partial groups."""
    result = {}
    current = None
    for line in lines:
        if line == f"GAME_ADMISSION {label}_BEGIN":
            current = {}
        elif line == f"GAME_ADMISSION {label}_END" and current is not None:
            result, current = current, None
        elif current is not None:
            m = re.fullmatch(r"([0-9a-f]{64})\s+(/data/[^\r\n]+)", line)
            if m:
                current[m[2]] = m[1]
    return result

def guest_message_lines(value):
    """A guest kmsg event can contain several newline-separated SHA records."""
    tagged = False
    for line in value.splitlines():
        if "[guest kmsg]" in line:
            tagged = True
            yield re.sub(r"^<\d+>", "", line.split("[guest kmsg]", 1)[1].strip())
        elif tagged and re.fullmatch(r"[0-9a-f]{64}\s+/data/[^\r\n]+", line):
            yield line


def review_boot(args, context, origin, mode, expected=None):
    out = args.out / f"qa-{mode}"
    out.mkdir()
    page = context.new_page()
    lines = []
    actions = []
    stopped_exit = None
    page.set_default_timeout(15000)
    with (out / "console.log").open("w") as logs:
        def record(message):
            value = message.text
            logs.write(value + "\n")
            logs.flush()
            lines.extend(guest_message_lines(value))
        page.on("console", record)
        try:
            page.goto(origin + "/probe?rawwasm=1&imageCache=off")
            page.wait_for_function("typeof window.run === 'function'")
            page.evaluate("([path, volume, quota]) => window.run(path, volume, quota)",
                          [f"/{mode}/image.json", VOLUME, QUOTA])
            canvas = page.locator("canvas")
            deadline = time.monotonic() + 1800
            ready_count = 0
            step = 0
            request = None
            while time.monotonic() < deadline:
                error = page.evaluate("window.bootError || null")
                if error:
                    raise RuntimeError(error)
                if page.evaluate("window.exitCode !== undefined"):
                    raise RuntimeError("Guest exited before operator finish")
                focus = [x for x in lines if x.startswith(("GAME_ADMISSION COLD_SCENE_READY ",
                                                         "GAME_ADMISSION COLD_NOT_FOCUSED "))]
                if not focus or "COLD_SCENE_READY" not in focus[-1]:
                    page.wait_for_timeout(1000)
                    continue
                if mode == "cold":
                    before = snapshot(lines, "COLD_PRELAUNCH_SAVE")
                    if not expected or before != expected or "GAME_ADMISSION COLD_PACKAGE_PRESENT" not in lines:
                        raise RuntimeError("Cold prelaunch package/save hash gate failed")
                if request is None:
                    image = out / f"scene-{step:02d}.png"
                    canvas.screenshot(path=str(image))
                    with Image.open(image) as frame:
                        if frame.size != BROWSER_SIZE:
                            raise RuntimeError("Cold-save canvas geometry differs")
                    request = {"game":"unciv","scene_id":f"cold-{mode}","step":step,
                               "image":image.name,"sha256":digest(image),"guest_size":list(BROWSER_SIZE),"state":"app"}
                    q03_scene.write_json(out / f"scene-{step:02d}.request.json", request)
                    print(f"QA_REQUEST {out / f'scene-{step:02d}.request.json'}", flush=True)
                    ready_count = len(focus)
                approved = q03_scene.approval(out / f"scene-{step:02d}.approval.json", request, "browser-angle")
                if approved is None or not q03_scene.reviewed_image(out, request):
                    page.wait_for_timeout(1000)
                    continue
                kind = approved["action"]
                if kind == "finish":
                    saves = snapshot(lines, "COLD_SAVE_SYNC")
                    if not saves:
                        page.wait_for_timeout(1000)
                        continue
                    if mode == "first" and "GAME_ADMISSION COLD_FIRST_NOT_INSTALLED" not in lines:
                        raise RuntimeError("First package absence not proved")
                    if mode == "cold" and not all(saves.get(k) == v for k,v in expected.items()):
                        raise RuntimeError("Loaded manual save modified or missing")
                    actions.append({"request":request,"approval":approved,"result":"operator_finished"})
                    q03_scene.write_json(out / "actions.json", actions)
                    q03_scene.write_json(out / "save-hashes.json", saves)
                    if await_stop(page):
                        stopped_exit = page.evaluate("window.exitCode")
                        return saves
                    raise RuntimeError("Guest stop not acknowledged")
                if kind == "refresh":
                    result = "operator_refresh_no_input"
                else:
                    if len(focus) <= ready_count:
                        page.wait_for_timeout(1000)
                        continue
                    before = out / f"scene-{step:02d}-before.png"
                    canvas.screenshot(path=str(before))
                    if not scene.region_matches(out / request["image"], before, approved["target_box"]):
                        result = "target_changed_no_touch"
                    else:
                        if kind == "tap":
                            x,y = approved["tap"]
                            canvas.click(position={"x":x,"y":y})
                        else:
                            x,y,ex,ey = approved["swipe"]
                            box = canvas.bounding_box()
                            page.mouse.move(box["x"]+x,box["y"]+y)
                            page.mouse.down()
                            try:
                                for i in range(1,11):
                                    page.mouse.move(box["x"]+x+(ex-x)*i/10,box["y"]+y+(ey-y)*i/10)
                                    page.wait_for_timeout(approved["duration_ms"]/10)
                            finally:
                                page.mouse.up()
                        result = "real_canvas_" + kind
                actions.append({"request":request,"approval":approved,"result":result})
                q03_scene.write_json(out / "actions.json", actions)
                request = None
                step += 1
                page.wait_for_timeout(3000)
            raise RuntimeError("Cold save visual review deadline exceeded")
        finally:
            (out / "guest-markers.log").write_text("\n".join(lines)+"\n")
            page.evaluate("window.terminate?.()")
            page.close()
            if stopped_exit is not None:
                q03_scene.write_json(out / "stop.json", {"exit":stopped_exit,"worker_terminated":True})

def await_stop(page):
    if not page.evaluate("window.stop()"):
        return False
    page.wait_for_function("window.exitCode !== undefined", timeout=60000)
    return True

def main():
    from playwright.sync_api import sync_playwright
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("out","apk","build-tools","wwwroot","base-image","chrome"):
        parser.add_argument("--"+name, type=lambda s:Path(s).expanduser().resolve(), required=True)
    phases = parser.add_mutually_exclusive_group()
    phases.add_argument("--first-only", action="store_true",
                        help="Save, sync, stop and close Chrome; defer the cold boot to a later invocation")
    phases.add_argument("--cold-only", action="store_true",
                        help="Reuse the exact prior origin, profile and prepared cold image; never install")
    parser.add_argument("--allow-recovery-without-stop", action="store_true",
                        help="Observe cold recovery after a synced first boot failed to acknowledge stop; never count as clean closure")
    args = parser.parse_args()
    if args.out.is_relative_to(REPO):
        parser.error("Use new external evidence directory")
    game = next(g for g in CATALOG["games"] if g["id"]=="unciv")
    inputs = {"volumeId":VOLUME,"quotaBytes":QUOTA,
              "base_sha256":digest(args.base_image),"apk_sha256":digest(args.apk),
              "module_sha256":digest(args.wwwroot/"angle-webgpu/angle-webgpu.wasm"),
              "cold_overlay_contains_apk":False}
    port = 0
    first_stopped = False
    if args.cold_only:
        config = json.loads((args.out/"config.json").read_text())
        if any(config.get(k) != v for k,v in inputs.items()):
            raise ValueError("Cold run must use the original volume, quota and inputs")
        origin = urlsplit(config["origin"])
        if origin.scheme != "http" or origin.hostname != "127.0.0.1" or not origin.port:
            raise ValueError("Expected original loopback origin")
        port = origin.port
        first_out = args.out/"qa-first"
        first = snapshot((first_out/"guest-markers.log").read_text().splitlines(), "COLD_SAVE_SYNC")
        if not first:
            raise ValueError("No complete synced manual save in first guest")
        first_stopped = (first_out/"stop.json").is_file()
        if first_stopped:
            stop = json.loads((first_out/"stop.json").read_text())
            first_stopped = stop.get("worker_terminated") is True and type(stop.get("exit")) is int
            if json.loads((first_out/"save-hashes.json").read_text()) != first:
                raise ValueError("Synced save hashes differ from the first stop checkpoint")
        if not first_stopped and not args.allow_recovery_without_stop:
            raise ValueError("First boot did not record a clean stop; explicit recovery-only mode required")
        if not (args.out/"chrome-profile").is_dir() or not (args.out/"cold/image.json").is_file():
            raise ValueError("Original profile or cold fixture missing")
    else:
        if args.allow_recovery_without_stop:
            parser.error("--allow-recovery-without-stop requires --cold-only")
        args.out.mkdir(parents=True)
        inspect_apk(args.apk,game,args.build_tools,args.out)
        for mode in ("first","cold"):
            prepare(args, game, mode)
    class Handler(CoopCoepHandler):
        def translate_path(self, raw):
            path = urlsplit(raw).path
            for prefix, root in (("/src/", REPO/"Podish.Browser/frontend/src"),
                                 ("/public/", args.wwwroot),
                                 ("/first/", args.out/"first"), ("/cold/", args.out/"cold")):
                if path.startswith(prefix):
                    return str(root / Path(super().translate_path(path[len(prefix)-1:])).relative_to(args.wwwroot))
            return super().translate_path(raw)
        def do_GET(self):
            if urlsplit(self.path).path == "/probe":
                data = PAGE.encode()
                self.send_response(200)
                self.send_header("Content-Type","text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)
            else:
                try:
                    super().do_GET()
                except (BrokenPipeError, ConnectionResetError):
                    pass
        def log_message(self, *_):
            pass
    server = http.server.ThreadingHTTPServer(("127.0.0.1",port),functools.partial(Handler,directory=str(args.wwwroot)))
    thread = threading.Thread(target=server.serve_forever,daemon=True)
    thread.start()
    origin = f"http://127.0.0.1:{server.server_port}"
    if not args.cold_only:
        q03_scene.write_json(args.out/"config.json", {**inputs,"origin":origin})
    try:
        with sync_playwright() as pw:
            # Same origin/profile, no reuse of the Android session, page or worker.
            modes = ("cold",) if args.cold_only else ("first",) if args.first_only else ("first","cold")
            for mode in modes:
                context = pw.chromium.launch_persistent_context(str(args.out/"chrome-profile"),
                    executable_path=str(args.chrome),headless=True,ignore_default_args=["--use-angle"],
                    args=["--disable-background-networking"])
                try:
                    if mode=="first":
                        first = review_boot(args,context,origin,mode)
                        first_stopped = True
                    else:
                        second = review_boot(args,context,origin,mode,first)
                finally:
                    context.close()
        if not args.first_only:
            q03_scene.write_json(args.out/"result.json", {"first_synced":first,"cold_synced":second,
                "first_clean_stop":first_stopped,
                "status":"operator_reviewed_cold_load" if first_stopped else "recovery_only_unclean_first",
                "compatibility_pass":False})
    finally:
        server.shutdown()
        server.server_close()
        thread.join()

if __name__=="__main__":
    main()
