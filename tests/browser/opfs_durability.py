"""Reopen a SilkFS OPFS volume across four real Browser boots and one forced stop."""

import argparse
from pathlib import Path
import subprocess
import tempfile
from threading import Thread

from playwright.sync_api import sync_playwright

from cold_file_io import HERE, ProbeServer, handler_for, write_fixture


def run_case(browser, options):
    with tempfile.TemporaryDirectory() as temp:
        fixture = Path(temp)
        guest = fixture / "guest"
        target = "x86-linux-musl" if options.arch == "i386" else "aarch64-linux-musl"
        subprocess.run([options.zig, "cc", "-target", target, "-O3", "-static", "-s", "-Wall", "-Wextra",
                        "-Werror", HERE / "opfs_durability_guest.c", "-o", guest], check=True)
        write_fixture(fixture, guest.read_bytes(), extra_dirs=["/data", "/run"])

        class Handler(handler_for(fixture)):
            # Keep one origin (and therefore OPFS) across the optional build switch.
            root = options.seed_wwwroot or options.wwwroot

            def __init__(self, *args, **kwargs):
                super().__init__(*args, directory=self.root, **kwargs)

        with ProbeServer(("127.0.0.1", 0), Handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            context = browser.new_context()
            # A path can resolve to a different build on the second boot.
            context.route("**/*", lambda route: route.continue_())
            url = f"http://127.0.0.1:{server.server_port}/probe?vcpus={options.vcpus}&volume=durability"
            try:
                orphan = None
                phases = ("INLINE synced", "EXTERNAL synced", "QUOTA and resize synced", "RESIZE verified")
                for phase, expected in enumerate(phases):
                    page = context.new_page()
                    result = page.locator("pre")
                    errors = []
                    page.on("pageerror", lambda err: errors.append(str(err)))
                    page.on("console", lambda msg: errors.append(msg.text) if msg.type == "error" else None)
                    try:
                        page.goto(url)
                        force_stop = phase == 1
                        page.wait_for_function("""marker => {
                            const pre = document.querySelector('pre');
                            return pre.hasAttribute('data-error') || pre.hasAttribute('data-exit') ||
                                (marker && pre.textContent.includes(marker));
                        }""", arg=expected if force_stop else "")
                        if error := result.get_attribute("data-error"):
                            raise RuntimeError(error)
                        exit_code = result.get_attribute("data-exit")
                        if expected not in result.inner_text() or exit_code != (None if force_stop else "0"):
                            raise RuntimeError(f"unexpected exit {exit_code}")
                        files = page.evaluate("""async () => {
                            const root = await navigator.storage.getDirectory();
                            const parent = await root.getDirectoryHandle('podish-data-volumes-v1');
                            const volume = await parent.getDirectoryHandle('durability');
                            const live = await volume.getDirectoryHandle('live');
                            const names = [];
                            for await (const name of live.keys()) names.push(name);
                            return names;
                        }""")
                        # Phase 0 stores only the orphan externally. Phase 1
                        # promotes the main file with the orphan still open.
                        if len(files) != (2 if force_stop else 1):
                            raise RuntimeError(f"unexpected external payloads {files}")
                        if phase == 0:
                            orphan = files[0]
                        elif (orphan in files) != force_stop:
                            raise RuntimeError(f"wrong orphan lifetime {orphan} in {files}")
                    except Exception as exc:
                        output = result.text_content(timeout=2000)
                        raise RuntimeError(f"{expected}: {exc}\nguest: {output}\n{errors}") from exc
                    finally:
                        # Do not send another input byte, close the fd or ask the
                        # guest to stop. Kill its owning page and all workers.
                        page.close(run_before_unload=False)
                    print(f"{options.arch} SilkFS ({options.vcpus} vCPU) {expected}: passed")
                    Handler.root = options.wwwroot
            finally:
                context.close()
                server.shutdown()
                thread.join()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    parser.add_argument("--seed-wwwroot", type=Path,
                        help="seed the first boot with an earlier publish of this guest architecture")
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
