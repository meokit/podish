#!/usr/bin/env python3
"""Explicit, coordinated Chrome run only. --plan lists cases without launching."""
import argparse
import functools
import hashlib
import json
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import random
import subprocess
import threading
import time

def case(kind, count, variant, amount, trace=True, jit="exact"):
    return dict(kind=kind,count=count,variant=variant,amount=amount,trace=trace,jit=jit)

def cases(profile, repeats, seed):
    if profile == "smoke":
        variants = [
            case("io",0,"5ms",8), case("io",2,"5ms",8), case("fair",2,"equal",40_000),
            case("callback",0,"burst",8), case("timer",0,"10ms",8),
            case("io",0,"retry",130), case("fair",2,"equal",40_000,True,"off")
        ]
    else:
        variants = [case("fair",n,"equal",40_000) for n in (2,4,8,16)]
        variants += [case("fair",n,v,40_000) for n in (2,4,8) for v in ("sys1","sys16")]
        variants += [case("fair",4,"tty",40_000),case("fair",8,"equal",40_000,False)]
        variants += [case("io",n,v,24) for n in (0,2,4,8,16) for v in ("5ms","20ms","burst")]
        variants += [case("io",8,"5ms",24,False)]
        variants += [case("callback",n,"5ms",24) for n in (0,2,8,16)]
        variants += [case("timer",n,"10ms",24) for n in (0,4,16)]
    rng=random.Random(seed)
    all_cases=[]
    for rep in range(repeats):
        order=variants.copy()
        rng.shuffle(order)
        all_cases.extend(dict(c,rep=rep,seed=seed+rep) for c in order)
    return all_cases

def main():
    p=argparse.ArgumentParser()
    p.add_argument("--profile",choices=("smoke","full"),default="smoke")
    p.add_argument("--repeats",type=int)
    p.add_argument("--seed",type=int,default=20261208)
    p.add_argument("--plan",action="store_true")
    p.add_argument("--execute",action="store_true",help="ONLY after coordinator grants exclusive slot")
    p.add_argument("--site",type=Path,help="published wwwroot with benchmark modules and _framework")
    p.add_argument("--chrome",type=Path,help="explicit authorized Chrome executable")
    p.add_argument("--out",type=Path,help="new external evidence directory")
    p.add_argument("--wall-budget-s",type=int,default=720)
    a=p.parse_args()
    repeats=a.repeats if a.repeats is not None else (1 if a.profile=="smoke" else 5)
    if not 1<=repeats<=10 or not 1<=a.wall_budget_s<=1800: p.error("bounded repetitions/budget")
    planned=cases(a.profile,repeats,a.seed)
    if a.plan:
        print(json.dumps(dict(profile=a.profile,count=len(planned),cases=planned),indent=2))
        return 0
    if not a.execute or not all((a.site,a.chrome,a.out)):
        p.error("Use --plan now; --execute --site --chrome --out only in an authorized exclusive browser slot")
    site=a.site.resolve(); out=a.out.resolve()
    repo=Path(__file__).resolve().parents[2]
    if out==repo or repo in out.parents: p.error("evidence must be outside repository")
    if not all((site/name).is_file() for name in ("index.html", "bench-page.mjs","_framework/dotnet.js")):
        p.error("site is not a published scheduler benchmark")
    if not a.chrome.is_file(): p.error("Chrome executable missing")
    out.mkdir(parents=True,exist_ok=False)
    # Localhost only, same cross-origin isolation headers as production.
    # Do not turn off certificate checking, Chromium sandbox or web security.
    class Handler(SimpleHTTPRequestHandler):
        extensions_map = {**SimpleHTTPRequestHandler.extensions_map, ".mjs":"text/javascript", ".wasm":"application/wasm"}
        def end_headers(self):
            self.send_header("Cross-Origin-Opener-Policy","same-origin")
            self.send_header("Cross-Origin-Embedder-Policy","require-corp")
            self.send_header("Cross-Origin-Resource-Policy","same-origin")
            super().end_headers()
        def log_message(self,*_): pass
    server=ThreadingHTTPServer(("127.0.0.1",0),functools.partial(Handler,directory=str(site)))
    thread=threading.Thread(target=server.serve_forever,daemon=True)
    thread.start()
    from playwright.sync_api import sync_playwright
    metadata=dict(profile=a.profile,repeats=repeats,seed=a.seed,planned=planned,
        git=subprocess.check_output(["git","rev-parse","HEAD"],text=True).strip(),
        framework_sha256={x.name:hashlib.sha256(x.read_bytes()).hexdigest()
                          for x in sorted((site/"_framework").iterdir()) if x.is_file()},
        launch=dict(headless=True,chromium_sandbox=True,args=["--disable-gpu"]))
    (out/"environment.json").write_text(json.dumps(metadata,indent=2)+"\n")
    start=time.monotonic(); failures=0
    try:
        with sync_playwright() as pw:
            browser=pw.chromium.launch(executable_path=str(a.chrome.resolve()),headless=True,
                chromium_sandbox=True,args=["--disable-gpu"])
            try:
                metadata["browserVersion"]=browser.version
                context=browser.new_context()
                page=context.new_page()
                console_log=(out/"console.jsonl").open("w")
                try:
                    page.on("console",lambda message: (console_log.write(json.dumps({"type":message.type,"text":message.text})+"\n"),console_log.flush()))
                    page.on("pageerror",lambda error: (console_log.write(json.dumps({"type":"pageerror","text":str(error)})+"\n"),console_log.flush()))
                    page.goto(f"http://127.0.0.1:{server.server_port}/index.html")
                    page.wait_for_function("typeof window.runCase === 'function'",timeout=15000)
                    metadata["environment"]=page.evaluate("window.schedulerBenchEnvironment()")
                    (out/"environment.json").write_text(json.dumps(metadata,indent=2)+"\n")
                    with (out/"manifest.jsonl").open("w") as manifest:
                        for index,spec in enumerate(planned):
                            name=f"{index:03d}-{spec['kind']}-{spec['count']}-{spec['variant']}-{spec['trace']}-r{spec['rep']}"
                            if time.monotonic()-start>=a.wall_budget_s:
                                result=dict(spec=spec,ok=False,errors=["not_run: suite wall budget"])
                            else:
                                try:
                                    result=page.evaluate("spec => window.runCase(spec)",spec)
                                except Exception as e:
                                    result=dict(spec=spec,ok=False,errors=[f"page/runner: {e}"])
                            (out/(name+".json")).write_text(json.dumps(result,indent=2)+"\n")
                            row=dict(name=name,spec=spec,ok=result.get("ok",False),errors=result.get("errors",[]),
                                     clockWarning=result.get("clockWarning"))
                            manifest.write(json.dumps(row)+"\n");manifest.flush()
                            failures+=not row["ok"]
                            print(name, row["ok"], row["errors"],flush=True)
                            if time.monotonic()-start<a.wall_budget_s: time.sleep(.04)
                finally:
                    console_log.close()
                    context.close()
            finally:
                browser.close()
    except Exception as e:
        (out/"startup-or-run-error.json").write_text(json.dumps({"error":str(e)},indent=2)+"\n")
        return 1
    finally:
        server.shutdown();server.server_close()
    return 1 if failures else 0

if __name__=="__main__": raise SystemExit(main())
