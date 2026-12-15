"""Check OPFS mutation ordering and guest progress during a delayed Browser fsync."""

import argparse
import functools
from pathlib import Path
import subprocess
import tempfile
from threading import Event, Thread
import time
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

from cold_file_io import HERE, ProbeServer, handler_for, write_fixture


def payload_handler(fixture, wwwroot):
    # Only modify the served worker. Return a real short write on the first
    # queued transfer and gate the first flush after it, inside the worker FIFO.
    worker = "podish-opfs-payload-worker.mjs"
    source = (wwwroot / worker).read_text()
    dispatch = "async function dispatch(data) {"
    transfer = "return access[op](bytes, {at: offset});"
    if dispatch not in source or transfer not in source:
        raise RuntimeError(f"unexpected {worker} dispatch or transfer implementation")
    payload = source.replace(dispatch, """
let shortened = false;
async function dispatch(data) {
    if (data.op.endsWith('Queued')) {
        const reply = await fetch('/queued/' + data.op + '/' + data.offset, {cache: 'no-store'});
        if (!reply.ok) throw Error('OPFS trace or flush gate failed');
    }
""", 1).replace(transfer, """
        if (op === 'write' && state !== control && !shortened && bytes.length > 1) {
            shortened = true;
            const n = access.write(bytes.subarray(0, Math.floor(bytes.length / 2)), {at: offset});
            await fetch('/queued/short/' + (offset + n), {cache: 'no-store'});
            return n;
        }
        return access[op](bytes, {at: offset});
""", 1).encode()

    class Handler(handler_for(fixture)):
        armed = Event()
        held = Event()
        release = Event()
        trace = []

        def do_GET(self):
            path = urlsplit(self.path).path
            if path.endswith("/" + worker):
                script = payload if self.armed.is_set() else source.encode()
                self.send_response(200)
                self.send_header("Cache-Control", "no-store")
                self.send_header("Content-Type", "text/javascript")
                self.send_header("Content-Length", str(len(script)))
                self.end_headers()
                self.wfile.write(script)
                return
            if path.startswith("/queued/"):
                _, _, op, offset = path.split("/")
                self.trace.append((op, int(offset)))
                if op == "flushQueued" and not self.held.is_set() and any(k == "short" for k, _ in self.trace):
                    self.held.set()
                    if not self.release.wait(30):
                        self.send_error(504)
                        return
                self.send_response(204)
                self.end_headers()
                return
            super().do_GET()

    return Handler


def check_order(trace):
    ops = [op for op, _ in trace]
    first = ops.index("writeQueued")
    if "openQueued" not in ops[:first]:
        raise RuntimeError("missing queued open before write")
    short = ops.index("short")
    resume = ops.index("writeQueued", short + 1)
    if trace[resume][1] != trace[short][1]:
        raise RuntimeError("short write resumed at wrong offset")
    flush = ops.index("flushQueued", resume + 1)
    sizes = [offset for op, offset in trace[flush + 1:] if op == "truncateQueued"]
    if sizes != [13391, 14449]:
        raise RuntimeError(f"expected ordered shrink and extension, got {sizes}")
    resize = trace.index(("truncateQueued", 14449), flush + 1)
    final_flush = ops.index("flushQueued", resize + 1)
    if "closeQueued" not in ops[final_flush + 1:]:
        raise RuntimeError("missing queued close after fdatasync")


def run_case(browser, options):
    with tempfile.TemporaryDirectory() as temp:
        fixture = Path(temp)
        guest = fixture / "guest"
        target = "x86-linux-musl" if options.arch == "i386" else "aarch64-linux-musl"
        subprocess.run([options.zig, "cc", "-target", target, "-O3", "-static", "-s", "-Wall", "-Wextra",
                        "-Werror", HERE / "opfs_mutation_guest.c", "-o", guest], check=True)
        write_fixture(fixture, guest.read_bytes(), extra_dirs=["/data", "/run"])
        probe = payload_handler(fixture, options.wwwroot)
        handler = functools.partial(probe, directory=options.wwwroot)
        with ProbeServer(("127.0.0.1", 0), handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            context = browser.new_context()
            url = f"http://127.0.0.1:{server.server_port}/probe?vcpus={options.vcpus}&volume=mutation"
            try:
                for phase in ("SEEDED", "RESIZED", "REMOVED"):
                    page = context.new_page()
                    errors = []
                    page.on("pageerror", lambda err: errors.append(str(err)))
                    result = page.locator("pre")
                    if phase != "SEEDED":
                        probe.armed.set()
                    probe.trace.clear()
                    page.goto(url)
                    page.wait_for_function("!!window.advanceGuest || !!document.querySelector('pre').dataset.error")
                    if error := result.get_attribute("data-error"):
                        raise RuntimeError(error)
                    if phase == "RESIZED":
                        if not probe.held.wait(10):
                            raise RuntimeError("no queued flush after short write")
                        until = time.monotonic() + 0.5
                        page.evaluate("window.advanceGuest()")
                        page.wait_for_function("document.querySelector('pre').textContent.includes('SIBLING completed')",
                                               timeout=10000)
                        time.sleep(max(0, until - time.monotonic()))
                        if "FLUSH completed" in result.inner_text():
                            raise RuntimeError("fsync returned before worker flush")
                        probe.release.set()
                    page.wait_for_selector("pre[data-exit]", state="attached")
                    if result.get_attribute("data-exit") != "0" or phase not in result.inner_text():
                        raise RuntimeError(f"expected {phase} and exit 0")
                    if phase == "RESIZED":
                        check_order(probe.trace)
                    if phase == "REMOVED":
                        ops = [op for op, _ in probe.trace]
                        if ops.count("removeQueued") != 1 or ops.index("closeQueued") > ops.index("removeQueued"):
                            raise RuntimeError("expected one queued removal after close")
                    count = page.evaluate("""async () => {
                        const root = await navigator.storage.getDirectory();
                        const parent = await root.getDirectoryHandle('podish-data-volumes-v1');
                        const volume = await parent.getDirectoryHandle('mutation');
                        const live = await volume.getDirectoryHandle('live');
                        let n = 0;
                        for await (const name of live.keys()) n++;
                        return n;
                    }""")
                    if count != (0 if phase == "REMOVED" else 1):
                        raise RuntimeError(f"unexpected external payload count {count}")
                    page.close()
                    print(f"{options.arch} OPFS mutations ({options.vcpus} vCPU) {phase}: passed")
            except Exception as exc:
                raise RuntimeError(f"{phase}: {exc}\ntrace: {probe.trace}\n"
                                   f"guest: {result.text_content(timeout=2000)}\n{errors}") from exc
            finally:
                probe.release.set()
                context.close()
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
        try:
            run_case(browser, options)
        finally:
            browser.close()


if __name__ == "__main__":
    main()
