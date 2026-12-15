"""Check Browser scheduling across yields, affinity changes, futex waits and thread exit."""

import argparse
import functools
from pathlib import Path
import re
import subprocess
import tempfile
from threading import Thread

from playwright.sync_api import sync_playwright

from cold_file_io import HERE, ProbeServer, handler_for, write_fixture


def run(browser, options):
    with tempfile.TemporaryDirectory() as tmp:
        fixture = Path(tmp)
        guest = fixture / "guest"
        target = "x86-linux-musl" if options.arch == "i386" else "aarch64-linux-musl"
        subprocess.run([options.zig, "cc", "-target", target, "-O3", "-static", "-pthread", "-s",
                        HERE / "ready_queue_guest.c", "-o", guest], check=True)
        write_fixture(fixture, guest.read_bytes())
        handler = functools.partial(handler_for(fixture), directory=options.wwwroot)
        with ProbeServer(("127.0.0.1", 0), handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            page = browser.new_page()
            result = page.locator("pre")
            errors, page_errors, summaries = [], [], []

            def on_console(msg):
                if msg.type == "error":
                    errors.append(msg.text)
                if "[browser-smp] repeated=" in msg.text:
                    summaries.append(msg.text)

            page.on("pageerror", lambda error: page_errors.append(str(error)))
            page.on("console", on_console)
            try:
                query = f"vcpus={options.vcpus}&smpProfile=1"
                page.goto(f"http://127.0.0.1:{server.server_port}/probe?{query}")
                page.wait_for_selector("pre[data-exit], pre[data-error]", state="attached")
                marker = f"ready-queue-ok cpus={options.vcpus} handoffs=432"
                output = result.inner_text()
                if result.get_attribute("data-exit") != "0" or marker not in output or "process-state-ok" not in output:
                    raise RuntimeError(result.get_attribute("data-error") or "guest failed")
                if page_errors:
                    raise RuntimeError(f"uncaught page errors: {page_errors}")
                if options.vcpus > 1:
                    for key in ("rust_identity", "rust_futex"):
                        if not re.search(rf"\b{key}=[1-9]", "\n".join(summaries)):
                            raise RuntimeError(f"missing Worker activity for {key}")
                print(f"{options.arch} {marker}")
            except Exception as exc:
                raise RuntimeError(f"{exc}\n{result.inner_text()}\n{errors}\n{summaries}") from exc
            finally:
                page.close()
                server.shutdown()
                thread.join()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    parser.add_argument("--chromium", type=Path)
    parser.add_argument("--arch", choices=("i386", "aarch64"), default="aarch64")
    parser.add_argument("--vcpus", type=int, choices=(1, 2, 3, 4), default=1)
    parser.add_argument("--zig", default="zig")
    args = parser.parse_args()
    if args.arch == "i386" and args.vcpus != 1:
        parser.error("i386 Browser only supports a single vCPU")
    with sync_playwright() as playwright:
        chrome = playwright.chromium.launch(executable_path=args.chromium)
        run(chrome, args)
        chrome.close()
