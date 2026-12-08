#!/usr/bin/env python3
"""Real ANGLE nested-worker code with a tiny ordinary synthetic draw."""
import argparse
import functools
import http.server
from pathlib import Path
import shutil
import sys
import threading
from playwright.sync_api import sync_playwright

HERE=Path(__file__).resolve().parent
sys.path.insert(0,str(HERE.parents[1]/"scripts"))
from serve_browserwasm import CoopCoepHandler
from webgpu_inspector_capture import prepare_capture,save_capture,capture_summary
import json

HTML='''<!doctype html><canvas width="96" height="64"></canvas>
<script type="module">
const wait=ms=>new Promise(r=>setTimeout(r,ms));
try {
    const worker=new Worker("./angle-webgpu-worker.mjs",{type:"module"});
    const canvas=document.querySelector("canvas").transferControlToOffscreen();
    const ready=await new Promise((resolve,reject)=>{
        worker.onmessage=e=>{if(typeof e.data?.ready==="boolean")resolve(e.data.ready);};
        worker.onerror=reject;
        worker.postMessage({prepare:true,canvas},[canvas]);
    });
    if(!ready)throw new Error("ANGLE not ready");
    async function op(displayOp,id,first,second){
        const response=new SharedArrayBuffer(8), result=new Int32Array(response);
        worker.postMessage({displayOp,id,first,second,response});
        for(let i=0;i<500&&!Atomics.load(result,0);i++)await wait(10);
        if(result[0]!==3)throw new Error("ANGLE operation failed "+displayOp);
        return result[1];
    }
    const id=await op(1,0,96,64);
    if(id<=0 || await op(2,id,0xff609020,0xff101020)!==0 || await op(3,id,0,0)!==0)
        throw new Error("draw/present failed");
    window.drawComplete=true;
} catch(e){window.drawError=String(e);console.error(e)}
</script>'''


def main():
    p=argparse.ArgumentParser(description=__doc__)
    for n in ("out","wwwroot","bundle","chrome"):
        p.add_argument("--"+n,type=lambda s:Path(s).expanduser().resolve(),required=True)
    a=p.parse_args()
    if a.out.is_relative_to(HERE.parents[1]): p.error("Use external output")
    a.out.mkdir(parents=True)
    root=a.out/"wwwroot";root.mkdir()
    for name in ("angle-webgpu-worker.mjs","angle-webgpu-probe.mjs","angle-webgpu-display.mjs","angle-webgpu-gles.mjs"):
        shutil.copyfile(a.wwwroot/name,root/name)
    if (a.wwwroot/"gles-contract.mjs").exists():
        shutil.copyfile(a.wwwroot/"gles-contract.mjs",root/"gles-contract.mjs")
    shutil.copytree(a.wwwroot/"angle-webgpu",root/"angle-webgpu")
    config=prepare_capture(root,a.bundle,[(96,64)],presents=1)
    (a.out/"config.json").write_text(json.dumps(config,indent=2)+"\n")
    (root/"index.html").write_text(HTML)
    class Handler(CoopCoepHandler):
        def do_POST(self): save_capture(self,a.out)
    server=http.server.ThreadingHTTPServer(("127.0.0.1",0),functools.partial(Handler,directory=str(root)))
    thread=threading.Thread(target=server.serve_forever,daemon=True);thread.start()
    try:
        with sync_playwright() as p:
            browser=p.chromium.launch(executable_path=str(a.chrome),headless=True,
                                     ignore_default_args=["--use-angle"],args=["--disable-background-networking"])
            try:
                page=browser.new_page()
                with (a.out/"console.log").open("w") as log:
                    page.on("console",lambda m:(log.write(m.text+"\n"),log.flush()))
                    page.on("pageerror",lambda e:(log.write(str(e)+"\n"),log.flush()))
                    page.goto(f"http://127.0.0.1:{server.server_port}/",timeout=30000)
                    page.wait_for_function("window.drawComplete || window.drawError",timeout=30000)
                    if page.evaluate("window.drawError"): raise RuntimeError(page.evaluate("window.drawError"))
                    page.locator("canvas").screenshot(path=str(a.out/"canvas.png"))
                    for _ in range(30):
                        page.wait_for_timeout(1000)
                        log.flush()
                        if "PODISH_INSPECTOR_SAVED" in (a.out/"console.log").read_text(): break
                    else: raise RuntimeError("Inspector did not save capture")
            finally: browser.close()
    finally:
        server.shutdown();server.server_close();thread.join()
    from PIL import Image
    picture=Image.open(a.out/"canvas.png").convert("RGB")
    summary=capture_summary(a.out/"target.wgpuc")
    summary["canvas"]={"size":picture.size,"center":picture.getpixel((48,32)),
                       "corner":picture.getpixel((0,0))}
    summary["pass"]=(picture.size==(96,64) and summary["canvas"]["center"]==(32,144,96)
                     and summary["canvas"]["corner"]==(32,16,16)
                     and summary["methods"].get("draw",0)>=1
                     and summary["methods"].get("submit",0)>=1
                     and not summary["validation_errors"])
    (a.out/"summary.json").write_text(json.dumps(summary,indent=2)+"\n")
    if not summary["pass"]:
        raise RuntimeError("Synthetic capture/draw gate failed")
    print(a.out/"target.wgpuc")


if __name__=="__main__":main()
