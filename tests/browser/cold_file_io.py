"""Run cold-file scheduling tests against a published Podish browser wwwroot."""

import argparse
import base64
import functools
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from threading import Event, Lock, Thread
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
sys.path.insert(0, str(ROOT / "scripts"))

from serve_browserwasm import CoopCoepHandler

PAGE = """
<!doctype html><meta charset="utf-8"><pre></pre>
<script type="module">
import {createPodishWorkerClient} from "/src/worker-client.js";
const podishWorker = createPodishWorkerClient();
const result = document.querySelector("pre");
const decoder = new TextDecoder();
podishWorker.onOutput((_, data) => result.textContent += decoder.decode(data));
podishWorker.onControl((data) => {
    if (data[0] === 2 && data.length >= 5)
        result.dataset.exit = new DataView(data.buffer, data.byteOffset).getInt32(1, true);
});
try {
    const image = new URL("/fixture/image.json", location.href);
    const volume = new URLSearchParams(location.search).get("volume");
    const session = JSON.parse(volume
        ? await podishWorker.invoke("StartPersistentStoredImageShell", [image.href, volume, 16777216, 24, 80])
        : await podishWorker.invoke("StartStoredImageShell", [image.href]));
    if (!session.ok) throw Error(session.error);
    podishWorker.startRunLoop();
    window.advanceGuest = () => podishWorker.writeInput(new TextEncoder().encode("\\n"));
} catch (error) {
    result.dataset.error = error.message;
}
</script>
"""


def write_fixture(directory, guest, *, extra_dirs=(), slow_offset=0, slow_data=b"SLOW"):
    directories = ["/", "/bin", "/dev", "/proc", "/sys", "/tmp", *extra_dirs]
    files = [dict(Path=path, Type=0x4000, Mode=0o755) for path in directories]
    files.append(dict(Path="/bin/sh", Type=0x8000, Mode=0o755, Size=len(guest),
                      InlineData=base64.b64encode(guest).decode()))
    layers = []
    for name in ("slow", "fast"):
        offset = slow_offset if name == "slow" else 0
        data = slow_data if name == "slow" else b"FAST"
        entry = dict(Path=f"/{name}", Type=0x8000, Mode=0o644, Size=len(data), DataOffset=offset, BlobDigest=name)
        (directory / f"{name}.json").write_text(json.dumps([entry, *files] if name == "slow" else [entry]))
        (directory / f"{name}.bin").write_bytes(bytes(offset) + data)
        layers.append(dict(Digest=name, MediaType="", Size=offset + len(data), BlobPath=f"{name}.bin", IndexPath=f"{name}.json"))
    image = dict(ImageReference="test", Registry="", Repository="", Tag="", ManifestDigest="",
                 StoreDirectory="", Layers=layers)
    (directory / "image.json").write_text(json.dumps(image))


class ProbeServer(ThreadingHTTPServer):
    request_queue_size = 128


def handler_for(fixture, requested=None, release=None, *, fail_first=False, hold_range=None, page=PAGE):
    class Handler(CoopCoepHandler):
        slow_ranges = []
        slow_lock = Lock()
        hold_expired = Event()
        retried = Event()

        def translate_path(self, path):
            path = urlsplit(path).path
            if path in ("/src/worker-client.js", "/src/desktop-touch.js", "/src/image-cache.js",
                        "/src/exit-notice.js", "/src/image-cache-compression.js"):
                return str(ROOT / "Podish.Browser/frontend/src" / Path(path).name)
            if path.startswith("/fixture/"):
                return str(fixture / Path(path).name)
            if path.startswith("/public/"):
                return super().translate_path(path.removeprefix("/public"))
            return super().translate_path(path)

        def do_GET(self):
            path = urlsplit(self.path).path
            if path == "/probe":
                payload = page.encode()
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)
                return
            if (path == "/fixture/slow.bin" and requested is not None and release is not None
                    and (hold_range is None or self.headers.get("Range") == hold_range)):
                with Handler.slow_lock:
                    first = not Handler.slow_ranges
                    Handler.slow_ranges.append(self.headers.get("Range"))
                requested.set()
                if not first:
                    Handler.retried.set()
                if not release.wait(20):
                    Handler.hold_expired.set()
                    self.send_error(504)
                    return
                if fail_first and first:
                    self.send_error(503)
                    return
            try:
                super().do_GET()
            except (BrokenPipeError, ConnectionResetError):
                # A killed guest can cancel the response before its body is sent.
                return

        def log_message(self, format, *args):
            pass

    return Handler


