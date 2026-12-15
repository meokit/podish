"""Race a Browser OPFS msync with a second store through a forked mapping."""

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


def payload_handler(fixture, wwwroot, fail_first):
    # Inspect the worker's owned copy at the final transfer, so a stale flush
    # cannot be hidden by a close-time write or an in-memory guest cache hit.
    worker = "podish-opfs-payload-worker.mjs"
    source = (wwwroot / worker).read_text()
    transfer = "return access[op](bytes, {at: offset});"
    flush = "case 'flush': access.flush(); return 0;"
    if transfer not in source or flush not in source:
        raise RuntimeError(f"unexpected {worker} transfer or flush implementation")
    payload = source.replace(transfer, """
        const kind = state === control ? 'sync' : 'queued';
        if (op === 'read') {
            const reply = await fetch(`/read/${kind}/${offset}/${length}`, {cache: 'no-store'});
            if (!reply.ok) throw Error('OPFS read trace failed');
        }
        if (op === 'write') {
            const first = bytes[0], last = bytes.at(-1);
            const reply = await fetch(`/write/${kind}/${offset}/${length}/${first}/${last}`, {cache: 'no-store'});
            if (!reply.ok || bytes[0] !== first || bytes.at(-1) !== last)
                throw Error('OPFS msync gate or snapshot failed');
        }
        return access[op](bytes, {at: offset});
""", 1).replace(flush, """
        case 'flush': {
            const route = state === control ? '/flush/sync' : '/flush/queued';
            const reply = await fetch(route, {cache: 'no-store'});
            if (!reply.ok) throw Error('OPFS flush gate failed');
            access.flush();
            return 0;
        }
""", 1).encode()

    class Handler(handler_for(fixture)):
        armed = Event()
        write_held = Event()
        release_write = Event()
        flush_held = Event()
        release_flush = Event()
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
            if path.startswith(("/read/", "/write/", "/flush/")):
                self.trace.append(path)
                if path.startswith("/write/"):
                    self.write_held.set()
                    allowed = self.release_write.wait(30)
                elif self.write_held.is_set():
                    first = not self.flush_held.is_set()
                    self.flush_held.set()
                    allowed = self.release_flush.wait(30)
                    if allowed and first and fail_first:
                        self.send_error(503)
                        return
                else:
                    # Closing the original fd can flush before the first dirty store.
                    allowed = True
                if not allowed:
                    self.send_error(504)
                    return
                self.send_response(204)
                self.end_headers()
                return
            super().do_GET()

    return Handler


def race(page, probe, result):
    if not probe.write_held.wait(10):
        raise RuntimeError("no OPFS write from msync")
    if "/read/queued/8192/4096" not in probe.trace or "/read/sync/8192/4096" in probe.trace:
        raise RuntimeError("writable shared mapping did not queue its cold fault")
    if not probe.trace[-1].startswith("/write/queued/8192/4096/65/"):
        raise RuntimeError("expected a queued write of just the target page")
    until = time.monotonic() + 0.5
    page.evaluate("window.advanceGuest()")
    page.wait_for_function("document.querySelector('pre').textContent.includes('SIBLING completed')", timeout=10000)
    time.sleep(max(0, until - time.monotonic()))
    if "FIRST completed" in result.inner_text():
        raise RuntimeError("msync returned before worker write")
    probe.release_write.set()
    if not probe.flush_held.wait(10) or probe.trace[-1] != "/flush/queued":
        raise RuntimeError("missing queued durability barrier")
    page.wait_for_timeout(250)
    if "FIRST completed" in result.inner_text():
        raise RuntimeError("msync returned before worker flush")
    probe.release_flush.set()
    page.wait_for_function("document.querySelector('pre').textContent.includes('TARGET completed')", timeout=10000)
    writes = [path for path in probe.trace if path.startswith("/write/")]
    if any(not path.startswith("/write/queued/8192/4096/") for path in writes):
        raise RuntimeError("msync wrote beyond the requested page")
    if writes[-1] != "/write/queued/8192/4096/66/67" or probe.trace[-1] != "/flush/queued":
        raise RuntimeError("second msync did not persist the racing stores")
    page.evaluate("window.advanceGuest()")
    page.wait_for_function("document.querySelector('pre').textContent.includes('OTHER completed')", timeout=10000)
    if not probe.trace[-2].startswith("/write/queued/4096/4096/88/") or probe.trace[-1] != "/flush/queued":
        raise RuntimeError("msync lost the other dirty page")
    page.evaluate("window.advanceGuest()")


def run_case(browser, options):
    with tempfile.TemporaryDirectory() as temp:
        fixture = Path(temp)
        guest = fixture / "guest"
        target = "x86-linux-musl" if options.arch == "i386" else "aarch64-linux-musl"
        flags = ["-DFAIL_FIRST_FLUSH"] if options.fail_first else []
        subprocess.run([options.zig, "cc", "-target", target, "-O3", "-static", "-s", "-Wall", "-Wextra", *flags,
                        "-Werror", HERE / "opfs_msync_guest.c", "-o", guest], check=True)
        write_fixture(fixture, guest.read_bytes(), extra_dirs=["/data", "/run"])
        probe = payload_handler(fixture, options.wwwroot, options.fail_first)
        handler = functools.partial(probe, directory=options.wwwroot)
        with ProbeServer(("127.0.0.1", 0), handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            context = browser.new_context()
            url = f"http://127.0.0.1:{server.server_port}/probe?vcpus={options.vcpus}&volume=msync"
            try:
                for phase in ("SEEDED", "SYNCED", "VERIFIED"):
                    page = context.new_page()
                    errors = []
                    page.on("pageerror", lambda err: errors.append(str(err)))
                    result = page.locator("pre")
                    if phase == "SYNCED":
                        probe.armed.set()
                    page.goto(url)
                    page.wait_for_function("!!window.advanceGuest || !!document.querySelector('pre').dataset.error")
                    if error := result.get_attribute("data-error"):
                        raise RuntimeError(error)
                    if phase == "SYNCED":
                        race(page, probe, result)
                    page.wait_for_selector("pre[data-exit]", state="attached")
                    if result.get_attribute("data-exit") != "0" or phase not in result.inner_text():
                        raise RuntimeError(f"expected {phase} and exit 0")
                    page.close()
                    print(f"{options.arch} OPFS msync ({options.vcpus} vCPU) {phase}: passed")
            except Exception as exc:
                raise RuntimeError(f"{phase}: {exc}\ntrace: {probe.trace}\n"
                                   f"guest: {result.text_content(timeout=2000)}\n{errors}") from exc
            finally:
                probe.release_write.set()
                probe.release_flush.set()
                context.close()
                server.shutdown()
                thread.join()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    parser.add_argument("--chromium", type=Path, help="installed Chromium executable")
    parser.add_argument("--arch", choices=("aarch64", "i386"), default="aarch64")
    parser.add_argument("--vcpus", type=int, choices=(1, 2, 3, 4), default=1)
    parser.add_argument("--fail-first", action="store_true", help="fail the first mapped flush and verify EIO on msync")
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
