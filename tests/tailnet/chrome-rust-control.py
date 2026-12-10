#!/usr/bin/env python3
"""Qualify Rust/CoreCLR TS2021 against the isolated real Headscale fixture."""
import argparse
import functools
import json
from http.server import ThreadingHTTPServer
from pathlib import Path
import re
import ssl
import subprocess
import sys
from threading import Thread
from urllib.parse import urlsplit
from urllib.request import urlopen

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

sys.path.insert(0, str(Path(__file__).resolve().parent))
from fixture_state import STATE  # noqa: E402
URL = "wss://localhost:18443/ts2021"
PAGE = """<!doctype html><meta charset=utf-8><link rel=icon href=data:,>
<pre>Starting Rust control qualification...</pre>
<script type=module>
import {createPodishWorkerClient} from '/src/worker-client.js';
const client = createPodishWorkerClient();
let current;
await client.ready;
window.openControl = async config => {
    current = await client.startControlSession(config);
    return {machinePublic: current.machinePublic, nodePublic: current.nodePublic};
};
window.untilEvent = async (terminal, timeout = 15000) => {
    const started = performance.now(), events = [];
    while (performance.now() - started < timeout) {
        const event = await current.poll(250);
        if (event.state === 'Idle') continue;
        const publicEvent = {...event, elapsedMs: +(performance.now()-started).toFixed(3)};
        events.push(publicEvent);
        if (terminal.includes(event.state) ||
            ['AuthNeeded','Unauthorized','ProtocolError','Disconnected'].includes(event.state)) {
            const result = {events};
            if (event.state === 'Netmap') result.netmap = await current.netmap();
            document.querySelector('pre').textContent = JSON.stringify(result,null,2);
            return result;
        }
    }
    throw Error('Control deadline');
};
window.exportIdentity = () => current.exportPrivateIdentity();
window.authUrlPresent = async () => !!(await current.authUrl());
window.disconnectControl = () => current.disconnect();
window.stopControl = async () => { await current.stop(); current = null; };
window.controlReady = true;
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
                pass

    def log_message(self, *args):
        pass


def node_count():
    raw = subprocess.check_output([str(STATE / "headscale"), "--config",
                                   str(STATE / "config.yaml"), "nodes", "list", "-o", "json"])
    return len(json.loads(raw) or [])


def verify_map(result, public):
    assert [event["state"] for event in result["events"]] == ["Connecting", "Registered", "Netmap"], result
    m = result["netmap"]
    n = m["Node"]
    assert n["Key"] == public["nodePublic"] and n["StableID"] and n["Addresses"], n
    assert any(r["RegionID"] == 999 and any(d["HostName"] == "localhost"
                and d["DERPPort"] == 18443 and d["STUNPort"] == 13478
                and d["IPv4"] == "127.0.0.1" for d in r["Nodes"]) for r in m["DERPMap"]), m
    assert m["Peers"] and all(p["Key"] and p["StableID"] and p["Addresses"] for p in m["Peers"]), m
    assert not any(e["ingressRejected"] or e["egressRejected"] for e in result["events"]), result
    return n["StableID"]


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("wwwroot", type=Path)
    p.add_argument("--out", type=Path, required=True)
    p.add_argument("--chromium", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    a = p.parse_args()
    a.out.mkdir(parents=True, exist_ok=False, mode=0o700)
    ctx = ssl.create_default_context(cafile=str(STATE / "cert.pem"))
    with urlopen("https://localhost:18443/key?v=131", context=ctx, timeout=5) as response:
        control_public = json.load(response)["publicKey"]
    auth = (STATE / "preauth-key").read_text().strip()
    secrets = [auth]
    errors, paths, result, leaked = [], [], {}, []

    def redact(s):
        for secret in secrets:
            if secret:
                s = s.replace(secret, "[redacted]").replace(secret.lower(), "[redacted]").replace(secret.upper(), "[redacted]")
        return s

    with ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler,
            directory=str(a.wwwroot.resolve()))) as server, sync_playwright() as pw, (a.out / "console.log").open("w") as log:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()

        def open_page(ignore_cert=True):
            browser = pw.chromium.launch(executable_path=a.chromium, args=["--ignore-certificate-errors"] if ignore_cert else [])
            page = browser.new_page()
            page.set_default_timeout(30000)

            def console(m):
                text = redact(m.text)
                if text != m.text:
                    leaked.append("console")
                # Chromium can include the WS initiation query in an error.
                text = re.sub(r"(wss://[^?\s]+)\?[^\s]+", r"\1?[redacted]", text)
                print(f"{m.type}: {text}", file=log, flush=True)
                if m.type == "error":
                    errors.append(text)

            def pageerror(e):
                text = redact(str(e))
                if text != str(e):
                    leaked.append("pageerror")
                errors.append(text)
                print(f"pageerror: {text}", file=log, flush=True)

            def websocket(ws):
                u = urlsplit(ws.url)
                path = f"{u.scheme}://{u.netloc}{u.path}"
                paths.append(path)
                print("websocket:", path, file=log, flush=True)

            page.on("console", console)
            page.on("pageerror", pageerror)
            page.on("websocket", websocket)
            page.goto(f"http://127.0.0.1:{server.server_port}/probe")
            page.wait_for_function("window.controlReady === true", timeout=120000)
            assert page.evaluate("crossOriginIsolated")
            return browser, page

        def register(page, credential="", identity=""):
            config = {"url": URL, "controlPublic": control_public, "hostname": "podish-rust-chrome",
                      "authKey": credential, "privateIdentity": identity}
            pub = page.evaluate("cfg => window.openControl(cfg)", config)
            outcome = page.evaluate("window.untilEvent(['Netmap'])")
            outcome.update(pub)
            return outcome

        browser = None
        try:
            count_before = node_count()
            browser, page = open_page()
            first = result["initial"] = register(page, auth)
            stable = verify_map(first, first)
            count_registered = node_count()
            assert count_registered == count_before + 1, (count_before, count_registered)
            # Explicit private export, returned once to the authorized test caller.
            # It never becomes a page label, log, file, CLI argument or screenshot.
            identity = page.evaluate("window.exportIdentity()")
            if not re.fullmatch(r"[0-9a-fA-F]{128}", identity):
                raise AssertionError("invalid identity export")
            secrets.extend([identity, identity[:64], identity[64:]])
            page.screenshot(path=a.out / "initial.png")
            page.evaluate("window.disconnectControl()")
            closed = result["disconnect"] = page.evaluate("window.untilEvent(['Disconnected'])")
            assert closed["events"][-1]["state"] == "Disconnected", closed
            page.evaluate("window.stopControl()")
            result["reconnect"] = register(page, identity=identity)
            assert verify_map(result["reconnect"], first) == stable
            assert result["reconnect"]["machinePublic"] == first["machinePublic"]
            count_reconnect = node_count()
            assert count_reconnect == count_registered
            page.screenshot(path=a.out / "reconnect.png")
            page.evaluate("window.stopControl()")
            browser.close()
            browser = None

            # A fresh Chrome process/context and worker, no retained WASM state.
            browser, page = open_page()
            result["reused"] = register(page, identity=identity)
            assert verify_map(result["reused"], first) == stable
            assert result["reused"]["machinePublic"] == first["machinePublic"]
            count_reused = node_count()
            assert count_reused == count_registered
            result["nodeCounts"] = {"before": count_before, "registered": count_registered,
                                    "reconnected": count_reconnect, "reused": count_reused}
            page.screenshot(path=a.out / "reused.png")
            page.evaluate("window.stopControl()")
            result["invalidAuth"] = register(page, "invalid-podish-chrome-fixture")
            invalid = result["invalidAuth"]["events"][-1]
            assert invalid["state"] == "Unauthorized" and invalid["reason"] == "invalid pre auth key", invalid
            page.evaluate("window.stopControl()")
            result["interactiveAuth"] = register(page)
            assert result["interactiveAuth"]["events"][-1]["state"] == "AuthNeeded", result["interactiveAuth"]
            result["interactiveAuth"]["authUrlPresent"] = page.evaluate("window.authUrlPresent()")
            assert result["interactiveAuth"]["authUrlPresent"]
            page.evaluate("window.stopControl()")
            assert node_count() == count_reused
            assert paths == [URL] * 5, paths
            assert not errors, errors
            browser.close()
            browser = None

            # Certificate failure is deliberately a separate browser without
            # the fixture-only certificate override. Browser WS API conceals
            # TLS details; status and close code remain observable.
            browser, page = open_page(ignore_cert=False)
            result["tlsFailure"] = register(page, identity=identity)
            tls = result["tlsFailure"]["events"][-1]
            assert tls["state"] == "Disconnected" and tls["status"] == 3 and "TLS" in tls["error"], tls
            page.evaluate("window.stopControl()")
            assert node_count() == count_reused
            # Rejected TLS handshake is not reported as an opened Playwright WebSocket.
            assert paths == [URL] * 5, paths
            assert errors and all("ERR_CERT" in e for e in errors), errors
            assert not leaked, leaked
            result["status"] = "PASS"
            serialized = json.dumps(result, indent=2)
            if redact(serialized) != serialized:
                raise AssertionError("public result contained a credential")
            print(serialized)
            print("PASS real Chrome Rust Noise registration, netmap, invalid/interactive auth, identity reuse and reconnect")
        finally:
            result["websocketPaths"] = paths
            result["consoleErrors"] = errors
            (a.out / "result.json").write_text(redact(json.dumps(result, indent=2)) + "\n")
            if browser:
                browser.close()
            server.shutdown()
            thread.join()


if __name__ == "__main__":
    main()
