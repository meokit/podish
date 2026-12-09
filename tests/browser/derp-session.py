#!/usr/bin/env python3
"""Qualify a real DERP session, including a Ping *after* a server KeepAlive.

The only mock is an intentionally invalid ServerInfo, used to assert that
authentication fails closed. No mock can satisfy the real-session gate.
"""
import argparse
import functools
import importlib.util
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import re
from threading import Thread
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright
from websockets.exceptions import ConnectionClosed
from websockets.sync.server import serve

# Reuse the P1 transport harness's COOP/COEP asset mapping and wire fixtures.
spec = importlib.util.spec_from_file_location("derp_transport", Path(__file__).with_name("derp-transport.py"))
transport = importlib.util.module_from_spec(spec)
spec.loader.exec_module(transport)

PAGE = r"""<!doctype html><meta charset=utf-8><link rel=icon href=data:,>
<pre>Starting worker...</pre><script type=module>
import {createPodishWorkerClient} from '/src/worker-client.js';
const worker=createPodishWorkerClient();
window.run=async(urls,timeout)=>{
    await worker.ready;
    const results=window.evidence={};
    try {
        for (const [name,url] of urls) {
            console.info('DERP_SESSION_BEGIN '+name);
            const value=await worker.runDerpSessionProbe(url,name==='invalidBox'?5000:timeout);
            results[name]=value;
            console.info('DERP_SESSION_RESULT '+name+' '+JSON.stringify(value));
            document.querySelector('pre').textContent=JSON.stringify(results,null,2);
        }
    } finally {
        worker.terminate();
        document.querySelector('pre').dataset.done='true';
    }
};
</script>"""


class Handler(transport.Handler):
    def do_GET(self):
        if urlsplit(self.path).path == "/probe":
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


def invalid_box(ws):
    greeting = transport.frame(1, transport.MOCK_KEY)
    ws.send(greeting[:13])
    ws.send(greeting[13:])
    client = ws.recv(timeout=5)
    # Check framing only; never print the ClientInfo or any ciphertext.
    assert isinstance(client, bytes) and len(client) >= 77
    assert client[0] == 2 and int.from_bytes(client[1:5], "big") == len(client) - 5
    ws.send(transport.frame(3, bytes(40)))  # invalid MAC, not a simulated handshake
    try:
        ws.recv(timeout=5)
    except ConnectionClosed:
        pass


def validate_real(value):
    result = value["result"]
    assert result.startswith("PASS DERP session state=Ready "), result
    assert value["protocol"] == "derp" and value["status"] == 1, value
    assert value["ingressRejected"] == value["egressRejected"] == 0, value
    assert int(re.search(r"keepalive=(\d+)", result)[1]) >= 1, result
    samples = json.loads(re.search(r"rttMs=(\[[^]]*\])", result)[1])
    assert len(samples) == 4 and all(0 < sample < 5000 for sample in samples), result
    info = json.loads(result.split(" serverInfo=", 1)[1])
    assert info["version"] == 2, info
    return {"serverInfo": info, "rttMs": samples, "min": min(samples),
            "avg": sum(samples) / len(samples), "max": max(samples)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    parser.add_argument("--chromium", type=Path)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--url", default="wss://derp1.tailscale.com/derp",
                        help="Actual DERP endpoint (public or locally owned derper)")
    parser.add_argument("--timeout-ms", type=int, default=90000)
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=False)
    errors = []
    with (
        serve(invalid_box, "127.0.0.1", 0, subprotocols=["derp"], compression=None) as mock,
        ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler,
            directory=str(args.wwwroot.resolve()))) as http,
        sync_playwright() as pw,
        (args.out / "console.log").open("w") as log,
    ):
        threads = [Thread(target=server.serve_forever, daemon=True) for server in (http, mock)]
        for thread in threads:
            thread.start()
        browser = pw.chromium.launch(executable_path=args.chromium)
        page = browser.new_page()
        page.on("console", lambda message: print(f"console {message.type}: {message.text}", file=log, flush=True))
        page.on("pageerror", lambda error: errors.append(str(error)))
        page.on("requestfailed", lambda request: print(f"request failed: {request.url} {request.failure}", file=log, flush=True))
        page.on("websocket", lambda ws: print(f"websocket {ws.url}", file=log, flush=True))
        try:
            page.goto(f"http://127.0.0.1:{http.server_port}/probe", timeout=60000)
            page.wait_for_function("typeof window.run === 'function'")
            assert page.evaluate("crossOriginIsolated")
            urls = [["real", args.url], ["invalidBox", f"ws://127.0.0.1:{mock.socket.getsockname()[1]}/derp"]]
            page.evaluate("([urls,timeout])=>{void window.run(urls,timeout)}", [urls, args.timeout_ms])
            page.wait_for_selector("pre[data-done]", state="attached", timeout=args.timeout_ms + 30000)
            result = page.evaluate("window.evidence")
            print(json.dumps(result, indent=2), flush=True)
            assert not errors, errors
            invalid = result["invalidBox"]
            assert "rc=-15 (ServerInfo authentication failed)" in invalid["result"], invalid
            summary = validate_real(result["real"])
            (args.out / "summary.json").write_text(json.dumps(summary, indent=2) + "\n")
            print("PASS real DERP session, post-KeepAlive ping, invalid ServerInfo rejected")
        finally:
            try:
                evidence = page.evaluate("window.evidence ?? {}")
                (args.out / "result.json").write_text(json.dumps({"endpoint": args.url,
                    "results": evidence, "pageErrors": errors}, indent=2) + "\n")
                page.screenshot(path=args.out / "derp-session.png")
            finally:
                browser.close()
                http.shutdown()
                mock.shutdown()
                for thread in threads:
                    thread.join()


if __name__ == "__main__":
    main()