def run_case(browser, options, case, *, fail_first=False):
    with tempfile.TemporaryDirectory() as temp:
        fixture = Path(temp)
        guest_object = fixture / "guest.o"
        guest_elf = fixture / "guest.elf"
        define = [] if case == "read" else [f"-DTEST_{case.upper()}"]
        shared = case in ("coalesce", "cancel", "retry", "restart")
        overlay = case in ("copy", "copy_error", "copy_cancel")
        if shared or overlay:
            source = "cold_file_overlay_guest.c" if overlay else "cold_file_shared_guest.c"
            target = "x86-linux-musl" if options.arch == "i386" else "aarch64-linux-musl"
            subprocess.run([options.zig, "cc", "-target", target, "-O3", "-static", "-s", *define,
                            HERE / source, "-o", guest_elf], check=True)
        else:
            target, machine, source = {
                "i386": ("i386-linux-gnu", "elf_i386", "cold_file_guest.S"),
                "aarch64": ("aarch64-linux-gnu", "aarch64linux", "cold_file_guest_aarch64.S"),
            }[options.arch]
            subprocess.run([options.clang, f"--target={target}", *define, "-c", HERE / source,
                            "-o", guest_object], check=True)
            subprocess.run([options.linker, "-m", machine, guest_object, "-o", guest_elf], check=True)
        # Both three-byte reads span the same 128 KiB chunk boundary. The
        # second chunk is short and must survive cancellation of the initiator.
        cross_chunk = case in ("coalesce", "cancel")
        hold_range = None
        if overlay:
            # The first 64 KiB of copy-up end at a cache boundary. Hold only
            # the tail window so the sibling can independently read across it.
            write_fixture(fixture, guest_elf.read_bytes(), slow_offset=65536, slow_data=b"L" * 65536 + b"SLOW")
            hold_range = "bytes=131072-262143"
        else:
            write_fixture(fixture, guest_elf.read_bytes(), slow_offset=128 * 1024 - 2 if cross_chunk else 0)
        requested = Event()
        release = Event()
        probe = handler_for(fixture, requested, release, fail_first=fail_first, hold_range=hold_range)
        handler = functools.partial(probe, directory=options.wwwroot)
        with ProbeServer(("127.0.0.1", 0), handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            page = browser.new_page()
            check_faults = options.check_pager and case in ("mmap", "reprotect", "unrelated")
            profile = []
            if check_faults:
                page.on("console", lambda msg: profile.append(msg.text) if "[browser-svc-rounds]" in msg.text else None)
            page.on("pageerror", lambda error: print(f"page error: {error}", file=sys.stderr))
            page.on("console", lambda msg: print(f"browser {msg.type}: {msg.text}", file=sys.stderr)
                    if msg.type == "error" else None)
            try:
                query = f"vcpus={options.vcpus}" + ("&svcProfile=1" if check_faults else "")
                page.goto(f"http://127.0.0.1:{server.server_port}/probe?{query}")
                # Playwright invokes function-valued predicates. Do not send
                # stdin before the slow request has reached the server.
                page.wait_for_function("!!window.advanceGuest || !!document.querySelector('pre').dataset.error")
                result = page.locator("pre")
                assert not result.get_attribute("data-error"), result.get_attribute("data-error")
                assert requested.wait(10), "the cold file request did not arrive"
                page.evaluate("window.advanceGuest()")
                # Require sibling progress while the cold response is still held by the server.
                page.wait_for_function("""() => {
                    const pre = document.querySelector('pre');
                    return pre.textContent.includes('FAST completed') || pre.hasAttribute('data-exit');
                }""")
                assert "FAST completed" in result.inner_text(), result.inner_text()
                if case in ("restart", "copy_cancel"):
                    # A fresh open must not join the abandoned stream. Keep
                    # the old response held until a new HTTP request arrives.
                    assert probe.retried.wait(10), "fresh read joined a cancelled request"
                if case != "kill":
                    release.set()
                page.wait_for_selector("pre[data-exit]", state="attached")
                assert result.get_attribute("data-exit") == "0", result.inner_text()
                assert ("SLOW completed" in result.inner_text()) == (case != "kill"), result.inner_text()
                if probe.hold_expired.is_set():
                    raise RuntimeError(f"{case}: HTTP hold timed out before guest progress")
                with probe.slow_lock:
                    ranges = list(probe.slow_ranges)
                if shared:
                    expected = 2 if fail_first or case == "restart" else 1
                    last = (256 if cross_chunk else 128) * 1024 - 1
                    if ranges != [f"bytes=0-{last}"] * expected:
                        raise RuntimeError(f"{case}: expected {expected} requests for the same range, saw {ranges}")
                if overlay:
                    expected = 1 if case == "copy" else 2
                    if len(ranges) != expected:
                        raise RuntimeError(f"{case}: expected {expected} copy-up tail requests, saw {ranges}")
                if check_faults:
                    # Successful replies can feed the retry from the immutable
                    # cache. A stale HTTP failure must trigger a fresh request.
                    if fail_first and len(ranges) != 2:
                        raise RuntimeError(f"Expected one retry, saw {len(ranges)} requests")
                    stale = re.findall(r"\bstale_faults=(\d+)", "\n".join(profile))
                    expected = 1 if case == "reprotect" else 0
                    if stale != [str(expected)]:
                        raise RuntimeError(f"{case}: expected stale_faults={expected}, got {profile}")
            finally:
                release.set()
                page.close()
                server.shutdown()
                thread.join()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    parser.add_argument("--chromium", type=Path, help="use an installed Chromium instead of Playwright's download")
    parser.add_argument("--arch", choices=("i386", "aarch64"), default="i386")
    parser.add_argument("--vcpus", type=int, choices=(1, 2, 3, 4), default=1)
    parser.add_argument("--check-pager", action="store_true",
                        help="Check stale file fault rejection on an AArch64 SMP publish")
    parser.add_argument("--zig", default="zig")
    parser.add_argument("--clang", default="clang")
    parser.add_argument("--linker", default="ld.lld")
    options = parser.parse_args()
    if options.check_pager and options.arch != "aarch64":
        parser.error("--check-pager requires --arch aarch64")
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=options.chromium)
        for case in ("read", "mmap", "pusha", "kill"):
            run_case(browser, options, case)
            print(f"{case}: passed")
        if options.check_pager:
            run_case(browser, options, "unrelated")
            print("reprotect separate mapping: passed")
            run_case(browser, options, "reprotect")
            print("reprotect: passed")
            run_case(browser, options, "reprotect", fail_first=True)
            print("reprotect with stale HTTP 503: passed")
        for case in ("coalesce", "cancel", "retry", "restart"):
            run_case(browser, options, case, fail_first=case == "retry")
            print(f"shared window {case}: passed")
        for case in ("copy", "copy_error", "copy_cancel"):
            run_case(browser, options, case, fail_first=case == "copy_error")
            print(f"overlay {case}: passed")
        browser.close()


if __name__ == "__main__":
    main()
