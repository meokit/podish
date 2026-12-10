#!/usr/bin/env python3
"""Run the local-only TS2021 probe in real Chrome, never in a native Go process."""
import argparse
import functools
import json
from http.server import ThreadingHTTPServer
from pathlib import Path
import ssl
import sys
from threading import Thread
from urllib.parse import urlsplit
import urllib.request

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

sys.path.insert(0, str(Path(__file__).resolve().parent))
from fixture_state import STATE  # noqa: E402
PAGE = """<!doctype html><meta charset=utf-8><link rel=icon href=data:,>
<pre>Loading standalone Go WASM control probe...</pre>
<script src="/wasm_exec.js"></script><script type=module>
const go = new Go();
const {instance} = await WebAssembly.instantiateStreaming(fetch('/control-probe.wasm'), go.importObject);
void go.run(instance);
window.run = async (controlPublic, auth) => {
    const output = JSON.parse(await window.podishControlProbe(controlPublic, auth));
    document.querySelector('pre').textContent = JSON.stringify(output,null,2);
    return output;
};
</script>"""


class Handler(CoopCoepHandler):
    def do_GET(self):
        if self.path == "/probe":
            body = PAGE.encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        else:
            super().do_GET()

    def log_message(self, *args):
        pass


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--out", type=Path, required=True)
    p.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    a = p.parse_args()
    a.out.mkdir(parents=True, exist_ok=False, mode=0o700)
    # /key on this Headscale release has no CORS response. Bootstrap only
    # the public machine key through a certificate-validated local request.
    # All registration/map HTTP2 and Noise traffic remains in Chrome.
    ctx = ssl.create_default_context(cafile=str(STATE / "cert.pem"))
    with urllib.request.urlopen("https://localhost:18443/key?v=131", context=ctx, timeout=5) as r:
        control_public = json.load(r)["publicKey"]
    auth = (STATE / "preauth-key").read_text().strip()
    errors = []
    ws_paths = []
    with (
        ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler,
            directory=str(STATE / "control-probe"))) as http,
        sync_playwright() as pw, (a.out / "console.log").open("w") as log,
    ):
        thread = Thread(target=http.serve_forever, daemon=True)
        thread.start()
        browser = pw.chromium.launch(executable_path=a.chrome, args=["--ignore-certificate-errors"])
        page = browser.new_page()
        def console(m):
            text = m.text.replace(auth, "[redacted]")
            print(f"{m.type}: {text}", file=log, flush=True)
            if m.type == "error":
                errors.append(text)
        def pageerror(e):
            text = str(e).replace(auth, "[redacted]")
            errors.append(text)
            print(f"pageerror: {text}", file=log, flush=True)
        def websocket(ws):
            u = urlsplit(ws.url)
            # Don't record the Noise initiation query or message data.
            path = f"{u.scheme}://{u.netloc}{u.path}"
            ws_paths.append(path)
            print("websocket:", path, file=log, flush=True)
        page.on("console", console)
        page.on("pageerror", pageerror)
        page.on("websocket", websocket)
        result = {}
        try:
            page.goto(f"http://127.0.0.1:{http.server_port}/probe", timeout=60000)
            page.wait_for_function("typeof window.run==='function' && typeof window.podishControlProbe==='function'", timeout=60000)
            assert page.evaluate("crossOriginIsolated")
            # Avoid passing the credential in URLs, logs or captured output.
            page.set_default_timeout(100000)
            result = page.evaluate("([pub,auth])=>window.run(pub,auth)", [control_public, auth])
            serialized = json.dumps(result, ensure_ascii=False, indent=2)
            if auth in serialized:
                raise AssertionError("probe result contained credential (not logged)")
            print(serialized)
            assert result["status"] == "PASS", result
            assert not errors, errors
            assert len(ws_paths) == 4 and set(ws_paths) == {"wss://localhost:18443/ts2021"}, ws_paths
            one, two = result["nodeA"], result["nodeB"]
            for n in (one, two):
                assert n["noiseVersion"] == 131 and n["websocketProtocol"] == "tailscale-control-protocol", n
                assert n["register"]["httpStatus"] == 200 and n["register"]["machineAuthorized"], n
                own = n["netmap"]["Node"]
                assert own["NodeKey"] == n["nodePublic"] and own["StableID"] and own["Addresses"], own
                assert any(r["RegionID"] == 999 and r["URL"] == "wss://localhost:18443/derp" for r in n["netmap"]["DERPMap"]), n
            assert one["nodePublic"] != two["nodePublic"] and one["machinePublic"] != two["machinePublic"]
            assert two["nodePublic"] in [peer["NodeKey"] for peer in one["netmap"]["Peers"]], one
            assert one["nodePublic"] in [peer["NodeKey"] for peer in two["netmap"]["Peers"]], two
            invalid = result["invalidAuth"]["register"]
            assert not invalid["machineAuthorized"] and (invalid["httpStatus"] != 200 or invalid.get("error")), invalid
            unauthorized = result["unauthorized"]["register"]
            assert not unauthorized["machineAuthorized"] and unauthorized["authURLPresent"], unauthorized
            print("PASS real Chrome Noise, two authorized nodes, bidirectional netmap peers and auth failures")
        finally:
            try:
                serialized = json.dumps({"result": result, "websocketPaths": ws_paths, "errors": errors}, indent=2)
                (a.out / "result.json").write_text(serialized.replace(auth, "[redacted]") + "\n")
                # Page displays only public summaries; never screenshot inputs.
                page.screenshot(path=a.out / "control-probe.png", timeout=10000)
            finally:
                browser.close()
                http.shutdown()
                thread.join()


if __name__ == "__main__":
    main()
