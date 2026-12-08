#!/usr/bin/env python3
"""Run the opt-in unified CoreCLR/ANGLE GPU probe in one browser."""
import argparse
import functools
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import shutil
import threading
from urllib.parse import urlencode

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
    parser.add_argument("--podish", action="store_true", help="Test an opt-in Podish.Browser publish")
    parser.add_argument("--grow", action="store_true", help="Also exercise linear memory growth")
    args = parser.parse_args()
    for name in ("probe.html", "probe-worker.mjs"):
        shutil.copyfile(Path(__file__).with_name(name), args.wwwroot / name)
    handler = functools.partial(IsolatedHandler, directory=args.wwwroot)
    with ThreadingHTTPServer(("127.0.0.1", 0), handler) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            with sync_playwright() as pw:
                browser = pw.chromium.launch(
                    executable_path=args.chrome, headless=True,
                    args=["--enable-unsafe-webgpu", "--enable-gpu"],
                    ignore_default_args=["--use-angle"],
                )
                try:
                    page = browser.new_page()
                    failures = []
                    def console(msg):
                        print(msg.text, flush=True)
                        if any(marker in msg.text for marker in (
                            "Error while parsing WGSL", "[Invalid ShaderModule]",
                            "[Invalid RenderPipeline]", "[Invalid CommandBuffer]",
                            "WEBGPU ERROR", "Error: 2 - message:",
                        )):
                            failures.append(msg.text)
                    page.on("console", console)
                    page.on("pageerror", lambda error: failures.append(str(error)))
                    query = urlencode({"podish": int(args.podish), "grow": int(args.grow)})
                    page.goto(f"http://127.0.0.1:{server.server_port}/probe.html?{query}")
                    page.wait_for_function(
                        "document.querySelector('#output').textContent.includes('EXIT ')",
                        timeout=60000,
                    )
                    result = page.locator("#output").inner_text()
                    print(result, flush=True)
                    if failures:
                        print("Failures:", failures, flush=True)
                    expected = [f"ES{version} pattern {pattern}: PASS" for version in (2, 3) for pattern in (0, 1)]
                    if args.podish:
                        expected.append("Podish.Core managed export: PASS")
                    if args.grow:
                        expected.append("Memory growth:")
                    return 0 if (result.rstrip().endswith("EXIT 0")
                                 and all(marker in result for marker in expected)
                                 and not failures) else 1
                finally:
                    browser.close()
        finally:
            server.shutdown()


if __name__ == "__main__":
    raise SystemExit(main())
