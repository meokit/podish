#!/usr/bin/env python3
"""Gate GLES legacy texture sampling semantics against actual Chrome WebGPU pixels."""
import argparse
import functools
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import shutil
import tempfile
import threading

from playwright.sync_api import sync_playwright

CASES = ("native-swizzle", "no-swizzle")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--module", type=Path, required=True)
    p.add_argument("--chrome", required=True)
    p.add_argument("--case", choices=CASES, action="append")
    args = p.parse_args()
    cases = args.case or CASES
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        for name in ("angle-webgpu.mjs", "angle-webgpu.wasm"):
            shutil.copy2(args.module / name, root / name)
        shutil.copy2(Path(__file__).with_name("webgpu-legacy-luminance.html"), root / "probe.html")
        with ThreadingHTTPServer(("127.0.0.1", 0),
                                functools.partial(SimpleHTTPRequestHandler, directory=tmp)) as server:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            with sync_playwright() as pw:
                browser = pw.chromium.launch(executable_path=args.chrome, headless=True,
                    args=["--disable-background-networking", "--no-first-run"],
                    ignore_default_args=["--use-angle"])
                failures = []
                try:
                    for case in cases:
                        page = browser.new_page()
                        errors = []
                        def console(msg):
                            print(msg.text, flush=True)
                            if any(marker in msg.text for marker in (
                                "WEBGPU ERROR", "Error: 2 - message:",
                                "[Invalid ShaderModule]", "[Invalid RenderPipeline]", "[Invalid CommandBuffer]",
                            )):
                                errors.append(msg.text)
                        page.on("console", console)
                        page.on("pageerror", lambda error: errors.append(str(error)))
                        try:
                            page.goto(f"http://127.0.0.1:{server.server_port}/probe.html?case={case}")
                            page.wait_for_function(
                                "document.querySelector('#output').textContent.includes('EXIT ')", timeout=60000)
                            result = page.locator("#output").inner_text()
                            if not result.rstrip().endswith("EXIT 0") or errors:
                                failures.append(case)
                        except Exception as error:
                            print(f"{case}: {error}", flush=True)
                            failures.append(case)
                        finally:
                            page.close()
                    print(f"TOTAL: {len(cases)-len(failures)}/{len(cases)} PASS", flush=True)
                    return int(bool(failures))
                finally:
                    browser.close()
                    server.shutdown()


if __name__ == "__main__":
    raise SystemExit(main())
