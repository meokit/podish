#!/usr/bin/env python3
"""Execute the real AArch64 ioctl fixture on a single WebGPU-capable browser."""
import argparse
import functools
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import shutil
import threading
from playwright.sync_api import sync_playwright


class IsolatedHandler(SimpleHTTPRequestHandler):
    def end_headers(self):
        self.send_header("Cross-Origin-Opener-Policy", "same-origin")
        self.send_header("Cross-Origin-Embedder-Policy", "require-corp")
        super().end_headers()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--wwwroot", type=Path, required=True)
    parser.add_argument("--chrome", required=True)
    args = parser.parse_args()
    here = Path(__file__).resolve().parent
    for name in ("probe.html", "probe-worker.mjs"):
        shutil.copyfile(here / name, args.wwwroot / name)
    shutil.copyfile(here.parents[2] / "Podish.Browser/frontend/public/interrupt-controller.mjs",
                    args.wwwroot / "interrupt-controller.mjs")
    handler = functools.partial(IsolatedHandler, directory=args.wwwroot)
    with ThreadingHTTPServer(("127.0.0.1", 0), handler) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            with sync_playwright() as pw:
                browser = pw.chromium.launch(executable_path=args.chrome,
                    headless=True, args=["--enable-unsafe-webgpu", "--enable-gpu"],
                    ignore_default_args=["--use-angle"])
                try:
                    page = browser.new_page()
                    failures = []
                    def log(message):
                        print(message.text, flush=True)
                        if any(s in message.text for s in ("WEBGPU ERROR", "[Invalid", "Error while parsing WGSL")):
                            failures.append(message.text)
                    page.on("console", log)
                    page.on("pageerror", lambda error: failures.append(str(error)))
                    page.goto(f"http://127.0.0.1:{server.server_port}/probe.html")
                    page.wait_for_function("document.querySelector('#output').textContent.includes('EXIT ')", timeout=60000)
                    result = page.locator("#output").inner_text()
                    print(result, flush=True)
                    if failures:
                        print("Failures:", failures)
                    return 0 if (result.rstrip().endswith("EXIT 0") and not failures
                                 and "PASS completion order" in result
                                 and "GPU ES2 PASS" in result and "GPU ES3 PASS" in result
                                 and "GPU synchronous glGetError PASS" in result) else 1
                finally:
                    browser.close()
        finally:
            server.shutdown()


if __name__ == "__main__":
    raise SystemExit(main())
