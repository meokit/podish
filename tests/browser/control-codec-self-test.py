#!/usr/bin/env python3
"""Check Rust control codec and P/Invoke boundaries in a published shared Browser worker."""
import argparse
import functools
from http.server import ThreadingHTTPServer
from pathlib import Path
import sys
from threading import Thread
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

PAGE = """<!doctype html><meta charset="utf-8"><link rel="icon" href="data:,"><pre>Starting worker...</pre>
<script type="module">
import {createPodishWorkerClient} from "/src/worker-client.js";
const result = document.querySelector("pre");
let worker;
try {
    if (!crossOriginIsolated) throw Error("COOP/COEP not active");
    worker = createPodishWorkerClient();
    await worker.ready;
    result.dataset.ready = "true";
    result.textContent = await worker.invoke("RunControlCodecSelfTest");
} catch (error) {
    result.textContent = "FAIL " + (error.stack || error.message);
} finally {
    worker?.terminate();
    result.dataset.done = "true";
}
</script>
"""


class Handler(CoopCoepHandler):
    def translate_path(self, path):
        path = urlsplit(path).path
        if path in ("/src/worker-client.js", "/src/desktop-touch.js", "/src/image-cache.js"):
            return str(ROOT / "Podish.Browser/frontend/src" / Path(path).name)
        if path.startswith("/public/"):
            return super().translate_path(path.removeprefix("/public"))
        return super().translate_path(path)

    def do_GET(self):
        if urlsplit(self.path).path == "/probe":
            payload = PAGE.encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        else:
            try:
                super().do_GET()
            except (BrokenPipeError, ConnectionResetError):
                # Worker termination can cancel outstanding resource requests.
                return


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path, help="qualified shared Browser publish/wwwroot")
    parser.add_argument("--chromium", type=Path, help="installed Chrome/Chromium executable")
    parser.add_argument("--out", type=Path, required=True, help="evidence directory")
    parser.add_argument("--timeout-ms", type=int, default=120000)
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=True)
    errors = []
    with (args.out / "console.log").open("w") as log:
        def record(message):
            print(message, file=log, flush=True)

        handler = functools.partial(Handler, directory=str(args.wwwroot.resolve()))
        with ThreadingHTTPServer(("127.0.0.1", 0), handler) as server, sync_playwright() as playwright:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            browser = playwright.chromium.launch(executable_path=args.chromium)
            page = browser.new_page()
            def console(msg):
                record(f"console {msg.type}: {msg.text}")
                if msg.type == "error":
                    errors.append(msg.text)
            def pageerror(error):
                record(f"page error: {error}")
                errors.append(str(error))
            page.on("console", console)
            page.on("pageerror", pageerror)
            page.on("requestfailed", lambda req: record(f"request failed: {req.url}: {req.failure}"))
            try:
                page.goto(f"http://127.0.0.1:{server.server_port}/probe", timeout=args.timeout_ms)
                page.wait_for_selector("pre[data-done]", state="attached", timeout=args.timeout_ms)
                result = page.locator("pre")
                text = result.inner_text()
                (args.out / "result.txt").write_text(text + "\n")
                assert result.get_attribute("data-ready") == "true", text
                print(text, flush=True)
                assert text.startswith("PASS control codec "), text
                assert not errors, errors
                print("Playwright assertion PASS (worker ready, Noise IK, HTTP/2 HPACK and C ABI)", flush=True)
            finally:
                try:
                    page.screenshot(path=args.out / "control-codec-self-test.png", timeout=10000)
                finally:
                    browser.close()
                    server.shutdown()
                    thread.join()


if __name__ == "__main__":
    main()
