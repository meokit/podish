#!/usr/bin/env python3
"""Real browser OPFS tests against a prepared multi-block Alpine store.

Requires Python playwright + Chromium/Chrome. Does not run the emulator;
uses the same page-side PreparedImageCache module and actual tarfs bytes.
"""
import argparse
import importlib.util
import json
from collections import Counter
from functools import partial
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from threading import Thread
import http.server

from playwright.sync_api import sync_playwright

REPO = Path(__file__).resolve().parents[3]
MODULE = REPO / "Podish.Browser/frontend/src/image-cache.js"
GENERATOR = REPO / "Podish.Browser/scripts/build_image_cache_manifest.py"
SERVER = REPO / "scripts/serve_browserwasm.py"

spec = importlib.util.spec_from_file_location("range_server", SERVER)
server_module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(server_module)

BLOCK_SIZE = 1024 * 1024


class Handler(server_module.CoopCoepHandler):
    requests = Counter()
    malformed = False
    deny_blobs = False

    def send_head(self):
        if self.path.endswith(".tar"):
            self.__class__.requests[self.headers.get("Range")] += 1
            if self.__class__.deny_blobs:
                self.send_error(503, "Blob forbidden for warm cache test")
                return None
            if self.__class__.malformed:
                self.send_response(206)
                self.send_header("Content-Range", "bytes 0-0/1")
                self.end_headers()
                return open(Path(self.directory) / "incorrect.bin", "rb")
        return super().send_head()

    def log_message(self, *_):
        pass


