#!/usr/bin/env python3
"""Run the standalone WGSL sampler array compile and pixel regression in Chrome."""
import argparse
import functools
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import shutil
import tempfile
import threading

from playwright.sync_api import sync_playwright

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("--module", type=Path, required=True)
p.add_argument("--chrome", required=True)
args = p.parse_args()
with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp)
    for name in ("angle-webgpu.mjs", "angle-webgpu.wasm"):
        shutil.copy2(args.module / name, root / name)
    shutil.copy2(Path(__file__).with_name("webgpu-sampler-array.html"), root / "probe.html")
    with ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(SimpleHTTPRequestHandler, directory=tmp)) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        with sync_playwright() as pw:
            browser = pw.chromium.launch(executable_path=args.chrome, headless=True,
                args=["--enable-unsafe-webgpu", "--enable-gpu"], ignore_default_args=["--use-angle"])
            try:
                page = browser.new_page()
                errors = []
                def console(msg):
                    print(msg.text, flush=True)
                    if any(marker in msg.text for marker in (
                        "Error while parsing WGSL", "[Invalid ShaderModule]", "[Invalid RenderPipeline]",
                        "[Invalid CommandBuffer]", "WEBGPU ERROR", "Error: 2 - message:"
                    )):
                        errors.append(msg.text)
                page.on("console", console)
                page.on("pageerror", lambda error: print(error, flush=True))
                page.goto(f"http://127.0.0.1:{server.server_port}/probe.html")
                page.wait_for_function("document.querySelector('#output').textContent.includes('EXIT ')", timeout=60000)
                result = page.locator("#output").inner_text()
                raise SystemExit(0 if result.rstrip().endswith("EXIT 0") and not errors else 1)
            finally:
                browser.close()
                server.shutdown()
