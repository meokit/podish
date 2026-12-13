#!/usr/bin/env python3
"""End-to-end check for the Android software-display preflight and first frame.

Starts a prepared Browser image through the published app (`StartAndroidDevice`)
with no diagnostic overlay layered on the image. With `--expect error` the run
must fail before /init with the HWC path and fix in the message; with
`--expect frame` it must present a Wayland frame, which is saved with its canvas
statistics.
"""
import argparse
import functools
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import sys
import time
from threading import Thread
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
sys.path.insert(0, str(ROOT / "tests/tailnet"))
from serve_browserwasm import CoopCoepHandler  # noqa: E402
from static_files import StaticRoutes  # noqa: E402

PAGE = r"""<!doctype html><meta charset=utf-8><link rel=icon href=data:,>
<canvas width=960 height=540 style="border:1px solid #333"></canvas><pre style="font:10px monospace"></pre>
<script type=module>
import {createPodishWorkerClient, setDefaultVcpus} from '/src/worker-client.js';
import {policy} from '/src/android-device-config.js';
setDefaultVcpus(policy.vcpus);
const client=createPodishWorkerClient(), dec=new TextDecoder();
const ev=window.evidence={started:false,result:null,startMs:null,frames:0,output:'',logs:[],errors:[],terminals:[]};
const pre=document.querySelector('pre');
client.onOutput((_,d)=>{ev.output+=dec.decode(d,{stream:true}); if(ev.output.length>200000)ev.output=ev.output.slice(-200000);});
client.onLog((level,m)=>{if(ev.logs.length<20000)ev.logs.push(m);});
client.onError(e=>ev.errors.push(String(e)));
client.onFrame(()=>{ev.frames++;});
client.onControl(payload=>{
    if(!payload || payload[0]!==2 || payload.length<5) return;
    const view=new DataView(payload.buffer,payload.byteOffset,payload.byteLength);
    const code=view.getInt32(1,true);
    const storageStatus=payload.length>=6?payload[5]:-1;
    let storageMessage='';
    if(payload.length>6){try{storageMessage=new TextDecoder().decode(payload.subarray(6));}catch{}}
    ev.terminals.push({code,storageStatus,storageMessage,at:performance.now()});
});
client.attachDesktop(document.querySelector('canvas'));
window.start=async(imageUrl,config,forcePending,closeDelay)=>{
    try{
        await client.ready;
        const t=performance.now();
        const r=JSON.parse(await client.invoke('StartAndroidDevice',[imageUrl,config,24,80]));
        ev.result=r; ev.startMs=performance.now()-t;
        if(r.ok){
            if(forcePending)
                ev.forced=await client.invoke('SetForcePendingTerminalForTest',[true]);
            if(closeDelay>0)
                ev.closeDelay=await client.invoke('SetCloseDelayForTest',[closeDelay]);
            client.startRunLoop(); ev.started=true;
        }
    }catch(e){ev.errors.push(String(e));}
};
window.armStopTimer=(ms)=>{
    ev.stopTimerFired=false;
    clearTimeout(ev.stopTimer);
    ev.stopTimer=setTimeout(()=>{ev.stopTimerFired=true;},ms);
};
window.stopAndBlock=async(preMs, postMs)=>{
    // First keep the ring consumer (this page) busy while the guest is still
    // running, so boot output fills the output ring. Then request the stop and
    // stay blocked past the managed retry window so the terminal packet must
    // take the explicit handover path.
    let end=performance.now()+preMs;
    while(performance.now()<end){}
    try{ await client.stopSession(); }catch(e){ ev.errors.push(String(e)); }
    end=performance.now()+postMs;
    while(performance.now()<end){}
};
window.canvasStats=()=>{
    const c=document.querySelector('canvas'),ctx=c.getContext('2d');
    if(!c.width||!c.height)return null;
    const d=ctx.getImageData(0,0,c.width,c.height).data,seen=new Set();
    let r=0,g=0,b=0,n=0;
    for(let i=0;i<d.length;i+=4*97){seen.add((d[i]<<16)|(d[i+1]<<8)|d[i+2]);r+=d[i];g+=d[i+1];b+=d[i+2];n++;}
    return {width:c.width,height:c.height,uniqueColors:seen.size,samples:n,
        mean:[Math.round(r/n),Math.round(g/n),Math.round(b/n)]};
};
</script>"""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--wwwroot", type=Path, required=True)
    parser.add_argument("--image-store", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--expect", choices=("error", "frame"), required=True)
    parser.add_argument("--force-pending-terminal", action="store_true",
                        help="qualification publish: force the terminal onto the explicit take path")
    parser.add_argument("--close-delay", type=int, default=0,
                        help="qualification publish: delay the storage close by this many ms")
    parser.add_argument("--page-kill-ms", type=int, default=15000,
                        help="model the UI stop timer; the run fails if it fires before the terminal")
    parser.add_argument("--exercise-terminal", action="store_true",
                        help="after the first content frame, stop the guest while blocking the "
                             "page and require exactly one terminal packet")
    parser.add_argument("--timeout", type=int, default=600)
    parser.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=False, mode=0o700)
    image_store = args.image_store.resolve()
    routes = StaticRoutes([("/fixture/", image_store),
                           ("/spec/android/", ROOT / "spec/android"),
                           ("/src/", ROOT / "Podish.Browser/frontend/src"),
                           ("/public/", args.wwwroot)])

    class Handler(CoopCoepHandler):
        def translate_path(self, raw):
            return routes.translate(self, raw)

        def do_GET(self):
            if urlsplit(self.path).path == "/probe":
                payload = PAGE.encode()
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)
                return
            try:
                super().do_GET()
            except (BrokenPipeError, ConnectionResetError):
                pass

        def log_message(self, *_):
            pass

    config = json.dumps({"version": 1, "name": "P0 verify",
                         "imagePath": "/fixture/image.json", "memoryMiB": 1536,
                         "orientation": "landscape", "fps": 30})
    result = {"expect": args.expect, "imageStore": str(image_store), "config": json.loads(config)}

    class Server(ThreadingHTTPServer):
        request_queue_size = 128

    with Server(("127.0.0.1", 0), functools.partial(Handler, directory=str(args.wwwroot))) as server, \
            sync_playwright() as pw:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        browser = pw.chromium.launch(executable_path=args.chrome)
        page = browser.new_page(viewport={"width": 1000, "height": 640})
        console_errors = []
        workers = []
        page.on("worker", lambda worker: workers.append(worker.url))
        page.on("pageerror", lambda error: console_errors.append(str(error)))
        page.on("console", lambda message: console_errors.append(message.text)
                if message.type == "error" else None)
        try:
            page.goto(f"http://127.0.0.1:{server.server_port}/probe")
            page.wait_for_function("typeof window.start==='function'")
            image_url = f"http://127.0.0.1:{server.server_port}/fixture/image.json"
            page.evaluate("([u,c,f,d])=>{void window.start(u,c,f,d)}",
                          [image_url, config, args.force_pending_terminal, args.close_delay])
            started = time.monotonic()
            first_frame_at = None
            content_ok = False
            while time.monotonic() - started < args.timeout:
                evidence = page.evaluate("window.evidence")
                if evidence["result"] is not None:
                    result["result"] = evidence["result"]
                    result["startMs"] = round(evidence["startMs"], 1)
                    result["frames"] = evidence["frames"]
                    result["errors"] = evidence["errors"]
                    if args.expect == "error":
                        break
                    if evidence["frames"] > 0 and first_frame_at is None:
                        first_frame_at = round(time.monotonic() - started, 1)
                        result["firstFrameSeconds"] = first_frame_at
                    if evidence["frames"] > 0:
                        # A presented frame can still be a uniform clear. Only a
                        # frame with actual content proves the guest rendered.
                        stats = page.evaluate("window.canvasStats()")
                        if stats and stats.get("uniqueColors", 0) > 4 and sum(stats.get("mean", [0])) > 3:
                            content_ok = True
                            result["contentReadySeconds"] = round(time.monotonic() - started, 1)
                            break
                if evidence["errors"]:
                    result["errors"] = evidence["errors"]
                    break
                page.wait_for_timeout(500)
            result["contentReady"] = content_ok
            if args.exercise_terminal and content_ok:
                page.evaluate(f"window.armStopTimer({args.page_kill_ms})")
                page.evaluate("window.stopAndBlock(0, 0)")
                deadline = time.monotonic() + 60
                while time.monotonic() < deadline:
                    if page.evaluate("window.evidence.terminals.length") > 0:
                        break
                    page.wait_for_timeout(250)
                result["terminals"] = page.evaluate("window.evidence.terminals")
                result["stopTimerFired"] = page.evaluate("window.evidence.stopTimerFired")
                result["terminalHoldLogged"] = any(
                    "held for the explicit take path" in line
                    for line in page.evaluate("window.evidence.logs"))
            result["frames"] = page.evaluate("window.evidence.frames")
            result["guestOutputTail"] = page.evaluate("window.evidence.output")[-4000:]
            result["canvasStats"] = page.evaluate("window.canvasStats()")
            page.locator("canvas").screenshot(path=args.out / "final.png", timeout=15000)
        finally:
            result["cpuWorkers"] = sum("/dotnet.native." in url or "/podish-worker.mjs" in url for url in workers)
            result["pageErrors"] = console_errors
            (args.out / "result.json").write_text(json.dumps(result, indent=2) + "\n")
            try:
                page.evaluate("window.stop?.()")
            except Exception:
                pass
            browser.close()
            server.shutdown()
            thread.join()
    print(json.dumps(result, indent=2))
    ok = False
    if args.expect == "error":
        text = (result.get("result") or {}).get("error", "")
        ok = (result.get("result") or {}).get("ok") is False and \
             "/vendor/lib64/hw/hwcomposer.podish.so" in text and "build-wayland-hwc.sh" in text and \
             result.get("frames") == 0
    else:
        ok = bool(result.get("result", {}).get("ok")) and result.get("frames", 0) > 0 \
            and result.get("contentReady") is True
        if args.exercise_terminal:
            terminals = result.get("terminals") or []
            ok = ok and len(terminals) == 1 and "storageStatus" in terminals[0] \
                and result.get("stopTimerFired") is False
    print("PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
