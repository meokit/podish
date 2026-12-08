#!/usr/bin/env python3
"""Cold-boot the diagnostic Android image twice on the same OPFS SilkFS volume."""
import argparse
import functools
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import sys
from threading import Thread
import time
from urllib.parse import urlsplit
from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

PAGE = """<!doctype html><meta charset="utf-8"><pre></pre><canvas width="960" height="540"></canvas>
<script type="module">
import {createPodishWorkerClient} from '/src/worker-client.js';
const client = createPodishWorkerClient();
const pre = document.querySelector('pre');
const decoder = new TextDecoder();
client.onLog((_, message) => {
    if (message.includes('[guest kmsg]')) pre.textContent += message + '\\n';
    if (message.includes('PHASE_C_VALIDATION_PASS')) pre.dataset.result = 'pass';
    if (message.includes('PHASE_C_VALIDATION_FAIL')) pre.dataset.result = 'fail';
});
client.onError(error => pre.dataset.error = String(error));
client.onOutput((_, chunk) => pre.textContent += decoder.decode(chunk, {stream: true}));
client.onControl(data => {
    if (data[0] === 2 && data.length >= 5)
        pre.dataset.exit = new DataView(data.buffer, data.byteOffset).getInt32(1, true);
});
window.run = async () => {
    try {
        const url = new URL('/fixture/image.json', location.href);
        const config = {version: 1, name: 'Storage diagnostic', imagePath: url.pathname, memoryMiB: 1536,
            orientation: 'landscape', fps: 30, dataVolumeId: 'android-storage-probe', dataQuotaBytes: 536870912};
        client.attachDesktop(document.querySelector('canvas'));
        const result = JSON.parse(await client.invoke('StartAndroidDevice', [url.href, JSON.stringify(config), 24, 80]));
        if (!result.ok) throw Error(result.error);
        client.startRunLoop();
    } catch (error) { pre.dataset.error = String(error); }
};
window.stop = () => client.stopSession();
window.terminate = () => client.terminate();
</script>"""

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--wwwroot", type=Path, required=True)
parser.add_argument("--image", type=Path, required=True)
parser.add_argument("--out", type=Path, required=True)
parser.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
parser.add_argument("--deadline", type=int, default=600)
args = parser.parse_args()
args.out.mkdir(parents=True, exist_ok=False)

class Handler(CoopCoepHandler):
    def translate_path(self, raw):
        path = urlsplit(raw).path
        if path.startswith("/fixture/"):
            return str(args.image / path.removeprefix("/fixture/"))
        if path.startswith("/src/"):
            return str(ROOT / "Podish.Browser/frontend/src" / path.removeprefix("/src/"))
        if path.startswith("/public/"):
            return super().translate_path(path.removeprefix("/public"))
        return super().translate_path(raw)

    def do_GET(self):
        if urlsplit(self.path).path == "/probe":
            data = PAGE.encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)
            return
        try:
            return super().do_GET()
        except (BrokenPipeError, ConnectionResetError):
            pass

    def log_message(self, *_):
        pass

results = []
with ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler, directory=str(args.wwwroot))) as server:
    thread = Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        with sync_playwright() as pw:
            browser = pw.chromium.launch(executable_path=args.chrome, headless=True)
            context = browser.new_context()
            for boot in (1, 2):
                page = context.new_page()
                logs = []
                page.on("console", lambda message: logs.append(message.text))
                started = time.monotonic()
                try:
                    page.goto(f"http://127.0.0.1:{server.server_port}/probe?rawwasm=1&imageCache=off&fuseProfile=1")
                    page.wait_for_function("typeof window.run === 'function'")
                    page.evaluate("window.run()")
                    page.wait_for_function("document.querySelector('pre').dataset.result || document.querySelector('pre').dataset.error || document.querySelector('pre').dataset.exit",
                                           timeout=args.deadline * 1000)
                    pre = page.locator("pre")
                    text = pre.inner_text()
                    expected = "PHASE_C_FIRST_BOOT_OK" if boot == 1 else "PHASE_C_REOPEN_OK"
                    assert pre.get_attribute("data-result") == "pass" and expected in text, text[-2000:]
                    page.evaluate("window.stop()")
                    page.wait_for_function("document.querySelector('pre').dataset.exit !== undefined", timeout=30000)
                    row = {"boot": boot, "seconds": time.monotonic() - started, "passed": True}
                except Exception as exc:
                    row = {"boot": boot, "seconds": time.monotonic() - started, "passed": False, "error": str(exc)}
                finally:
                    (args.out / f"boot-{boot}.log").write_text(page.locator("pre").inner_text())
                    (args.out / f"boot-{boot}-console.log").write_text("\n".join(logs))
                    page.evaluate("window.terminate?.()")
                    page.close()
                results.append(row)
                (args.out / "results.json").write_text(json.dumps(results, indent=2))
                print(json.dumps(row), flush=True)
                if not row["passed"]:
                    break
            browser.close()
    finally:
        server.shutdown()
        thread.join()
if len(results) != 2 or not all(row["passed"] for row in results):
    raise SystemExit(1)
