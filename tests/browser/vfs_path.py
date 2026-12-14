"""Exercise Browser path lookup, descriptor reuse, mount lifetime and shared file I/O."""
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
        subprocess.run([options.zig, "cc", "-target", target, "-O3", "-static", "-s",
                        HERE / "vfs_path_guest.c", "-o", guest], check=True)
        write_fixture(fixture, guest.read_bytes())
        handler = functools.partial(handler_for(fixture), directory=options.wwwroot)
        with ProbeServer(("127.0.0.1", 0), handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            page = browser.new_page()
            errors = []
            summaries = []
            profile = options.arch == "aarch64" and options.vcpus > 1

            def on_console(msg):
                if msg.type == "error":
                    errors.append(msg.text)
                if "[browser-smp] repeated=" in msg.text or "[browser-svc] nr=63 " in msg.text:
                    summaries.append(msg.text)

            page.on("pageerror", lambda error: errors.append(str(error)))
            page.on("console", on_console)
            try:
                query = f"vcpus={options.vcpus}&smpProfile={int(profile)}&svcProfile={int(profile)}"
                page.goto(f"http://127.0.0.1:{server.server_port}/probe?{query}")
                page.wait_for_selector("pre[data-exit], pre[data-error]", state="attached")
                result = page.locator("pre")
                output = result.inner_text()
                markers = ("path-ok", "mount-ok", "reuse-ok", "tmpfs-ok", "memfd-ok", "vectors-ok")
                if result.get_attribute("data-exit") != "0" or not all(marker in output for marker in markers):
                    raise RuntimeError(result.get_attribute("data-error") or "guest failed")
                if profile:
                    log = "\n".join(summaries)
                    reads = sum(map(int, re.findall(r"\brust_reads=(\d+)", log)))
                    direct = sum(map(int, re.findall(r"nr=63 reason=direct calls=(\d+)", log)))
                    if not reads or reads != direct or not re.search(r"\brust_page_reads=[1-9]", log):
                        raise RuntimeError(f"Missing or inconsistent Worker read profile: {summaries}")
                    print(f"Worker read calls: {reads}")
                print(f"{options.arch} VFS ({options.vcpus} vCPU): passed")
            except Exception as exc:
                raise RuntimeError(f"{exc}\n{page.locator('pre').inner_text()}\n{errors}") from exc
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
    with sync_playwright() as playwright:
        chrome = playwright.chromium.launch(executable_path=args.chromium)
        run(chrome, args)
        chrome.close()
