#!/usr/bin/env python3
"""Isolate host scheduling and raw JSPI latency, never enter live CLR frames."""
import argparse
import hashlib
import json
from pathlib import Path
import random
import statistics
import subprocess
from playwright.sync_api import sync_playwright

p = argparse.ArgumentParser()
p.add_argument("--clang", required=True, type=Path)
p.add_argument("--chrome", required=True, type=Path)
p.add_argument("--out", required=True, type=Path)
a = p.parse_args()
root = Path(__file__).resolve().parent
out = a.out.resolve()
if out == root.parents[2] or root.parents[2] in out.parents:
    p.error("evidence must be outside repository")
out.mkdir(parents=True, exist_ok=False)
wasm = out / "probe.wasm"
subprocess.run([str(a.clang), "--target=wasm32-unknown-unknown", "-O2", "-nostdlib",
                "-Wl,--no-entry", str(root/"probe.c"), "-o", str(wasm)], check=True)
rng = random.Random(20261209)
plan = []
for rep in range(7):
    kinds = [("microtask", 10000), ("message", 1000), ("timer", 64)]
    rng.shuffle(kinds)
    for wait,n in kinds:
        modes = ["js", "jspi"]
        rng.shuffle(modes)
        for mode in modes:
            plan.append(dict(rep=rep,wait=wait,mode=mode,n=n))
meta = dict(plan=plan, wasm_sha256=hashlib.sha256(wasm.read_bytes()).hexdigest(),
            js_sha256=hashlib.sha256((root/"probe.mjs").read_bytes()).hexdigest())
(out/"environment.json").write_text(json.dumps(meta,indent=2))
rows = []
try:
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=str(a.chrome), headless=True,
                                     chromium_sandbox=True,args=["--disable-gpu"])
        try:
            page = browser.new_page()
            page.expose_function("recordTrial", lambda row: (
                rows.append(row), (out/"rows.json").write_text(json.dumps(rows,indent=2)), None)[-1])
            meta["browser"] = browser.version
            (out/"environment.json").write_text(json.dumps(meta,indent=2))
            page.evaluate("""async ({source, bytes, plan}) => {
                const url = URL.createObjectURL(new Blob([source], {type:"text/javascript"}));
                const worker = new Worker(url);
                try {
                    await new Promise((resolve, reject) => {
                        const timer = setTimeout(() => reject(Error("probe timeout")), 90000);
                        worker.onerror = e => {clearTimeout(timer); reject(Error(e.message));};
                        let records = Promise.resolve();
                        worker.onmessage = ({data}) => {
                            if (data.error) {clearTimeout(timer); reject(Error(data.error));}
                            else if (data.done) {clearTimeout(timer); records.then(resolve, reject);}
                            else records = records.then(() => window.recordTrial(data));
                        };
                        worker.postMessage({bytes:Uint8Array.from(bytes), plan});
                    });
                } finally { worker.terminate(); URL.revokeObjectURL(url); }
            }""", dict(source=(root/"probe.mjs").read_text(),bytes=list(wasm.read_bytes()),plan=plan))
        finally:
            browser.close()
except Exception as e:
    (out/"failure.txt").write_text(str(e))
    raise
assert len(rows) == len(plan) and [r["c"] for r in rows] == plan
summary = {}
for wait in ("microtask","message","timer"):
    for mode in ("js","jspi"):
        values = [r["ms"]*1000/r["c"]["n"] for r in rows
                  if r["c"]["wait"]==wait and r["c"]["mode"]==mode]
        summary[f"{wait}/{mode}"] = dict(n=len(values),median_us=statistics.median(values),
                                          min_us=min(values),max_us=max(values))
(out/"summary.json").write_text(json.dumps(summary,indent=2))
print(json.dumps(summary,indent=2))
