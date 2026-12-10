#!/usr/bin/env python3
"""Prove a Release publish does not expose the tailnet DNS/data-plane entry points."""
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
const out = {calls: {}};
let worker;
try {
    if (!crossOriginIsolated) throw Error("COOP/COEP not active");
    worker = createPodishWorkerClient();
    await worker.ready;
    result.dataset.ready = "true";
    out.qualification = await worker.invoke("QualificationToolsEnabled");
    for (const [name, args] of [
        ["CopyControlDns", []],
        ["RunNetnsDnsSelfTest", []],
        ["PrepareTailnetDataPlane", [999]],
        ["PrepareTailnetExitDataPlane", [999, "nodekey:" + "0".repeat(64)]],
        ["PollTailnetRelay", [0]],
        ["StopTailnetDataPlane", []],
    ]) {
        try {
            out.calls[name] = {ok: true, value: await worker.invoke(name, args)};
        } catch (error) {
            out.calls[name] = {ok: false, error: String(error.message || error)};
        }
    }
} catch (error) {
    out.fatal = String(error.stack || error.message);
} finally {
    worker?.terminate();
    result.textContent = JSON.stringify(out);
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
                return


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path, help="Release Browser publish/wwwroot (no --qualification)")
    parser.add_argument("--chromium", type=Path, help="installed Chrome/Chromium executable")
    parser.add_argument("--out", type=Path, required=True, help="evidence directory")
    parser.add_argument("--timeout-ms", type=int, default=120000)
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=True)
    handler = functools.partial(Handler, directory=str(args.wwwroot.resolve()))
    with ThreadingHTTPServer(("127.0.0.1", 0), handler) as server, sync_playwright() as playwright:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        browser = playwright.chromium.launch(executable_path=args.chromium)
        page = browser.new_page()
        page.on("console", lambda message: print(f"console[{message.type}] {message.text}", flush=True))
        page.on("pageerror", lambda error: print(f"pageerror {error}", flush=True))
        page.goto(f"http://127.0.0.1:{server.server_address[1]}/probe")
        page.wait_for_function("document.querySelector('pre').dataset.done === 'true'",
                               timeout=args.timeout_ms)
        text = page.locator("pre").inner_text()
        browser.close()
    (args.out / "result.json").write_text(text + "\n")
    print(text)
    # A Release publish must report false and refuse every tailnet entry point.
    import json
    payload = json.loads(text)
    if payload.get("qualification") is not False:
        print("FAIL QualificationToolsEnabled did not report false", file=sys.stderr)
        return 1
    allowed = [name for name, call in payload["calls"].items() if call["ok"]]
    if allowed:
        print(f"FAIL Release still accepts: {', '.join(allowed)}", file=sys.stderr)
        return 1
    print("PASS release refuses tailnet DNS and data-plane entry points")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
