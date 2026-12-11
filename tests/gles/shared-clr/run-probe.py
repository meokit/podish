#!/usr/bin/env python3
"""Launch the isolated CoreCLR owned-allocation fixture, not a Guest."""
import argparse
import functools
import hashlib
import json
import threading
from pathlib import Path
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer

from playwright.sync_api import sync_playwright

p = argparse.ArgumentParser()
p.add_argument("--site", type=Path, required=True)
p.add_argument("--chrome", required=True)
p.add_argument("--out", type=Path, required=True)
p.add_argument("--shared", action="store_true")
p.add_argument("--gpu", action="store_true")
a = p.parse_args()
if a.gpu and not a.shared:
    p.error("GPU fixture requires shared memory")
if a.out.exists():
    p.error("choose fresh evidence file")


class Handler(SimpleHTTPRequestHandler):
    extensions_map = {**SimpleHTTPRequestHandler.extensions_map,
                      ".mjs": "text/javascript", ".wasm": "application/wasm"}

    def end_headers(self):
        self.send_header("Cross-Origin-Opener-Policy", "same-origin")
        self.send_header("Cross-Origin-Embedder-Policy", "require-corp")
        self.send_header("Cross-Origin-Resource-Policy", "same-origin")
        super().end_headers()


server = ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler, directory=a.site))
thread = threading.Thread(target=server.serve_forever, daemon=True)
thread.start()
console = []
record = {
    "sha256": {f.name: hashlib.sha256(f.read_bytes()).hexdigest()
               for f in (a.site / "_framework").glob("dotnet.native.*.wasm")},
    "console": console,
}
try:
    with sync_playwright() as pw:
        b = pw.chromium.launch(executable_path=a.chrome, headless=True, chromium_sandbox=True,
                               args=["--enable-unsafe-webgpu", "--enable-gpu"] if a.gpu else ["--disable-gpu"],
                               ignore_default_args=["--use-angle"] if a.gpu else None)
        try:
            record["browser"] = b.version
            page = b.new_page()
            page.on("console", lambda msg: console.append({"type": msg.type, "text": msg.text}))
            page.on("pageerror", lambda msg: console.append({"type": "pageerror", "text": str(msg)}))
            page.goto(f"http://127.0.0.1:{server.server_port}/")
            api = "runGpuProbe" if a.gpu else "runProbe"
            page.wait_for_function(f'typeof window.{api} === "function"')
            result = page.evaluate(f"(shared)=>window.{api}(shared)", a.shared)
            record["result"] = result
            print(json.dumps(result))
            if (not result.get("ok") or result.get("shared") != a.shared or
                    result.get("consumed") != (3 if a.gpu else 2)):
                raise RuntimeError("probe failed")
        finally:
            b.close()
except Exception as e:
    record["exception"] = str(e)
    raise
finally:
    a.out.write_text(json.dumps(record, indent=2))
    server.shutdown()
    server.server_close()
    thread.join()