def run(store: Path, channel: str, work: Path):
    site = work / "site"
    site.mkdir()
    shutil.copytree(store, site / "rootfs")
    shutil.copyfile(MODULE, site / "image-cache.js")
    shutil.copyfile(MODULE.with_name("image-cache-compression.js"), site / "image-cache-compression.js")
    (site / "index.html").write_text('<html><meta charset="utf-8"><body>Image cache test</body></html>')
    (site / "incorrect.bin").write_bytes(b"x")
    subprocess.run([sys.executable, GENERATOR, site / "rootfs/image.json"], check=True)
    sidecar = json.loads((site / "rootfs/image-cache.json").read_bytes())
    blob = sidecar["layers"][0]["blob"]
    assert blob["size"] >= BLOCK_SIZE * 3, "test requires at least three blocks"
    expected = (site / "rootfs" / blob["path"]).read_bytes()
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), partial(Handler, directory=str(site)))
    thread = Thread(target=server.serve_forever, daemon=True)
    thread.start()
    url = f"http://127.0.0.1:{server.server_port}/"
    profile = work / "profile"
    try:
        with sync_playwright() as p:
            def reopen(policy="baseline"):
                browser = p.chromium.launch_persistent_context(str(profile), channel=channel, headless=True)
                page = browser.pages[0]
                page.goto(url)
                page.evaluate("""async policy => {
                    const {PreparedImageCache} = await import('/image-cache.js')
                    window.cache = await PreparedImageCache.prepare('/rootfs/image.json', {
                        budget: 32 * 1024 * 1024, policy
                    })
                    if (!window.cache) throw new Error('No image cache')
                    if (!window.cache.store) throw new Error('No OPFS cache')
                    window.readBytes = async (start, length) => {
                        const blobUrl = [...window.cache.blobs.keys()][0]
                        const response = await window.cache.response(blobUrl, {start, length})
                        return Array.from(new Uint8Array(await response.arrayBuffer()))
                    }
                }""", policy)
                return browser, page

            browser, page = reopen()
            # Two overlapping reads with different ranges and one boundary.
            start = BLOCK_SIZE - 13
            length = 37
            assert bytes(page.evaluate("([s,n]) => readBytes(s,n)", [start, length])) == expected[start:start + length]
            assert bytes(page.evaluate("([s,n]) => readBytes(s,n)", [start - 7, length])) == expected[start - 7:start - 7 + length]
            assert sum(Handler.requests.values()) == 2, Handler.requests
            # The previously untouched third block must not accept bad ranges.
            Handler.malformed = True
            bad = page.evaluate("""async (start) => {
                try { await readBytes(start, 12); return false }
                catch { return true }
            }""", BLOCK_SIZE * 2 + 50)
            assert bad
            Handler.malformed = False
            browser.close()

            # New browser context using the same profile: cache survives.
            Handler.deny_blobs = True
            count = sum(Handler.requests.values())
            browser, page = reopen("parallel")
            assert bytes(page.evaluate("([s,n]) => readBytes(s,n)", [start, length])) == expected[start:start + length]
            assert sum(Handler.requests.values()) == count
            Handler.deny_blobs = False

            # Corrupt one persisted object. Current RAM holds verified bytes
            # independently of OPFS; a new session must revalidate/refetch.
            page.evaluate("""async (sha) => {
                const root = await navigator.storage.getDirectory()
                const dir = await root.getDirectoryHandle('podish-image-cache-v1')
                const file = await dir.getFileHandle(sha)
                const writer = await file.createWritable()
                await writer.write(new Uint8Array(1024 * 1024))
                await writer.close()
            }""", blob["blocks"][0])
            assert bytes(page.evaluate("([s,n]) => readBytes(s,n)", [start, length])) == expected[start:start + length]
            assert sum(Handler.requests.values()) == count
            page.evaluate("""async () => {
                const {PreparedImageCache} = await import('/image-cache.js')
                cache.dispose()
                window.cache = await PreparedImageCache.prepare('/rootfs/image.json', {budget: 32 * 1024 * 1024})
            }""")
            assert bytes(page.evaluate("([s,n]) => readBytes(s,n)", [start, length])) == expected[start:start + length]
            assert sum(Handler.requests.values()) == count + 1

            # Concurrent requests for the same untouched block dedupe.
            count = sum(Handler.requests.values())
            pair = page.evaluate("s => Promise.all([readBytes(s,12), readBytes(s+4,8)])", BLOCK_SIZE * 2 + 50)
            assert bytes(pair[0]) == expected[BLOCK_SIZE * 2 + 50:BLOCK_SIZE * 2 + 62]
            assert bytes(pair[1]) == expected[BLOCK_SIZE * 2 + 54:BLOCK_SIZE * 2 + 62]
            assert sum(Handler.requests.values()) == count + 1

            # Batch predownload fills remaining blocks and preserves prior hits.
            count = sum(Handler.requests.values())
            completion = page.evaluate("() => cache.preload()")
            assert completion["completedBytes"] == completion["totalBytes"]
            assert sum(Handler.requests.values()) == count + len(set(blob["blocks"][3:]) - set(blob["blocks"][:3]))
            print("predownload", completion, "stats", page.evaluate("() => cache.stats"))
            browser.close()

            # Reopen again and read each block, including clamping at TAR EOF.
            Handler.deny_blobs = True
            count = sum(Handler.requests.values())
            browser, page = reopen()
            for i in range(len(blob["blocks"])):
                start = i * BLOCK_SIZE + 1
                assert bytes(page.evaluate("([s,n]) => readBytes(s,n)", [start, 17])) == expected[start:start+17]
            assert bytes(page.evaluate("([s,n]) => readBytes(s,n)", [len(expected)-3, 30])) == expected[-3:]
            assert sum(Handler.requests.values()) == count
            print("warm no blob network", page.evaluate("() => cache.stats"))
            Handler.deny_blobs = False
            # Lowering an advisory cache budget evicts only cache objects,
            # and a full predownload cannot silently succeed below its size.
            result = page.evaluate("""async () => {
                const root = await navigator.storage.getDirectory()
                const data = await root.getDirectoryHandle('device-data-test', {create: true})
                const file = await data.getFileHandle('sentinel', {create: true})
                const writer = await file.createWritable()
                await writer.write('persistent unrelated data')
                await writer.close()
                const {PreparedImageCache} = await import('/image-cache.js')
                const smaller = await PreparedImageCache.prepare('/rootfs/image.json', {budget: 2 * 1024 * 1024})
                let rejected = false
                try { await smaller.preload() } catch { rejected = true }
                return {
                    rejected,
                    size: (await smaller.store.entries()).reduce((sum, entry) => sum + entry.size, 0),
                    sentinel: await (await file.getFile()).text(),
                }
            }""")
            assert result["rejected"] and result["size"] <= 2 * BLOCK_SIZE
            assert result["sentinel"] == "persistent unrelated data"
            browser.close()
    finally:
        server.shutdown()
        server.server_close()
        thread.join()
    print("PASS: real OPFS reload, overlap, malformed range, corruption recovery, dedupe, predownload, warm/EOF and quota isolation")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("store", type=Path, help="prepared multi-block Alpine OCI store")
    parser.add_argument("--channel", default="chrome")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="podish-image-cache-test-") as temp:
        run(args.store, args.channel, Path(temp))


if __name__ == "__main__":
    main()
