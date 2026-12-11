#!/usr/bin/env python3
"""Browser DERP framing/transport probe: public ServerKey, loopback mock Ping/Pong.

A real DERP server requires encrypted ClientInfo before ServerInfo/Ping/Pong.
No login or cryptography is implemented by this test. The mock is deliberately
not a DERP server and its opaque ServerInfo bytes are not real ciphertext.
"""
import argparse
import functools
from http import HTTPStatus
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import struct
import sys
from threading import Thread
import time
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright
from websockets.sync.server import serve
from websockets.exceptions import ConnectionClosed

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

MOCK_INFO = b'{"version":2,"name":"loopback-mock"}'
OPAQUE_INFO = bytes(40) + MOCK_INFO
MOCK_KEY = "DERP🔑".encode() + bytes(range(32))


def frame(kind, payload=b""):
    return struct.pack(">BI", kind, len(payload)) + payload


def mock_http_request(connection, request):
    if urlsplit(request.path).query == "refused":
        return connection.respond(HTTPStatus.FORBIDDEN, "diagnostic handshake refusal")
    return None


def mock_handler(ws):
    case = urlsplit(ws.request.path).query
    if case == "close":
        ws.close(1008, "diagnostic server close")
        return
    if case == "overflow":
        ws.send(bytes(2 * 1024 * 1024 + 1))
        return
    if case == "malformed":
        ws.send(struct.pack(">BI", 0x12, 7))
        try:
            ws.recv(timeout=5)
        except ConnectionClosed:
            pass
        return
    if case != "ping":
        return
    # Split the header and body across independent WebSocket messages, then
    # coalesce unknown, keepalive, and partial ServerInfo in one message.
    key = frame(1, MOCK_KEY)
    info = frame(3, OPAQUE_INFO)
    ws.send(key[:3])
    time.sleep(0.01)
    ws.send(key[3:17])
    time.sleep(0.01)
    ws.send(key[17:] + frame(0x99, b"skip-me") + frame(6) + info[:7])
    time.sleep(0.01)
    ws.send(info[7:])
    ping = ws.recv(timeout=5)
    assert ping == frame(0x12, b"podish01"), repr(ping)
    # Server-initiated Ping uses the other codec direction, then echo
    # the original client ping only after receiving the client's Pong.
    ws.send(frame(0x12, b"mockping"))
    assert ws.recv(timeout=5) == frame(0x13, b"mockping")
    pong = frame(0x13, b"podish01")
    ws.send(pong[:6])
    time.sleep(0.005)
    ws.send(pong[6:])
    # Let the probe close the socket after consuming the final bytes.
    try:
        ws.recv(timeout=5)
    except ConnectionClosed:
        pass


PAGE = r"""<!doctype html><meta charset=utf-8><link rel=icon href=data:,>
<pre>Starting worker...</pre><script type=module>
import {createPodishWorkerClient} from '/src/worker-client.js';
const worker=createPodishWorkerClient();
window.run=async(urls)=>{
    await worker.ready;
    const results=window.evidence={};
    try {
        for (const [name,url,simulate,timeout] of urls) {
            console.info('DERP_BEGIN '+name);
            const value=await worker.runDerpProbe(url,simulate,timeout);
            results[name]=value;
            console.info('DERP_RESULT '+name+' '+JSON.stringify(value));
            document.querySelector('pre').textContent=JSON.stringify(results,null,2);
        }
    } finally {
        worker.terminate();
        document.querySelector('pre').dataset.done='true';
    }
};
</script>"""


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
            body = PAGE.encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        else:
            super().do_GET()


