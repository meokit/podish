#!/usr/bin/env python3
import argparse, contextlib, functools, http.server, json, os, pathlib, subprocess, tempfile, threading, time
from playwright.sync_api import sync_playwright

ROOT = pathlib.Path(__file__).resolve().parent
class Handler(http.server.SimpleHTTPRequestHandler):
    def end_headers(self):
        self.send_header("Cross-Origin-Opener-Policy", "same-origin")
        self.send_header("Cross-Origin-Embedder-Policy", "require-corp")
        self.send_header("Cross-Origin-Resource-Policy", "same-origin")
        super().end_headers()
    def log_message(self,*a): pass

def main():
    p=argparse.ArgumentParser()
    p.add_argument('--mode',choices=['default','liftoff','optimized'],default='default')
    p.add_argument('--n',type=int,default=524288)
    p.add_argument('--repeats',type=int,default=3)
    p.add_argument('--warmups',type=int,default=2)
    p.add_argument('--variants',default='')
    p.add_argument('--handlers',default='1,4,16,64')
    p.add_argument('--patterns',default='cycle,random')
    p.add_argument('--dir',default='shared')
    p.add_argument('--families',action='store_true',help='Use extracted integer handlers in --dir')
    p.add_argument('--asm',action='store_true')
    p.add_argument('--tag',default='')
    p.add_argument('--chrome',default='/Applications/Google Chrome.app/Contents/MacOS/Google Chrome')
    a=p.parse_args()
    flags={'default':[], 'liftoff':['--liftoff-only'], 'optimized':['--no-liftoff']}[a.mode]
    if a.asm:flags+=['--print-wasm-code','--print-wasm-code-function-index=0']
    opts=dict(n=a.n,repeats=a.repeats,warmups=a.warmups,variants=a.variants.split(',') if a.variants else [],
              handlers=list(map(int,a.handlers.split(','))),patterns=a.patterns.split(','),dir=a.dir,families=a.families)
    if a.families:
        if a.n <= 0 or a.n % 16384:
            p.error("families requires --n to be a positive multiple of 16384")
        opts["runs"] = a.n // 16384
    server=http.server.ThreadingHTTPServer(('127.0.0.1',0),functools.partial(Handler,directory=ROOT))
    thread=threading.Thread(target=server.serve_forever,daemon=True);thread.start()
    base=f'http://127.0.0.1:{server.server_address[1]}/'
    tag='chrome-'+a.mode+(('-'+a.tag) if a.tag else '')+('-asm' if a.asm else '')
    log=ROOT/(tag+'.log')
    try:
      with tempfile.TemporaryDirectory(prefix='dispatch-chrome-') as profile, log.open('wb') as out:
        cmd=[a.chrome,'--headless=new','--user-data-dir='+profile,'--remote-debugging-port=0',
             '--no-first-run','--no-default-browser-check','--disable-background-networking','--disable-component-update',
             '--disable-default-apps','--disable-sync','--disable-gpu','--js-flags='+' '.join(flags),'about:blank']
        proc=subprocess.Popen(cmd,stdout=out,stderr=subprocess.STDOUT)
        try:
          portfile=pathlib.Path(profile)/'DevToolsActivePort'
          deadline=time.monotonic()+12
          while not portfile.exists():
            if proc.poll() is not None or time.monotonic()>deadline: raise RuntimeError(f'Chrome failed to start; log {log}')
            time.sleep(.05)
          endpoint='http://127.0.0.1:'+portfile.read_text().splitlines()[0]
          with sync_playwright() as pw:
            b=pw.chromium.connect_over_cdp(endpoint)
            page=b.contexts[0].pages[0]
            page.goto(base,timeout=12000)
            result=page.evaluate('''opts=>new Promise((resolve,reject)=>{
              const w=new Worker(opts.families ? "families/worker.mjs" : "bench-worker.mjs",{type:"module"});
              const timeout = setTimeout(() => {
                w.terminate();
                reject(new Error("Dispatch Worker timed out"));
              }, 120000);
              w.onmessage=e=>{clearTimeout(timeout);w.terminate();resolve(e.data)};
              w.onerror=e=>{clearTimeout(timeout);w.terminate();reject(e.message)};
              w.postMessage(opts);
            })''',opts)
            result.update(chromeVersion=b.version,mode=a.mode,flags=flags,opts=opts)
            (ROOT/(tag+'.json')).write_text(json.dumps(result,indent=2)+'\n')
            print(tag,b.version,'isolated=',result.get('crossOriginIsolated'),'rows=',len(result.get('rows',[])),
                  'errors=',[r for r in result.get('rows',[]) if 'error' in r],flush=True)
            b.close()
            if result.get("error") or any("error" in row for row in result.get("rows", [])) or not result.get("rows"):
                raise RuntimeError(f"Dispatch benchmark failed; see {tag}.json")
        finally:
          if proc.poll() is None:
            proc.terminate()
            try:proc.wait(5)
            except subprocess.TimeoutExpired:proc.kill();proc.wait()
    finally:server.shutdown();server.server_close()
if __name__=='__main__':main()
