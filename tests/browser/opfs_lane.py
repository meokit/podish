"""Prove AArch64 Workers submit cold OPFS reads across descriptor reuse."""

import argparse
import functools
from pathlib import Path
import re
import subprocess
import tempfile
from threading import Event, Thread
import time

from playwright.sync_api import sync_playwright

from cold_file_io import HERE, ProbeServer, write_fixture
from opfs_read import payload_handler


def run(browser, options):
    with tempfile.TemporaryDirectory() as tmp:
        fixture = Path(tmp)
        guest = fixture / "guest"
        mode = options.mode
        subprocess.run([options.zig, "cc", "-target", "aarch64-linux-musl", "-O3", "-static", "-pthread", "-s",
                        f"-DMODE={mode}", HERE / "opfs_lane_guest.c", "-o", guest], check=True)
        write_fixture(fixture, guest.read_bytes(), extra_dirs=["/data", "/run"])
        requested, release = Event(), Event()
        probe = payload_handler(fixture, options.wwwroot, requested, release)
        handler = functools.partial(probe, directory=options.wwwroot)
        with ProbeServer(("127.0.0.1", 0), handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            page = browser.new_page()
            result = page.locator("pre")
            errors, summaries = [], []

            def on_console(msg):
                if msg.type == "error":
                    errors.append(msg.text)
                if "[browser-smp] repeated=" in msg.text:
                    summaries.append(msg.text)

            page.on("console", on_console)
            page.on("pageerror", lambda error: errors.append(str(error)))
            try:
                for seed in (True, False):
                    if not seed:
                        probe.armed.set()
                    query = f"vcpus={options.vcpus}&volume=opfs&smpProfile={int(not seed)}"
                    page.goto(f"http://127.0.0.1:{server.server_port}/probe?{query}")
                    page.wait_for_function("!!window.advanceGuest || !!document.querySelector('pre').dataset.error")
                    if error := result.get_attribute("data-error"):
                        raise RuntimeError(error)
                    if not seed:
                        if not requested.wait(10):
                            raise RuntimeError("no queued cold page")
                        until = time.monotonic() + 0.5
                        page.evaluate("window.advanceGuest()")
                        page.wait_for_function("document.querySelector('pre').textContent.includes('SIBLING completed')",
                                               timeout=10000)
                        time.sleep(max(0, until - time.monotonic()))
                        if "LANES completed" in result.inner_text():
                            raise RuntimeError("read returned before OPFS resumed")
                        release.set()
                    page.wait_for_selector("pre[data-exit]", state="attached")
                    expected = "SEEDED" if seed else "LANES completed"
                    if result.get_attribute("data-exit") != "0" or expected not in result.inner_text():
                        raise RuntimeError(f"expected {expected} and exit 0")
                adopted = sum(map(int, re.findall(r"\brust_io_adopted=(\d+)", "\n".join(summaries))))
                submitted = sum(map(int, re.findall(r"\brust_io_submitted=(\d+)", "\n".join(summaries))))
                if adopted > submitted or (options.vcpus == 1 and submitted):
                    raise RuntimeError("unexpected Worker submission count")
                # Four distinct cold pages must reach the transport. Signal
                # restart and exit can also require a replacement request.
                if options.vcpus > 1 and adopted < 4:
                    raise RuntimeError(f"only {adopted} cold Worker requests adopted")
                if options.vcpus > 1 and options.mode == "PROTECT" and submitted <= adopted:
                    raise RuntimeError("the resident retry should discard its unused reservation")
                print(f"AArch64 OPFS {mode} ({options.vcpus} vCPU): passed, {submitted} submitted, {adopted} adopted")
            except Exception as exc:
                raise RuntimeError(f"{exc}\nguest: {result.text_content()}\n{summaries}\n{errors}") from exc
            finally:
                release.set()
                page.close()
                server.shutdown()
                thread.join()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    parser.add_argument("--chromium", type=Path)
    parser.add_argument("--vcpus", type=int, choices=(1, 2, 3, 4), default=4)
    variant = parser.add_mutually_exclusive_group()
    parser.set_defaults(mode="REUSE")
    variant.add_argument("--protect", dest="mode", action="store_const", const="PROTECT",
                         help="revoke the first destination while its request is held")
    variant.add_argument("--kill", dest="mode", action="store_const", const="KILL_READER",
                         help="kill the first reader while its request is held")
    variant.add_argument("--restart", dest="mode", action="store_const", const="RESTART",
                         help="interrupt the first pread with SA_RESTART")
    parser.add_argument("--zig", default="zig")
    args = parser.parse_args()
    with sync_playwright() as playwright:
        chrome = playwright.chromium.launch(executable_path=args.chromium)
        run(chrome, args)
        chrome.close()
