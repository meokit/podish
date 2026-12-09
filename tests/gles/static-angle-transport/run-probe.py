#!/usr/bin/env python3
"""Qualify the full namespaced static ANGLE exports on an actual Podish publish."""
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
    parser.add_argument("--commands", type=Path, required=True)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--fixture", type=Path, help="Run an original standalone HTML fixture in the linked runtime.")
    mode.add_argument("--direct-source", action="store_true",
                      help="Use the host-owned same-memory upload fixture")
    parser.add_argument("--query", default="")
    args = parser.parse_args()
    here = Path(__file__).resolve().parent
    root = here.parents[2]
    if args.fixture:
        shutil.copyfile(args.fixture, args.wwwroot / "static-probe.html")
        shutil.copyfile(here / "angle-webgpu.mjs", args.wwwroot / "angle-webgpu.mjs")
    else:
        shutil.copyfile(here / "probe.html", args.wwwroot / "static-probe.html")
        worker = "direct-source-worker.mjs" if args.direct_source else "probe-worker.mjs"
        shutil.copyfile(here / worker, args.wwwroot / "probe-worker.mjs")
    dispatch = (here / "static-angle-dispatch.mjs").read_text()
    (args.wwwroot / "static-angle-dispatch.mjs").write_text(
        dispatch.replace("../../../Podish.Browser/frontend/public/", "./"))
    for name in ("angle-webgpu-display.mjs", "angle-webgpu-gles.mjs", "gles-contract.mjs", "resident-upload-source.mjs"):
        shutil.copyfile(root / "Podish.Browser/frontend/public" / name, args.wwwroot / name)
    (args.wwwroot / "angle-webgpu").mkdir(exist_ok=True)
    shutil.copyfile(args.commands, args.wwwroot / "angle-webgpu/gles-commands.mjs")
    if args.fixture:
        shutil.copyfile(here / "angle-webgpu.mjs", args.wwwroot / "angle-webgpu/angle-webgpu.mjs")
    handler = functools.partial(IsolatedHandler, directory=args.wwwroot)
    with ThreadingHTTPServer(("127.0.0.1", 0), handler) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            with sync_playwright() as pw:
                browser = pw.chromium.launch(executable_path=args.chrome, headless=True,
                    args=["--enable-unsafe-webgpu", "--enable-gpu"], ignore_default_args=["--use-angle"])
                try:
                    page = browser.new_page()
                    errors = []
                    def log(message):
                        print(message.text, flush=True)
                        if any(s in message.text for s in ("WEBGPU ERROR", "[Invalid", "Error while parsing WGSL", "Error: 2 - message:")):
                            errors.append(message.text)
                    page.on("console", log)
                    page.on("pageerror", lambda err: errors.append(str(err)))
                    page.goto(f"http://127.0.0.1:{server.server_port}/static-probe.html{args.query}")
                    page.wait_for_function("document.querySelector('#output').textContent.includes('EXIT ')", timeout=120000)
                    result = page.locator("#output").inner_text()
                    print(result, flush=True)
                    if errors:
                        print("Errors:", errors)
                    return 0 if result.rstrip().endswith("EXIT 0") and not errors else 1
                finally:
                    browser.close()
        finally:
            server.shutdown()


if __name__ == "__main__":
    raise SystemExit(main())
