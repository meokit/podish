#!/usr/bin/env python3
"""Exercise the real Browser tunnel sidecar with a local-only JS reflector."""
import argparse
import functools
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import sys
from threading import Thread
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

PAGE = r"""<!doctype html><meta charset="utf-8"><link rel="icon" href="data:,"><pre>Starting worker...</pre>
<script type="module">
import {createPodishWorkerClient} from "/src/worker-client.js";
import {TUNNEL_SLOT_COUNT, TUNNEL_WOULD_BLOCK} from "/public/tunnel-sab.mjs";
const result = document.querySelector("pre");
const evidence = window.evidence = {};
const local = 0x0a400002, remote = 0x0a400001, seedId = 0x544e, jsId = 0x4242;
const payload = new TextEncoder().encode("js-tunnel-echo");
const seedPayload = new TextEncoder().encode("sab-tunnel-echo");
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
function check(condition, message) { if (!condition) throw Error(message); }
function checksum(bytes) {
    let sum = 0;
    for (let i = 0; i < bytes.length; i += 2)
        sum += (bytes[i] << 8) | (bytes[i+1] ?? 0);
    while (sum >>> 16) sum = (sum & 65535) + (sum >>> 16);
    return (~sum) & 65535;
}
function echoRequest(seq) {
    const packet = new Uint8Array(28 + payload.length);
    const view = new DataView(packet.buffer);
    packet[0] = 0x45; packet[8] = 64; packet[9] = 1;
    view.setUint16(2, packet.length);
    view.setUint32(12, remote); view.setUint32(16, local);
    view.setUint16(10, checksum(packet.subarray(0, 20)));
    packet[20] = 8;
    view.setUint16(24, jsId); view.setUint16(26, seq);
    packet.set(payload, 28);
    view.setUint16(22, checksum(packet.subarray(20)));
    return packet;
}
function verify(packet, type, id, seq, expectedPayload) {
    const view = new DataView(packet.buffer, packet.byteOffset, packet.byteLength);
    check(packet.length === 28 + expectedPayload.length && packet[0] === 0x45 &&
        view.getUint16(2) === packet.length && packet[9] === 1 &&
        view.getUint32(12) === local && view.getUint32(16) === remote &&
        checksum(packet.subarray(0, 20)) === 0, "IPv4 header mismatch");
    check(packet[20] === type && packet[21] === 0 && view.getUint16(24) === id &&
        view.getUint16(26) === seq && checksum(packet.subarray(20)) === 0 &&
        expectedPayload.every((byte, i) => packet[28+i] === byte), "ICMP mismatch");
}
// The reflector lives only in this fixture. It is not an ICMP responder:
// interchange the two IPv4 addresses, recompute the IPv4 checksum and
// preserve the entire ICMP message (including its type and checksum).
function reflect(packet) {
    const copy = packet.slice();
    const src = copy.slice(12, 16);
    copy.copyWithin(12, 16, 20); copy.set(src, 16);
    const view = new DataView(copy.buffer);
    view.setUint16(10, 0);
    view.setUint16(10, checksum(copy.subarray(0, (copy[0] & 15) * 4)));
    return copy;
}
let worker, pumpDone = null;
let pumpResult = null;
async function outputReady(timeout = 5000) {
    const until = performance.now() + timeout;
    while (!worker.tunnelStats().egress.queued) {
        check(pumpResult === null, "Pump exited early: " + pumpResult);
        const remaining = until - performance.now();
        check(remaining > 0, "tunnel output timeout");
        await worker.waitForTunnelOutput(Math.ceil(remaining));
    }
    return worker.tunnelStats();
}
async function nextPacket() {
    await outputReady();
    const packet = worker.readTunnelPacket();
    check(packet !== null, "missing packet after output notification");
    return packet;
}
function send(packet) {
    check(worker.writeTunnelPacket(packet) === packet.length, "ingress write failed");
}
async function waitIdle() {
    const until = performance.now() + 5000;
    while (performance.now() < until) {
        const before = worker.tunnelStats();
        if (before.waiting && !before.ingress.queued && !before.egress.queued) {
            const start = performance.now();
            await delay(25);
            const after = worker.tunnelStats();
            if (after.waiting && after.waits === before.waits &&
                !after.ingress.queued && !after.egress.queued)
                return {stats: after, idleMs: performance.now() - start};
        } else await delay(5);
        check(pumpResult === null, "Pump exited early: " + pumpResult);
    }
    throw Error("worker did not enter stable idle wait");
}
try {
    check(crossOriginIsolated, "COOP/COEP not active");
    worker = createPodishWorkerClient();
    await worker.ready;
    result.dataset.ready = "true";
    pumpDone = worker.startTunnelPump(true).then(value => {
        pumpResult = value; return value;
    }, error => {
        pumpResult = "FAIL " + error.message; return pumpResult;
    });

    // A: the managed pump emits a diagnostic request, JS reflects it, and
    // smoltcp produces an echo reply that the managed pump validates.
    const seed = await nextPacket();
    verify(seed, 8, seedId, 1, seedPayload);
    let start = performance.now();
    send(reflect(seed));
    const reply = await nextPacket();
    verify(reply, 0, seedId, 1, seedPayload);
    evidence.A = {bytes: reply.length, reflectedRttMs: performance.now() - start};
    send(reflect(reply)); // reflect the reply too; an echo reply has no response
    console.log("PASS A reflector " + JSON.stringify(evidence.A));

    // B: no worker message or guest timer. Observe a stable worker wait for
    // 25ms, inject solely from the page, and require Atomics.wait returned ok
    // with the tunnel IRQ before reading (reading itself signals freed space).
    const idle = await waitIdle();
    start = performance.now();
    send(echoRequest(1));
    const wake = await outputReady(1000);
    const latencyMs = performance.now() - start;
    check(wake.notified > idle.stats.notified, "no matched Atomics.wait ok wake");
    check(wake.lastWaitUs >= 1000 && latencyMs < 1000, "unexpected wake timing");
    const b = worker.readTunnelPacket();
    verify(b, 0, jsId, 1, payload);
    evidence.B = {idleObservedMs: idle.idleMs, workerWaitMs: wake.lastWaitUs / 1000,
        responseMs: latencyMs, notifiedBefore: idle.stats.notified, notifiedAfter: wake.notified};
    console.log("PASS B JS notify " + JSON.stringify(evidence.B));

    const samples = [];
    const batchStart = performance.now();
    for (let seq = 2; seq < 102; seq++) {
        start = performance.now();
        send(echoRequest(seq));
        verify(await nextPacket(), 0, jsId, seq, payload);
        samples.push(performance.now() - start);
    }
    const elapsed = performance.now() - batchStart;
    const sorted = samples.slice().sort((a, b) => a-b);
    evidence.benchmark = {count: samples.length, elapsedMs: elapsed,
        averageMs: samples.reduce((a,b) => a+b, 0) / samples.length,
        p95Ms: sorted[Math.ceil(sorted.length * .95)-1], maxMs: sorted.at(-1),
        packetsPerSecond: samples.length * 1000 / elapsed, samplesMs: samples};
    console.log("PASS N=100 " + JSON.stringify({...evidence.benchmark, samplesMs: undefined}));

    // Fill both rings with no page consumer. The worker must park rather
    // than dequeue/drop when egress is full, and ingress must report -4.
    const accepted = [];
    let seq = 1000, rejected = 0;
    for (let round = 0; round < 20; round++) {
        for (let i = 0; i < TUNNEL_SLOT_COUNT; i++, seq++) {
            const packet = echoRequest(seq);
            const rc = worker.writeTunnelPacket(packet);
            if (rc === packet.length) accepted.push(seq);
            else { check(rc === TUNNEL_WOULD_BLOCK, "unexpected pressure rc=" + rc); rejected++; }
        }
        await delay(10);
        const state = worker.tunnelStats();
        if (state.egress.queued === TUNNEL_SLOT_COUNT &&
            state.ingress.queued === TUNNEL_SLOT_COUNT && state.waiting) break;
    }
    const full = worker.tunnelStats();
    check(full.egress.queued === TUNNEL_SLOT_COUNT && full.ingress.queued === TUNNEL_SLOT_COUNT &&
        full.waiting, "did not reach blocked full rings");
    check(worker.writeTunnelPacket(echoRequest(seq)) === TUNNEL_WOULD_BLOCK, "full ingress not observable");
    rejected++;
    for (const expected of accepted)
        verify(await nextPacket(), 0, jsId, expected, payload);
    const beforeStop = (await waitIdle()).stats;
    check(beforeStop.ingress.dropped === rejected && beforeStop.egress.dropped === 0,
        "pressure counts inconsistent");
    evidence.pressure = {accepted: accepted.length, rejected, full, drained: beforeStop};
    console.log("PASS pressure " + JSON.stringify(evidence.pressure));

    worker.stopTunnelPump();
    const summary = await Promise.race([pumpDone, delay(5000).then(() => "FAIL stop timeout")]);
    const counters = Object.fromEntries(Array.from(summary.matchAll(/(\w+)=(\d+)/g), m => [m[1], Number(m[2])]));
    check(summary.startsWith("PASS tunnel-pump ") && counters.seedReply === 1 &&
        counters.rx === 2 + 1 + 100 + accepted.length &&
        counters.tx === 1 + 1 + 100 + accepted.length &&
        counters.txBackpressure > 0 && counters.pending === 0, summary);
    evidence.managed = summary;
    evidence.final = worker.tunnelStats();
    console.log(summary);
    result.textContent = "PASS tunnel-sab A/B\n" + summary + "\n" +
        JSON.stringify({...evidence, benchmark: {...evidence.benchmark, samplesMs: undefined}}, null, 2);
} catch (error) {
    evidence.error = error.stack || error.message;
    result.textContent = "FAIL " + evidence.error;
} finally {
    worker?.stopTunnelPump();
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
                return


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    parser.add_argument("--chromium", type=Path)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--timeout-ms", type=int, default=120000)
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=True)
    errors = []
    with (args.out / "console.log").open("w") as log:
        def record(message):
            print(message, file=log, flush=True)

        def console(msg):
            record(f"console {msg.type}: {msg.text}")
            if msg.type == "error":
                errors.append(msg.text)

        def pageerror(error):
            record(f"page error: {error}")
            errors.append(str(error))

        handler = functools.partial(Handler, directory=str(args.wwwroot.resolve()))
        with ThreadingHTTPServer(("127.0.0.1", 0), handler) as server, sync_playwright() as playwright:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            browser = playwright.chromium.launch(executable_path=args.chromium)
            page = browser.new_page()
            page.on("console", console)
            page.on("pageerror", pageerror)
            page.on("requestfailed", lambda req: record(f"request failed: {req.url}: {req.failure}"))
            try:
                page.goto(f"http://127.0.0.1:{server.server_port}/probe", timeout=args.timeout_ms)
                page.wait_for_selector("pre[data-done]", state="attached", timeout=args.timeout_ms)
                result = page.locator("pre")
                text = result.inner_text()
                print(text)
                assert result.get_attribute("data-ready") == "true", text
                assert text.startswith("PASS tunnel-sab A/B"), text
            finally:
                try:
                    page.screenshot(path=args.out / "tunnel-sab.png", timeout=10000)
                    evidence = page.evaluate("window.evidence ?? {}")
                    evidence["consoleErrors"] = errors
                    (args.out / "result.json").write_text(json.dumps(evidence, indent=2) + "\n")
                    (args.out / "result.txt").write_text(page.locator("pre").inner_text(timeout=1000) + "\n")
                finally:
                    browser.close()
                    server.shutdown()
                    thread.join()
            assert not errors, errors
            print("Playwright assertion PASS (A/B, pressure, stop, no console errors)")


if __name__ == "__main__":
    main()
