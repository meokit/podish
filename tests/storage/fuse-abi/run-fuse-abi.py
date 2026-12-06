#!/usr/bin/env python3
"""Independent normal Linux FUSE device readiness and real libfuse MT ABI gates."""
from __future__ import annotations
import argparse
from functools import partial
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import re
import shlex
import subprocess
import sys
from threading import Thread
import time
from urllib.parse import urlsplit

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

PAGE = r"""<!doctype html><meta charset="utf-8"><pre></pre>
<script type="module">
import {createPodishWorkerClient} from '/src/worker-client.js';
const client = createPodishWorkerClient();
const result = document.querySelector('pre');
const decoder = new TextDecoder();
client.onOutput((_, data) => result.textContent += decoder.decode(data, {stream:true}));
client.onControl(data => {
  if(data[0]===2 && data.length>=5)
    result.dataset.exit=new DataView(data.buffer,data.byteOffset).getInt32(1,true);
});
client.onError(error=>result.dataset.error=String(error));
window.run=async (phase,command)=>{
  try {
    const s=JSON.parse(await client.invoke('StartPersistentStoredImageShell',
      [new URL('/fixture/image.json',location.href).href,'fuse-abi-'+phase,67108864,24,100]));
    if(!s.ok) throw Error(s.error);
    client.startRunLoop();
    if(await client.writeInput(new TextEncoder().encode(command))<=0)
      throw Error('input not accepted');
  } catch(e) { result.dataset.error=String(e); }
};
window.stop=()=>client.terminate();
</script>"""


def is_pass(phase, code, text, error=None):
    if code != 0 or error:
        return False
    lines = {line.strip() for line in text.splitlines()}
    if phase in ("poll", "epoll", "epoll-edge", "epoll-oneshot", "clone"):
        return f"FUSE_READY_PASS {phase}" in lines and "FUSE_READY_INIT_READABLE_THEN_EMPTY" in lines
    for line in lines:
        match = re.fullmatch(rf"FUSE_MT_PASS {phase} tids=(\d+) peak=(\d+) reads=(\d+)", line)
        if match and int(match[1]) >= 2 and int(match[2]) >= 2 and int(match[3]) >= 4:
            return True
    return False


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--image",type=Path,required=True)
    p.add_argument("--out",type=Path,required=True)
    p.add_argument("--dotnet",type=Path)
    p.add_argument("--cli",type=Path)
    p.add_argument("--wwwroot",type=Path)
    p.add_argument("--chrome",default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    p.add_argument("--phase",action="append",choices=("poll","epoll","epoll-edge","epoll-oneshot","clone","mt","mt-clone"))
    p.add_argument("--deadline",type=float,default=30)
    args=p.parse_args()
    if not args.wwwroot and not (args.dotnet and args.cli):
        p.error("Specify either Browser --wwwroot or Native --dotnet and --cli")
    if args.wwwroot and (args.dotnet or args.cli):
        p.error("Choose one platform only")
    if not 5<=args.deadline<=120:
        p.error("Deadline outside supported bounded range")
    args.out.mkdir(parents=True,exist_ok=False)
    guest=(HERE/"guest-phase.sh").read_text()
    results=[]
    phases=args.phase or ("poll","epoll","epoll-edge","epoll-oneshot","clone","mt","mt-clone")

    def save(phase,code,text,error,seconds):
        result=dict(phase=phase,code=code,error=error,seconds=seconds,
                    passed=is_pass(phase,code,text,error),
                    clone_optional_unsupported=phase=="clone" and code==77)
        results.append(result)
        (args.out/f"{phase}.log").write_text(text)
        (args.out/"results.json").write_text(json.dumps(results,indent=2))
        print(json.dumps(result),flush=True)

    if not args.wwwroot:
        for phase in phases:
            trial=args.out/phase
            trial.mkdir()
            volume=trial/"volume";volume.mkdir()
            command=[str(args.dotnet.resolve()),str(args.cli.resolve()),"run","--rm","--network","private",
                     "--fs-backend","layerfs","--data-volume",f"{volume.resolve()}:/data",
                     "--data-volume-format","persistentfs","--data-quota-bytes","67108864",
                     "--tmpfs","/run","--tmpfs","/tmp",str(args.image.resolve()),"/bin/sh","-c",
                     guest,"phase",phase]
            t0=time.monotonic()
            error=None
            try:
                run=subprocess.run(command,cwd=trial,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,timeout=args.deadline)
                text=run.stdout.decode("utf-8","replace");code=run.returncode
            except subprocess.TimeoutExpired as exc:
                text=(exc.stdout or b"").decode("utf-8","replace");code=124;error="deadline expired"
            save(phase,code,text,error,time.monotonic()-t0)
    else:
        from playwright.sync_api import sync_playwright
        class Handler(CoopCoepHandler):
            def translate_path(self,raw):
                path=urlsplit(raw).path
                if path.startswith("/fixture/"):
                    return str(args.image/path.removeprefix("/fixture/"))
                if path.startswith("/src/"):
                    return str(ROOT/"Podish.Browser/frontend/src"/path.removeprefix("/src/"))
                if path.startswith("/public/"):
                    return super().translate_path(path.removeprefix("/public"))
                return super().translate_path(path)
            def do_GET(self):
                if urlsplit(self.path).path=="/probe":
                    data=PAGE.encode()
                    self.send_response(200);self.send_header("Content-Type","text/html")
                    self.send_header("Content-Length",str(len(data)));self.end_headers();self.wfile.write(data)
                    return
                try: return super().do_GET()
                except (BrokenPipeError,ConnectionResetError): pass
            def log_message(self,*_): pass

        with ThreadingHTTPServer(("127.0.0.1",0),partial(Handler,directory=str(args.wwwroot))) as server:
            thread=Thread(target=server.serve_forever,daemon=True);thread.start()
            try:
                with sync_playwright() as pw:
                    browser=pw.chromium.launch(executable_path=args.chrome,headless=True)
                    context=browser.new_context()
                    for phase in phases:
                        page=context.new_page();logs=[]
                        page.on("console",lambda event:logs.append(event.text))
                        page.on("pageerror",lambda error:logs.append(str(error)))
                        t0=time.monotonic(); error=None;code=None;text=""
                        try:
                            page.goto(f"http://127.0.0.1:{server.server_port}/probe?rawwasm=1&imageCache=off",wait_until="domcontentloaded")
                            page.wait_for_function("typeof window.run==='function'")
                            command="sh -c "+shlex.quote(guest)+" phase "+shlex.quote(phase)+"; exit $?\n"
                            page.evaluate("args=>{void window.run(...args);}",[phase,command])
                            page.wait_for_function("document.querySelector('pre').dataset.exit!==undefined || document.querySelector('pre').dataset.error!==undefined",
                                                   timeout=int(args.deadline*1000))
                            locator=page.locator("pre")
                            text=locator.inner_text();code=locator.get_attribute("data-exit")
                            code=int(code) if code is not None else None
                            error=locator.get_attribute("data-error")
                        except Exception as exc:
                            error=str(exc)
                            try:text=page.locator("pre").inner_text(timeout=1000)
                            except Exception:pass
                        finally:
                            try: page.evaluate("window.stop?.()")
                            except Exception:pass
                            page.close()
                            (args.out/f"{phase}-console.log").write_text("\n".join(logs))
                            save(phase,code,text,error,time.monotonic()-t0)
                    context.close();browser.close()
            finally:
                server.shutdown();thread.join()
    if not all(row["passed"] for row in results):
        raise SystemExit(1)

if __name__=="__main__":
    main()