def mismatch_handler(ws):
    try:
        ws.recv(timeout=5)
    except ConnectionClosed:
        pass


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    parser.add_argument("--chromium", type=Path)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--public-url", default="wss://derp1.tailscale.com/derp")
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=False)
    page_errors = []
    # Two actual loopback WebSocket servers: one accepts derp, one negotiates
    # no protocol. The first rejects a dedicated handshake with HTTP 403.
    with (
        serve(mock_handler, "127.0.0.1", 0, subprotocols=["derp"], compression=None,
              process_request=mock_http_request) as mock,
        serve(mismatch_handler, "127.0.0.1", 0, compression=None) as mismatch,
        ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(
            Handler, directory=str(args.wwwroot.resolve()))) as http,
        sync_playwright() as pw,
        (args.out / "console.log").open("w") as log,
    ):
        base = f"ws://127.0.0.1:{mock.socket.getsockname()[1]}/derp"
        bad = f"ws://127.0.0.1:{mismatch.socket.getsockname()[1]}/derp"
        tests = [
            ["public", args.public_url, False, 10000],
            ["ping", base + "?ping", True, 5000],
            ["close", base + "?close", True, 5000],
            ["mismatch", bad, True, 5000],
            ["refused", base + "?refused", True, 5000],
            ["overflow", base + "?overflow", True, 5000],
            ["malformed", base + "?malformed", True, 5000],
            ["reconnect", base + "?ping", True, 5000],
        ]
        threads = [Thread(target=s.serve_forever, daemon=True) for s in (mock, mismatch, http)]
        for thread in threads:
            thread.start()
        browser = pw.chromium.launch(executable_path=args.chromium)
        page = browser.new_page()
        page.on("console", lambda msg: print(f"console {msg.type}: {msg.text}", file=log, flush=True))
        page.on("pageerror", lambda e: page_errors.append(str(e)))
        page.on("requestfailed", lambda req: print(f"request failed {req.url}: {req.failure}", file=log, flush=True))
        page.on("websocket", lambda ws: print(f"websocket {ws.url}", file=log, flush=True))
        try:
            page.goto(f"http://127.0.0.1:{http.server_port}/probe", timeout=60000)
            page.wait_for_function("typeof window.run === 'function'")
            assert page.evaluate("crossOriginIsolated")
            page.evaluate("(tests)=>{void window.run(tests)}", tests)
            page.wait_for_selector("pre[data-done]", state="attached", timeout=90000)
            result = page.evaluate("window.evidence")
            print(json.dumps(result, indent=2))
            assert len(result) == len(tests), result
            assert not page_errors, page_errors
            public = result["public"]
            assert public["result"].startswith(("PASS DERP server-key (no login)", "FAIL DERP")), public
            for name in ("ping", "reconnect"):
                sample = result[name]
                assert sample["result"].startswith("PASS DERP simulated ping-pong rttMs="), sample
                assert f"serverInfoOpaque={OPAQUE_INFO.hex().upper()}" in sample["result"], sample
                assert "unknown=1 keepalive=1" in sample["result"], sample
                assert sample["protocol"] == "derp" and sample["txBytes"] == 26, sample
                assert sample["ingressRejected"] == sample["egressRejected"] == 0, sample
            for name, statuses in (("close", (2,)), ("mismatch", (3, 4)), ("refused", (3,)), ("overflow", (5,))):
                sample = result[name]
                assert sample["result"].startswith("FAIL DERP") and sample["status"] in statuses, sample
            assert result["close"]["closeCode"] == 1008
            assert result["overflow"]["ingressRejected"] == 1
            assert result["malformed"]["result"] == "FAIL DERP malformed frame rc=-5"
            print("PASS loopback simulation, failures, reconnect; public result is separate.")
        finally:
            try:
                evidence = page.evaluate("window.evidence ?? {}")
                (args.out / "result.json").write_text(json.dumps({
                    "results": evidence, "pageErrors": page_errors, "mockJson": MOCK_INFO.decode(),
                    "note": "mock JSON is synthetic data, not decrypted DERP ServerInfo"
                }, indent=2) + "\n")
                page.screenshot(path=args.out / "derp-transport.png")
            finally:
                browser.close()
                http.shutdown()
                mock.shutdown()
                mismatch.shutdown()
                for thread in threads:
                    thread.join()


if __name__ == "__main__":
    main()
