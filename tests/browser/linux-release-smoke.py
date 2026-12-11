#!/usr/bin/env python3
"""Boot the default Linux console from a real, staged Pages Release.

The small, network-independent i386 executable exercises the legacy streamed
image path and exits with a distinctive status. Supply --rootfs-dir to test
an actual Linux shell instead (including terminal input and uname).
"""
import argparse
import base64
import functools
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import struct
import sys
import tempfile
from threading import Thread

from playwright.sync_api import sync_playwright

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "scripts"))
sys.path.insert(0, str(REPO / "Podish.Browser/scripts"))
from serve_browserwasm import CoopCoepHandler
from deploy_pages import stage_static_assets


def write_fixture(root):
    root.mkdir()
    # A conventional static ELF32/i386 executable: _start calls exit(37).
    # No cross-compiler, registry access, or mutable image tag required.
    code = bytes.fromhex("b801000000 bb25000000 cd80")
    base, offset = 0x08048000, 0x1000
    ident = b"\x7fELF\x01\x01\x01" + bytes(9)
    header = struct.pack("<16sHHIIIIIHHHHHH", ident, 2, 3, 1,
                         base + offset, 52, 0, 0, 52, 32, 1, 0, 0, 0)
    size = offset + len(code)
    load = struct.pack("<IIIIIIII", 1, 0, base, base, size, size, 5, 0x1000)
    elf = (header + load).ljust(offset, b"\0") + code
    entries = [dict(Path=p, Type=0x4000, Mode=0o755)
               for p in ("/", "/bin", "/dev", "/proc", "/sys", "/tmp")]
    entries.append(dict(Path="/bin/sh", Type=0x8000, Mode=0o755, Size=len(elf),
                        InlineData=base64.b64encode(elf).decode()))
    # Match the deployed legacy image schema, without an Architecture field.
    (root / "index.json").write_text(json.dumps(entries))
    (root / "blob.tar").write_bytes(bytes(512))
    (root / "image.json").write_text(json.dumps(dict(
        ImageReference="test/i386-release-smoke", Registry="", Repository="",
        Tag="", ManifestDigest="", StoreDirectory=".", Layers=[
            dict(Digest="test", MediaType="application/vnd.oci.image.layer.v1.tar",
                 Size=512, BlobPath="blob.tar", IndexPath="index.json")])))


class Handler(CoopCoepHandler):
    def log_message(self, *_):
        pass


def smoke(args):
    args.out.mkdir(parents=True, exist_ok=True)
    logs = []
    requested = []
    with tempfile.TemporaryDirectory(prefix="podish-linux-release-") as scratch:
        site = Path(scratch) / "site"
        stage_static_assets(args.wwwroot, site)
        loaders = list((site / "_framework").glob("dotnet.loader.*.js"))
        assert len(loaders) == 1, loaders
        if args.rootfs_dir:
            (site / "rootfs").symlink_to(args.rootfs_dir.resolve(strict=True), target_is_directory=True)
        else:
            write_fixture(site / "rootfs")
        oversized = [str(p.relative_to(site)) for p in site.rglob("*")
                     if p.is_file() and p.stat().st_size > 25 * 1024 * 1024]
        if oversized:
            raise RuntimeError(f"Pages assets exceed 25 MiB: {oversized}")
        with ThreadingHTTPServer(("127.0.0.1", 0),
                                 functools.partial(Handler, directory=str(site))) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                with sync_playwright() as pw:
                    browser = pw.chromium.launch(executable_path=args.chrome, headless=True)
                    page = browser.new_page(viewport={"width": 1440, "height": 900})
                    page.on("console", lambda msg: logs.append(f"{msg.type}: {msg.text}"))
                    page.on("request", lambda request: requested.append(request.url))
                    page.on("pageerror", lambda err: logs.append(f"PAGE ERROR: {err}"))
                    page.on("requestfailed", lambda request: logs.append(
                        f"REQUEST FAILED: {request.url}: {request.failure}"))
                    try:
                        page.goto(f"http://127.0.0.1:{server.server_port}/", wait_until="domcontentloaded")
                        if args.rootfs_dir:
                            page.wait_for_function("""['Running', 'Stopped', 'Error'].includes(
                                document.querySelector('.status-badge')?.innerText.trim())""", timeout=120000)
                            if page.locator(".status-badge").inner_text().strip() != "Running":
                                raise RuntimeError(page.locator("body").inner_text())
                            page.locator(".xterm-helper-textarea").focus()
                            if args.fastfetch:
                                page.keyboard.type("fastfetch; printf '\\nFASTFETCH_%s\\n' \"$?\"")
                                page.keyboard.press("Enter")
                                page.wait_for_function("document.body.innerText.includes('FASTFETCH_0')",
                                                       timeout=30000)
                            page.keyboard.type('case "$(uname -m)" in i?86) exit 37;; *) exit 1;; esac')
                            page.keyboard.press("Enter")
                        page.wait_for_function("""['Stopped', 'Error'].includes(
                            document.querySelector('.status-badge')?.innerText.trim())""", timeout=120000)
                        result = page.locator("body").inner_text()
                        if "Process exited with code 37" not in result:
                            raise RuntimeError(f"Default Linux console did not execute i386 guest:\n{result}")
                        if not any(url.endswith("/_framework/" + loaders[0].name) for url in requested):
                            raise RuntimeError("Linux console did not load its content-addressed startup script")
                        if any(url.endswith("/_framework/dotnet.js") for url in requested):
                            raise RuntimeError("Linux console requested the mutable dotnet.js alias")
                        print("PASS: staged Release Linux console executed i386 guest (exit 37)")
                    finally:
                        page.screenshot(path=str(args.out / "console.png"))
                        (args.out / "console.log").write_text("\n".join(logs) + "\n")
                        browser.close()
            finally:
                server.shutdown()
                thread.join()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--wwwroot", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--rootfs-dir", type=Path)
    parser.add_argument("--fastfetch", action="store_true",
                        help="Run the real rootfs's fastfetch and require it to return to the interactive shell")
    parser.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    options = parser.parse_args()
    if options.fastfetch and not options.rootfs_dir:
        parser.error("--fastfetch requires a real --rootfs-dir with fastfetch installed")
    smoke(options)
