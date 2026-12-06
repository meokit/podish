#!/usr/bin/env python3
"""Opt-in Linux console UI: explicit upload, backup download, restart.
Use a published WASM site and a copied prepared Alpine image at /rootfs/.
"""
import argparse
import functools
from http.server import ThreadingHTTPServer
from pathlib import Path
import sys
import tarfile
from threading import Thread

from playwright.sync_api import sync_playwright, expect

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
from serve_browserwasm import CoopCoepHandler

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("--wwwroot", required=True, type=Path)
p.add_argument("--out", required=True, type=Path)
p.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
args = p.parse_args()
args.out.mkdir(parents=True, exist_ok=False)

class Handler(CoopCoepHandler):
    def log_message(self, format, *values):
        pass

with ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler, directory=str(args.wwwroot))) as server:
    thread = Thread(target=server.serve_forever, daemon=True)
    thread.start()
    url = f"http://127.0.0.1:{server.server_port}/?dataVolume=alpine-ui&dataQuotaBytes=65536&imageCache=preload&rawwasm=1"
    try:
        with sync_playwright() as pw:
            browser = pw.chromium.launch(executable_path=args.chrome, headless=True)
            page = browser.new_page(viewport={"width": 1440, "height": 900})
            logs = []
            page.on("console", lambda msg: logs.append(f"{msg.type}: {msg.text}"))
            page.on("pageerror", lambda error: logs.append(f"PAGE ERROR {error}"))
            def run_line(command):
                expect(page.get_by_text("Running", exact=True)).to_be_visible(timeout=120000)
                page.locator(".xterm-helper-textarea").focus()
                page.keyboard.type(command)
                page.keyboard.press("Enter")
                expect(page.get_by_role("status")).to_contain_text("Process exited with code 0", timeout=60000)
            try:
                page.goto(url, wait_until="domcontentloaded")
                run_line("set -e; echo first > /data/ui-state; sync; exit 0")
                page.get_by_label("Upload file to data volume").set_input_files({
                    "name": "ui.txt", "mimeType": "text/plain", "buffer": b"ui-upload\n",
                })
                expect(page.get_by_role("status")).to_contain_text("File uploaded to /data/inbox", timeout=60000)
                page.get_by_role("button", name="Prepare /data backup").click()
                link = page.get_by_role("link", name="Download backup")
                expect(link).to_be_visible(timeout=60000)
                with page.expect_download() as download:
                    link.click()
                archive = args.out / "ui-data.tar.gz"
                download.value.save_as(archive)
                with tarfile.open(archive) as tar:
                    assert tar.extractfile("./ui-state").read() == b"first\n"
                    assert tar.extractfile("./inbox/ui.txt").read() == b"ui-upload\n"
                page.get_by_role("button", name="Remove prepared backup").click()
                expect(page.get_by_role("status")).to_contain_text("device data unchanged")
                page.reload()
                run_line("""set -e; test "$(cat /data/ui-state)" = first; test "$(cat /data/inbox/ui.txt)" = ui-upload; echo UI_RESTART_PASS; exit 0""")
                print("PASS Browser Linux console: actual uploaded file, backup download, restart")
            finally:
                (args.out / "console.log").write_text("\n".join(logs))
                browser.close()
    finally:
        server.shutdown()
        thread.join()
