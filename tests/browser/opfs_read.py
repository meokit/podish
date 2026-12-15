"""Prove a sibling makes progress during a cold OPFS read on Browser."""

import argparse
import functools
from pathlib import Path
import subprocess
import sys
import tempfile
import time
from threading import Event, Thread
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

from cold_file_io import HERE, PAGE, ProbeServer, handler_for, write_fixture


# Reflect one UDP packet on the isolated guest tunnel while OPFS is paused.
# Swapping address and port pairs preserves both checksums.
PROBE_PAGE = PAGE.replace("podishWorker.startRunLoop();", """
    podishWorker.startRunLoop();
    window.echoGuest = async () => {
        if (!await podishWorker.waitForTunnelOutput(5000)) throw Error("missing guest UDP output");
        const pkt = podishWorker.readTunnelPacket();
        if (!pkt || pkt.length !== 32 || pkt[0] !== 0x45 || pkt[9] !== 17 ||
            decoder.decode(pkt.subarray(28)) !== "PING") throw Error("unexpected guest packet");
        const view = new DataView(pkt.buffer, pkt.byteOffset, pkt.byteLength);
        if (view.getUint32(16) !== 0x0a580001 || view.getUint16(22) !== 26054)
            throw Error("unexpected guest destination");
        for (const [i, j] of [[12,16],[13,17],[14,18],[15,19],[20,22],[21,23]])
            [pkt[i], pkt[j]] = [pkt[j], pkt[i]];
        if (podishWorker.writeTunnelPacket(pkt) !== pkt.length) throw Error("guest UDP ingress failed");
    };
""")


def payload_handler(fixture, wwwroot, requested, release):
    # Inject a gate into the served copy only. Let the guest warm the page at 16 KiB, then hold its first cold read
    # inside dispatch so the real worker still serializes subsequent calls.
    worker = "podish-opfs-payload-worker.mjs"
    source = (wwwroot / worker).read_text()
    marker = "async function dispatch(data) {"
    if marker not in source or "readQueued" not in source:
        raise RuntimeError(f"{worker} does not support queued reads or its dispatch entry changed")
    payload = source.replace(marker, """
let held = false;
async function dispatch(data) {
    if (data.op === 'readQueued' && data.offset < 16384 && !held) {
        held = true;
        const reply = await fetch('/hold');
        if (!reply.ok) throw Error('payload gate timed out');
    }
""", 1).encode()

    class Handler(handler_for(fixture, page=PROBE_PAGE)):
        armed = Event()

        def do_GET(self):
            path = urlsplit(self.path).path
            if self.armed.is_set() and path.endswith("/" + worker):
                self.send_response(200)
                self.send_header("Content-Type", "text/javascript")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)
                return
            if path == "/hold":
                requested.set()
                self.send_response(204 if release.wait(30) else 504)
                self.end_headers()
                return
            super().do_GET()

    return Handler


def run_case(browser, options, case):
    with tempfile.TemporaryDirectory() as temp:
        fixture = Path(temp)
        guest = fixture / "guest"
        define = [] if case == "read" else [f"-DTEST_{case.upper()}"]
        target = "x86-linux-musl" if options.arch == "i386" else "aarch64-linux-musl"
        subprocess.run([options.zig, "cc", "-target", target, "-O3", "-static", "-pthread", "-s",
                        *define, HERE / "opfs_read_guest.c", "-o", guest], check=True)
        write_fixture(fixture, guest.read_bytes(), extra_dirs=["/data", "/run"])
        requested = Event()
        release = Event()
        probe = payload_handler(fixture, options.wwwroot, requested, release)
        handler = functools.partial(probe, directory=options.wwwroot)
        with ProbeServer(("127.0.0.1", 0), handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            page = browser.new_page()
            page.on("pageerror", lambda err: print(f"page error: {err}", file=sys.stderr))
            errors = []
            page.on("console", lambda msg: errors.append(msg.text) if msg.type == "error" else None)
            result = page.locator("pre")
            try:
                for seed in (True, False):
                    if not seed:
                        probe.armed.set()
                    page.goto(f"http://127.0.0.1:{server.server_port}/probe?vcpus={options.vcpus}&volume=opfs")
                    page.wait_for_function("!!window.advanceGuest || !!document.querySelector('pre').dataset.error")
                    if error := result.get_attribute("data-error"):
                        raise RuntimeError(error)
                    if not seed:
                        if not requested.wait(10):
                            raise RuntimeError("no queued OPFS request")
                        # Keep the real payload worker occupied for at least 500 ms.
                        until = time.monotonic() + 0.5
                        page.evaluate("window.advanceGuest()")
                        page.evaluate("window.echoGuest()")
                        page.wait_for_function("document.querySelector('pre').textContent.includes('SIBLING completed')",
                                               timeout=10000)
                        time.sleep(max(0, until - time.monotonic()))
                        if "PAYLOAD completed" in result.inner_text():
                            raise RuntimeError("guest read returned before the gate was released")
                        release.set()
                    page.wait_for_selector("pre[data-exit]", state="attached")
                    expected = "SEEDED" if seed else "PAYLOAD completed"
                    if result.get_attribute("data-exit") != "0" or expected not in result.inner_text():
                        raise RuntimeError(f"expected {expected} and exit 0")
            except Exception as exc:
                raise RuntimeError(f"{case}: {exc}\nguest: {result.text_content(timeout=2000)}\n{errors}") from exc
            finally:
                release.set()
                page.close()
                server.shutdown()
                thread.join()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    parser.add_argument("--chromium", type=Path, help="installed Chromium executable")
    parser.add_argument("--arch", choices=("aarch64", "i386"), default="aarch64")
    parser.add_argument("--vcpus", type=int, choices=(1, 2, 3, 4), default=1)
    parser.add_argument("--zig", default="zig")
    options = parser.parse_args()
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=options.chromium)
        for case in ("read", "pread", "mmap"):
            run_case(browser, options, case)
            print(f"{options.arch} OPFS {case} ({options.vcpus} vCPU): passed")
        browser.close()


if __name__ == "__main__":
    main()
