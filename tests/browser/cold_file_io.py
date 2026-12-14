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
from threading import Event, Thread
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


def write_fixture(directory, guest, *, extra_dirs=()):
    directories = ["/", "/bin", "/dev", "/proc", "/sys", "/tmp", *extra_dirs]
    files = [dict(Path=path, Type=0x4000, Mode=0o755) for path in directories]
    files.append(dict(Path="/bin/sh", Type=0x8000, Mode=0o755, Size=len(guest),
                      InlineData=base64.b64encode(guest).decode()))
    layers = []
    for name in ("slow", "fast"):
        entry = dict(Path=f"/{name}", Type=0x8000, Mode=0o644, Size=4, DataOffset=0, BlobDigest=name)
        (directory / f"{name}.json").write_text(json.dumps([entry, *files] if name == "slow" else [entry]))
        (directory / f"{name}.bin").write_bytes(name.upper().encode())
        layers.append(dict(Digest=name, MediaType="", Size=4, BlobPath=f"{name}.bin", IndexPath=f"{name}.json"))
    image = dict(ImageReference="test", Registry="", Repository="", Tag="", ManifestDigest="",
                 StoreDirectory="", Layers=layers)
    (directory / "image.json").write_text(json.dumps(image))


class ProbeServer(ThreadingHTTPServer):
    request_queue_size = 128


def handler_for(fixture, requested=None, release=None, *, fail_first=False):
    class Handler(CoopCoepHandler):
        slow_requests = 0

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
                payload = PAGE.encode()
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)
                return
            if path == "/fixture/slow.bin" and requested is not None and release is not None:
                Handler.slow_requests += 1
                first = Handler.slow_requests == 1
                requested.set()
                if not release.wait(20):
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
        target, machine, source = {
            "i386": ("i386-linux-gnu", "elf_i386", "cold_file_guest.S"),
            "aarch64": ("aarch64-linux-gnu", "aarch64linux", "cold_file_guest_aarch64.S"),
        }[options.arch]
        subprocess.run([options.clang, f"--target={target}", *define, "-c", HERE / source,
                        "-o", guest_object], check=True)
        subprocess.run([options.linker, "-m", machine, guest_object, "-o", guest_elf], check=True)
        write_fixture(fixture, guest_elf.read_bytes())
        requested = Event()
        release = Event()
        probe = handler_for(fixture, requested, release, fail_first=fail_first)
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
                page.wait_for_function("document.querySelector('pre').textContent.includes('FAST completed')")
                if case != "kill":
                    release.set()
                page.wait_for_selector("pre[data-exit]", state="attached")
                assert result.get_attribute("data-exit") == "0", result.inner_text()
                assert ("SLOW completed" in result.inner_text()) == (case != "kill"), result.inner_text()
                if check_faults:
                    # Successful replies can feed the retry from the immutable
                    # cache. A stale HTTP failure must trigger a fresh request.
                    if fail_first and probe.slow_requests != 2:
                        raise RuntimeError(f"Expected one retry, saw {probe.slow_requests} requests")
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
        browser.close()


if __name__ == "__main__":
    main()
